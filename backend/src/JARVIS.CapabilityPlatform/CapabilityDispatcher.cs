using System.Collections.Concurrent;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform;

/// <summary>
/// IFC-CP-01 — IInvokeCapability
/// THE SOLE execution entry point for any registered capability.
/// Nothing executes a real-world action except through this class.
/// ADR-013, Interface Spec §2.7.
///
/// Enforces all five §2.6.1 token checks INDEPENDENTLY of caller behavior.
/// Publishes EVT-08 (CapabilityInvoked) and EVT-09 (CapabilityCompleted) for every call.
///
/// INVARIANT: Non-idempotent capabilities with unconfirmable outcome → Indeterminate.
///            Never coerce to Failure or Success. Never auto-retry (CRIT-02).
/// INVARIANT: Concurrency ceiling enforced — returns Throttled when exceeded.
/// </summary>
internal sealed class CapabilityDispatcher : IInvokeCapability, ICapabilityArgumentValidation
{
    private readonly ICapabilityRegistry    _registry;
    private readonly ITokenValidator        _tokenValidator;
    private readonly ICapabilityHandlerResolver _handlerResolver;
    private readonly ICapabilityAvailability? _availability;
    private readonly CapabilityHealthTracker _healthTracker;
    private readonly IJarvisLogger          _logger;
    private readonly IEventBus              _eventBus;
    private readonly ILogger<CapabilityDispatcher> _diagLogger;

    // Global concurrency ceiling — configurable (MED-03 correction)
    private readonly SemaphoreSlim _globalSemaphore;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _perCapabilitySemaphores = new();

    public CapabilityDispatcher(
        ICapabilityRegistry registry,
        ITokenValidator tokenValidator,
        ICapabilityHandlerResolver handlerResolver,
        CapabilityHealthTracker healthTracker,
        IJarvisLogger logger,
        IEventBus eventBus,
        ILogger<CapabilityDispatcher> diagLogger,
        int globalConcurrencyCeiling = 32,
        ICapabilityAvailability? availability = null)
    {
        _registry         = registry;
        _tokenValidator   = tokenValidator;
        _handlerResolver  = handlerResolver;
        _availability     = availability;
        _healthTracker    = healthTracker;
        _logger           = logger;
        _eventBus         = eventBus;
        _diagLogger       = diagLogger;
        _globalSemaphore  = new SemaphoreSlim(globalConcurrencyCeiling, globalConcurrencyCeiling);
    }

    public CapabilityResult? ValidateArguments(CapabilityId capabilityId, object arguments)
    {
        if (_handlerResolver is not ICapabilityArgumentSchemaProvider schemas ||
            schemas.GetArgumentType(capabilityId) is not { } argumentType)
            return null;

        var problems = CapabilityArgumentCheck.Check(argumentType, arguments);
        if (problems.Count == 0) return null;

        var name = _registry.TryGetMetadata(capabilityId, out var metadata) && metadata is not null
            ? metadata.DisplayName : capabilityId.Value;
        // The names of the arguments may be logged; their values may be private.
        _diagLogger.LogWarning("Arguments of {CapId} rejected: {Arguments}", capabilityId,
            string.Join(", ", problems.Select(problem => problem.Argument)));

        // Only something left out: ask for it. Anything malformed is an error, not a question.
        return problems.All(problem => problem.IsMissing)
            ? CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                $"{name} needs a {string.Join(" and a ", problems.Select(problem => Spoken(problem.Argument)))}. What should I use?")
            : CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"I didn't run {name} because its details weren't valid: {string.Join(" ", problems.Select(problem => problem.Message))}");
    }

    /// <summary>"destinationPath" → "destination path".</summary>
    private static string Spoken(string argument) =>
        System.Text.RegularExpressions.Regex.Replace(argument, "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant();

    public async Task<CapabilityResult> InvokeAsync(
        CapabilityId capabilityId,
        object arguments,
        AuthorizationToken authorizationToken,
        CorrelationId correlationId,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;

        // Step 1: Registry lookup
        if (!_registry.TryGetMetadata(capabilityId, out var metadata) || metadata is null)
        {
            return AuditAndReturn(
                capabilityId, correlationId, authorizationToken.TokenId,
                CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                    $"Capability '{capabilityId}' is not registered."),
                startedAt, isSecurityEvent: true);
        }

        // Step 2: Token validation — all 5 checks from §2.6.1, independent of caller
        var tokenFailure = _tokenValidator.Validate(authorizationToken, capabilityId, arguments);
        if (tokenFailure is not null)
        {
            var failResult = CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization token validation failed: {tokenFailure}");
            return AuditAndReturn(
                capabilityId, correlationId, authorizationToken.TokenId,
                failResult, startedAt, isSecurityEvent: true);
        }

        // Step 2a: Configuration availability gate (disabled integrations never execute)
        if (_availability?.UnavailableReason(capabilityId) is { } unavailable)
        {
            return AuditAndReturn(
                capabilityId, correlationId, authorizationToken.TokenId,
                CapabilityResult.Failure(CapabilityFailureCause.Unsupported, unavailable),
                startedAt);
        }

        // Step 2b: Argument contract. Every path (direct, compound, AI plan, workflow, compensation)
        // ends here, so nothing malformed reaches a handler.
        if (ValidateArguments(capabilityId, arguments) is { } rejected)
            return AuditAndReturn(capabilityId, correlationId, authorizationToken.TokenId, rejected, startedAt);

        // Step 3: Quarantine check
        var health = _healthTracker.GetHealth(capabilityId).FirstOrDefault();
        if (health?.Status == HealthStatus.Quarantined)
        {
            return AuditAndReturn(
                capabilityId, correlationId, authorizationToken.TokenId,
                CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                    $"Capability '{capabilityId}' is quarantined. Admin action required to restore."),
                startedAt);
        }

        // Step 4: Concurrency ceiling (MED-03)
        var perCapSemaphore = _perCapabilitySemaphores.GetOrAdd(
            capabilityId.Value, _ => new SemaphoreSlim(8, 8));

        // F34: a global slot taken when the per-capability limit then refuses must be
        // returned, or every such refusal permanently shrinks the global ceiling.
        var acquiredGlobal = _globalSemaphore.Wait(0);
        if (!acquiredGlobal || !perCapSemaphore.Wait(0))
        {
            if (acquiredGlobal) _globalSemaphore.Release();
            return AuditAndReturn(
                capabilityId, correlationId, authorizationToken.TokenId,
                CapabilityResult.Failure(CapabilityFailureCause.Throttled,
                    "Capability invocation concurrency ceiling reached."),
                startedAt);
        }

        // Step 5: Publish EVT-08 (before execution — required for crash-safety on Critical capabilities)
        var invokedEvent = new CapabilityInvoked
        {
            CorrelationId               = correlationId,
            CapabilityId                = capabilityId.Value,
            RedactedArgumentsSummary    = $"[{arguments.GetType().Name}]",  // Never log actual content
            AuthorizationTokenId        = authorizationToken.TokenId.ToString(),
            RequestingModuleIdentity    = authorizationToken.RequestingModuleIdentity
        };
        _eventBus.Publish(invokedEvent);

        // Step 6: Execute
        CapabilityResult result;
        try
        {
            var handler = _handlerResolver.Resolve(capabilityId);
            var timeout  = metadata.DefaultTimeout;

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts  = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutCts.Token);

            result = await handler.ExecuteAsync(arguments, linkedCts.Token);
            _healthTracker.RecordSuccess(capabilityId);
        }
        catch (OperationCanceledException) when (metadata.IdempotencyClass == IdempotencyClass.NonIdempotent)
        {
            // F35 / CRIT-02: the handler was already running. A non-idempotent action stopped by
            // cancellation or timeout may have partly taken effect (e.g. half the text typed):
            // that is an unconfirmable outcome, never a plain Failure that invites a retry.
            var reason = cancellationToken.IsCancellationRequested ? "was cancelled" : "timed out";
            result = CapabilityResult.Indeterminate(
                $"Capability '{capabilityId}' {reason} while running. It may have partly taken effect. " +
                "Check the result before retrying.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = CapabilityResult.Failure(CapabilityFailureCause.Unknown, "Invocation cancelled.");
        }
        catch (OperationCanceledException)
        {
            result = CapabilityResult.Failure(CapabilityFailureCause.Unknown, "Invocation timed out.");
        }
        catch (Exception ex) when (metadata.IdempotencyClass == IdempotencyClass.NonIdempotent)
        {
            // Non-idempotent + unhandled exception → Indeterminate (CRIT-02)
            // We cannot know if the side effect occurred before the exception was thrown.
            _diagLogger.LogError(ex,
                "Non-idempotent capability {CapId} threw — returning Indeterminate (CRIT-02)",
                capabilityId);
            _healthTracker.RecordFailure(capabilityId, ex.Message);
            result = CapabilityResult.Indeterminate(
                $"Capability '{capabilityId}' threw during execution. Side-effect outcome unknown. " +
                $"Reconcile before retrying. Exception: {ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            _diagLogger.LogError(ex, "Capability {CapId} threw during execution", capabilityId);
            _healthTracker.RecordFailure(capabilityId, ex.Message);
            result = CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message);
        }
        finally
        {
            _globalSemaphore.Release();
            perCapSemaphore.Release();
        }

        return AuditAndReturn(capabilityId, correlationId, authorizationToken.TokenId, result, startedAt,
            invokedEventId: invokedEvent.EventId);
    }

    private CapabilityResult AuditAndReturn(
        CapabilityId capabilityId,
        CorrelationId correlationId,
        Guid tokenId,
        CapabilityResult result,
        DateTimeOffset startedAt,
        bool isSecurityEvent = false,
        Guid? invokedEventId = null)
    {
        var duration = DateTimeOffset.UtcNow - startedAt;

        // EVT-09 — exactly-once-effect, flagged for elevated visibility when Indeterminate
        _eventBus.Publish(new CapabilityCompleted
        {
            CorrelationId            = correlationId,
            CapabilityId             = capabilityId.Value,
            CapabilityInvokedEventId = invokedEventId ?? Guid.Empty,
            ResultOutcome            = result.Outcome.ToString(),
            ExecutionDuration        = duration,
            IsIndeterminate          = result.Outcome == CapabilityResultOutcome.Indeterminate,
            FailureCause             = result.FailureCause?.ToString()
        });

        // Audit log — 100% of invocations, never sampled (canonical Invariant 13).
        // Carries the published event's unique ID so the Audit sink can apply
        // exactly-once-effect deduplication (Interface Spec §3, HIGH-01).
        _logger.LogAudit(new AuditEntry
        {
            EventCode           = result.Outcome == CapabilityResultOutcome.Indeterminate
                                      ? "CAP-INDETERMINATE"
                                      : $"CAP-{result.Outcome.ToString().ToUpperInvariant()}",
            CorrelationId       = correlationId,
            ActorModuleIdentity = ModuleIdentity.CapabilityPlatform,
            CapabilityId        = capabilityId.Value,
            Outcome             = result.Outcome.ToString(),
            Detail              = result.FailureMessage ?? result.ReconciliationGuidance,
            Timestamp           = DateTimeOffset.UtcNow,
            IsSecurityRelevant  = isSecurityEvent ||
                                  result.Outcome == CapabilityResultOutcome.Indeterminate,
            EventDedupId        = invokedEventId
        });

        return result;
    }
}

/// <summary>
/// Validates an AuthorizationToken against the 5 checks in Interface Spec §2.6.1.
/// Abstracted so PolicyAndTrust's TokenIssuer can be injected here without a direct
/// assembly dependency (token validation lives inside PolicyAndTrust, consumed via this interface).
/// </summary>
public interface ITokenValidator
{
    /// <summary>Returns null on all-checks-pass, or the failing check name.</summary>
    string? Validate(AuthorizationToken token, CapabilityId expectedCapabilityId, object arguments);
}

/// <summary>
/// Resolves the concrete handler for a given CapabilityId.
/// Handlers are registered at startup by the composition root (Task 9).
/// </summary>
public interface ICapabilityHandlerResolver
{
    ICapabilityHandler Resolve(CapabilityId capabilityId);
}

/// <summary>
/// The contract every first-party capability adapter must implement.
/// </summary>
public interface ICapabilityHandler
{
    Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken cancellationToken);
}
