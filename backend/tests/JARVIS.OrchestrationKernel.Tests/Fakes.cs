using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Faked ports for driving the internal TurnOrchestrator in isolation.
/// The Orchestration Kernel depends on interfaces only (ADR-008) — these
/// fakes are the contract-driven test doubles that guarantee (ADR-038).
/// </summary>
internal static class TestTokens
{
    public static AuthorizationToken FakeToken(CapabilityId cap, CorrelationId corr) => new()
    {
        TokenId                  = Guid.NewGuid(),
        CapabilityId             = cap.Value,
        ArgumentHash             = "test-hash",
        RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
        IssuedAt                 = DateTimeOffset.UtcNow,
        ExpiresAt                = DateTimeOffset.UtcNow.AddMinutes(5),
        CorrelationId            = corr,
        Signature                = "test-signature"
    };
}

internal sealed class FakeRegistry : ICapabilityRegistry
{
    private readonly Dictionary<string, CapabilityMetadata> _byId = new(StringComparer.Ordinal);

    public IReadOnlyList<CapabilityMetadata> All => _byId.Values.OrderBy(m => m.CapabilityId.Value).ToList();

    public void Register(CapabilityMetadata metadata) => _byId[metadata.CapabilityId.Value] = metadata;

    public CapabilityMetadata GetMetadata(CapabilityId capabilityId) =>
        _byId.TryGetValue(capabilityId.Value, out var m)
            ? m
            : throw new KeyNotFoundException(capabilityId.Value);

    public bool TryGetMetadata(CapabilityId capabilityId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? metadata)
    {
        if (_byId.TryGetValue(capabilityId.Value, out var m)) { metadata = m; return true; }
        metadata = null;
        return false;
    }

    public IReadOnlyList<CapabilityMetadata> Discover(
        string? categoryCode = null,
        CapabilityVisibility? visibility = null,
        bool includeDeprecated = false)
    {
        var q = _byId.Values.AsEnumerable();
        if (categoryCode is not null) q = q.Where(m => m.CategoryCode == categoryCode);
        if (visibility is not null)   q = q.Where(m => m.Visibility == visibility);
        if (!includeDeprecated)       q = q.Where(m => m.StabilityLevel != CapabilityStabilityLevel.Deprecated);
        return q.OrderBy(m => m.CapabilityId.Value).ToList();
    }

    /// <summary>Builds a complete, schema-valid CapabilityMetadata for tests.</summary>
    public static CapabilityMetadata Metadata(
        CapabilityId id, RiskTier risk, CapabilityVisibility visibility = CapabilityVisibility.UserInvocable) => new()
    {
        CapabilityId          = id,
        Version               = SemanticVersion.V1,
        DisplayName           = id.Value,
        Description           = $"Test capability {id.Value}",
        CategoryCode          = "SYS",
        OwnerModuleIdentity   = ModuleIdentity.CapabilityPlatform,
        RiskTier              = risk,
        PermissionScope       = $"TEST.{id.Value}",
        IdempotencyClass      = IdempotencyClass.Idempotent,
        DefaultTimeout        = TimeSpan.FromSeconds(5),
        MaxTimeout            = TimeSpan.FromSeconds(10),
        SupportsCancellation  = true,
        SupportsCompensation  = false,
        FullOfflineSupport    = true,
        Visibility            = visibility,
        StabilityLevel        = CapabilityStabilityLevel.Stable
    };
}

/// <summary>
/// Scripted IAuthorizeExecution. Per-capability behavior:
///   AlwaysAuthorized — first call already authorized.
///   PromptThenAuthorize — first call RequiresConfirmation; with UserConfirmation
///                         Allow* → Authorized, Deny → Denied.
///   AlwaysDenied — always Denied.
/// </summary>
internal sealed class ScriptedPolicy : IAuthorizeExecution
{
    public enum Mode { AlwaysAuthorized, PromptThenAuthorize, AlwaysDenied }

    private readonly Dictionary<string, Mode> _modes = new(StringComparer.Ordinal);
    public int AuthorizeCallCount { get; private set; }
    public int PreApprovedTokenCallCount { get; private set; }
    public List<AuthorizationRequest> Requests { get; } = [];

    public ScriptedPolicy Set(CapabilityId cap, Mode mode)
    {
        _modes[cap.Value] = mode;
        return this;
    }

    public AuthorizationDecision Authorize(AuthorizationRequest request)
    {
        AuthorizeCallCount++;
        Requests.Add(request);
        var mode = _modes.GetValueOrDefault(request.CapabilityId.Value, Mode.AlwaysAuthorized);
        var corr = request.CorrelationId;

        switch (mode)
        {
            case Mode.AlwaysDenied:
                return AuthorizationDecision.Denied(DenialCode.InsufficientPermission, "Scripted denial.");

            case Mode.PromptThenAuthorize:
                if (request.UserConfirmation is null)
                    return AuthorizationDecision.NeedsConfirmation(PromptSpec(request));

                return request.UserConfirmation.Decision switch
                {
                    var scope when scope.IsDenial() =>
                        AuthorizationDecision.Denied(DenialCode.InsufficientPermission, "User denied."),
                    _ => AuthorizationDecision.Authorized(TestTokens.FakeToken(request.CapabilityId, corr))
                };

            default:
                return AuthorizationDecision.Authorized(TestTokens.FakeToken(request.CapabilityId, corr));
        }
    }

    public AuthorizationToken IssuePreApprovedToken(
        CapabilityId capabilityId,
        object arguments,
        string requestingModuleIdentity,
        CorrelationId correlationId)
    {
        PreApprovedTokenCallCount++;
        return TestTokens.FakeToken(capabilityId, correlationId);
    }

    private static ConfirmationPromptSpec PromptSpec(AuthorizationRequest request) => new()
    {
        PromptId                 = $"TEST-PROMPT:{request.CapabilityId}:{request.CorrelationId}",
        CapabilityId             = request.CapabilityId.Value,
        CapabilityDisplayName    = request.CapabilityId.Value,
        RiskTier                 = RiskTierDisplay.High,
        ScopeDescription         = "test scope",
        RequestingModuleIdentity = request.RequestingModuleIdentity,
        AvailableScopes          = [PermissionGrantScope.AllowOnce, PermissionGrantScope.AllowForSession, PermissionGrantScope.Deny]
    };
}

/// <summary>Scripted IPermissionPromptSurface — counts calls, returns a fixed scope (or throws).</summary>
internal sealed class ScriptedPromptSurface : IPermissionPromptSurface
{
    public int CallCount { get; private set; }
    public List<ConfirmationPromptSpec> Prompts { get; } = [];
    public PermissionGrantScope Result { get; set; } = PermissionGrantScope.AllowOnce;
    public Queue<PermissionGrantScope> Results { get; } = new();
    public bool ThrowCancelled { get; set; }

    public Task<PermissionGrantScope> ShowPromptAsync(
        ConfirmationPromptSpec promptSpec, CancellationToken cancellationToken = default)
    {
        CallCount++;
        Prompts.Add(promptSpec);
        if (ThrowCancelled) throw new OperationCanceledException("prompt cancelled");
        return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : Result);
    }

    public void Reset()
    {
        CallCount = 0;
        Prompts.Clear();
        Results.Clear();
    }
}

/// <summary>Records invocations; always succeeds (or scripted Indeterminate).</summary>
internal sealed class FakeInvoker : IInvokeCapability
{
    public record Invocation(CapabilityId CapabilityId, object Arguments, AuthorizationToken Token);

    public List<Invocation> Invocations { get; } = [];
    public CapabilityResult ResultToReturn { get; set; } = CapabilityResult.Success("ok");

    /// <summary>
    /// Optional per-call result queue. When set and non-empty, each invocation
    /// dequeues and returns the next result (in call order); otherwise it falls
    /// back to <see cref="ResultToReturn"/>. Backward compatible.
    /// </summary>
    public Queue<CapabilityResult>? ResultQueue { get; set; }

    /// <summary>Runs while the action is in progress, e.g. to cancel the turn.</summary>
    public Action? OnInvoke { get; set; }
    public Func<CapabilityId, object, CancellationToken, Task<CapabilityResult>>? InvokeFixtureAsync { get; set; }

    public Task<CapabilityResult> InvokeAsync(
        CapabilityId capabilityId,
        object arguments,
        AuthorizationToken authorizationToken,
        CorrelationId correlationId,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        Invocations.Add(new Invocation(capabilityId, arguments, authorizationToken));
        OnInvoke?.Invoke();
        if (InvokeFixtureAsync is { } fixture) return fixture(capabilityId, arguments, cancellationToken);

        if (ResultQueue is { Count: > 0 })
            return Task.FromResult(ResultQueue.Dequeue());

        return Task.FromResult(ResultToReturn);
    }
}

internal sealed class FakeContextAssembler : IAssembleContext
{
    public Task<ContextPackage> AssembleAsync(ContextAssemblyRequest request, CancellationToken ct = default) =>
        Task.FromResult(new ContextPackage
        {
            Items            = [],
            ExclusionSummary = "test",
            Degraded         = false,
            TotalTokensUsed  = 0,
            CorrelationId    = request.CorrelationId
        });
}

internal sealed class FakeGenerator : IGenerate
{
    public int CallCount { get; private set; }

    public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
        GenerationRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        CallCount++;
        yield return new GenerationFragment { Kind = GenerationFragmentKind.TextChunk, TextChunk = "hello" };
        await Task.CompletedTask;
        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult
            {
                FullText              = "hello",
                ProviderUsed          = "test",
                TotalTokensConsumed   = 1,
                FallbackOccurred      = false
            }
        };
    }
}

/// <summary>Records what the planner was told; returns a scripted plan.</summary>
internal sealed class FakeProposePlan : IProposePlan
{
    public IReadOnlyList<CapabilityMetadataSummary>? LastCapabilities { get; private set; }
    public ActionPlan? PlanToReturn { get; set; }
    public bool Failed { get; set; }

    public Task<PlanProposalResult> ProposePlanAsync(
        ContextPackage context,
        IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
        ActionPlanConstraints constraints,
        ActionPlan? nonAuthoritativeDraftSeed,
        CancellationToken ct = default)
    {
        LastCapabilities = availableCapabilities;
        return Task.FromResult(PlanToReturn is null && !Failed
            ? new PlanProposalResult { Failed = true, FailureReason = "no plan configured" }
            : new PlanProposalResult { Plan = PlanToReturn });
    }
}

internal sealed class ScriptedClassifier : IRequestClassifier
{
    public ClassificationResult Result { get; set; } = new()
    {
        RequestType   = RequestType.Conversational,
        Confidence    = 0.9,
        CorrelationId = CorrelationId.New()
    };

    public ClassificationResult Classify(string normalizedText, SessionContextReference? sessionContext = null) =>
        Result with { CorrelationId = sessionContext?.ActiveTurnCorrelationId ?? Result.CorrelationId };
    
    public Task<ClassificationResult> ClassifyAsync(string normalizedText, SessionContextReference? sessionContext = null, CancellationToken ct = default) =>
        Task.FromResult(Classify(normalizedText, sessionContext));
}

internal sealed class NoopPlannerDraft : IPlanProposalDraft
{
    public ActionPlan? DraftPlan(ClassificationResult classificationResult) => null;
}

internal sealed class NoopEventBus : IEventBus
{
    public List<JarvisEventBase> Published { get; } = [];
    public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase => Published.Add(evt);
    public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase =>
        new NoopDisposable();
    private sealed class NoopDisposable : IDisposable { public void Dispose() { } }
}

internal sealed class NoopLogger : IJarvisLogger
{
    public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null) { }
    public void LogUserActivity(string message, CorrelationId correlationId, object? data = null) { }
    public void LogAudit(AuditEntry entry) { }
}

/// <summary>
/// No-op IEntityContextTracker — returns empty lists, ignores track/clear calls.
/// Used in TurnOrchestratorTests and integration tests where entity tracking is not under test.
/// </summary>
internal sealed class FakeEntityContextTracker : IEntityContextTracker
{
    public Task TrackEntityAsync(
        Guid sessionId,
        JARVIS.Contracts.Capabilities.CapabilityId capabilityId,
        object? outputPayload,
        JARVIS.Contracts.Common.CorrelationId correlationId,
        CancellationToken ct = default) => Task.CompletedTask;

    public IReadOnlyList<JARVIS.Contracts.Interfaces.EntityReference> Query(
        Guid sessionId,
        JARVIS.Contracts.Interfaces.EntityType? typeFilter = null,
        int limit = 5) => Array.Empty<JARVIS.Contracts.Interfaces.EntityReference>();

    public void ClearSession(Guid sessionId) { }
}
