using System.Collections.Concurrent;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.PolicyAndTrust;

/// <summary>
/// IFC-PT-01 — IAuthorizeExecution
/// THE SOLE gate for any consequential action.
/// ADR-014, Interface Spec §2.6.
///
/// INVARIANT: Fail-closed — ANY internal error resolves to Denied, NEVER Authorized.
/// INVARIANT: 100% of calls logged to Audit sink — not sampled, not conditional.
/// INVARIANT: Evaluation is purely local and synchronous — no external calls permitted.
/// INVARIANT: Critical risk-tier capabilities are ALWAYS confirmed every invocation,
///            regardless of any prior persistent grant.
/// </summary>
internal sealed class PolicyEvaluator : IAuthorizeExecution
{
    private static readonly TimeSpan PromptLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DeclinedLifetime = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, PendingPrompt> _pendingPrompts = new();
    private readonly ConcurrentDictionary<(CorrelationId Task, CapabilityId Capability, string Arguments), DateTimeOffset> _declined = new();
    private readonly IPermissionGrantStore _grantStore;
    private readonly ICapabilityRegistry   _registry;
    private readonly ITokenIssuer          _tokenIssuer;
    private readonly IJarvisLogger         _logger;
    private readonly ILogger<PolicyEvaluator> _diagLogger;

    public PolicyEvaluator(
        IPermissionGrantStore grantStore,
        ICapabilityRegistry   registry,
        ITokenIssuer          tokenIssuer,
        IJarvisLogger         logger,
        ILogger<PolicyEvaluator> diagLogger)
    {
        _grantStore   = grantStore;
        _registry     = registry;
        _tokenIssuer  = tokenIssuer;
        _logger       = logger;
        _diagLogger   = diagLogger;
    }

    public AuthorizationDecision Authorize(AuthorizationRequest request)
    {
        // Wrap the entire evaluation in a try/catch — any exception = Denied (fail-closed)
        try
        {
            return EvaluateInternal(request);
        }
        catch (Exception ex)
        {
            _diagLogger.LogError(ex, "Policy evaluation threw unexpectedly — failing closed. Capability={Cap}",
                request.CapabilityId);

            var denialDecision = AuthorizationDecision.Denied(
                DenialCode.PolicyEvaluationError,
                "Internal policy evaluation error. Access denied (fail-closed).");

            AuditDecision(request, denialDecision);
            return denialDecision;
        }
    }

    private AuthorizationDecision EvaluateInternal(AuthorizationRequest request)
    {
        // Step 1: Capability must be registered
        if (!_registry.TryGetMetadata(request.CapabilityId, out var metadata) || metadata is null)
        {
            var d = AuthorizationDecision.Denied(DenialCode.UnknownCapability,
                $"Capability '{request.CapabilityId}' is not registered.");
            AuditDecision(request, d);
            return d;
        }

        var effectiveRisk = EffectiveRisk(metadata, request.Arguments, request.IsAttendedSession);
        var grant = _grantStore.GetCurrentGrant(
            request.CapabilityId, metadata.PermissionScope,
            request.IsAttendedSession ? request.SessionId : Guid.Empty);

        if (grant?.Scope == PermissionGrantScope.Deny)
            return Deny(request, DenialCode.InsufficientPermission,
                $"You chose to always deny {metadata.DisplayName}. To change that, right-click the JARVIS tray icon and open Permissions.");
        if (grant?.Scope == PermissionGrantScope.DenyForSession)
            return Deny(request, DenialCode.InsufficientPermission,
                $"You denied {metadata.DisplayName} for this conversation.");

        // One "no" settles the operation for the whole task: a retry or a re-plan must not ask again.
        var operation = (request.CorrelationId, request.CapabilityId, TokenIssuer.ComputeArgumentHash(request.Arguments));
        if (_declined.ContainsKey(operation))
            return Deny(request, DenialCode.InsufficientPermission, "You declined the permission prompt.");

        // Critical and per-use capabilities never run on an earlier approval.
        if (effectiveRisk == RiskTier.Critical || metadata.ConfirmEachUse) grant = null;

        if (request.UserConfirmation is { } confirmation)
        {
            if (((effectiveRisk == RiskTier.Critical || metadata.ConfirmEachUse) &&
                 confirmation.Decision == PermissionGrantScope.AllowForSession) ||
                !ConsumeConfirmation(request, confirmation))
                return Deny(request, DenialCode.InsufficientPermission, "Confirmation is invalid, expired or unavailable.");

            RecordGrantFromConfirmation(request, metadata, confirmation);
            if (confirmation.Decision.IsDenial())
            {
                var declinedAt = DateTimeOffset.UtcNow;
                foreach (var old in _declined)
                    if (declinedAt - old.Value >= DeclinedLifetime) _declined.TryRemove(old.Key, out _);
                _declined[operation] = declinedAt;
                return Deny(request, DenialCode.InsufficientPermission, "You declined the permission prompt.");
            }

            return IssueToken(request, metadata);
        }

        if (effectiveRisk == RiskTier.Low || grant?.Scope is PermissionGrantScope.AllowPersistent or PermissionGrantScope.AllowForSession)
            return IssueToken(request, metadata);

        if (!request.IsAttendedSession)
            return Deny(request, DenialCode.UnatendedContextForbidden,
                "Approval is required and cannot be given in an unattended session.");

        var prompt = BuildPromptSpec(request, metadata, effectiveRisk);
        var now = DateTimeOffset.UtcNow;
        foreach (var pending in _pendingPrompts)
        {
            if (now - pending.Value.CreatedAt >= PromptLifetime)
                _pendingPrompts.TryRemove(pending.Key, out _);
        }
        _pendingPrompts[prompt.PromptId] = new PendingPrompt(request.SessionId,
            request.CorrelationId, request.CapabilityId, request.RequestingModuleIdentity,
            TokenIssuer.ComputeArgumentHash(request.Arguments), prompt.AvailableScopes.ToArray(), now);
        var decision = AuthorizationDecision.NeedsConfirmation(prompt);
        AuditDecision(request, decision);
        return decision;
    }

    private bool ConsumeConfirmation(AuthorizationRequest request, UserConfirmationDecision answer)
    {
        var now = DateTimeOffset.UtcNow;
        if (!request.IsAttendedSession || answer.DecidedAt > now ||
            now - answer.DecidedAt >= TimeSpan.FromSeconds(60) ||
            !_pendingPrompts.TryGetValue(answer.PromptId, out var pending))
            return false;

        return now - pending.CreatedAt < PromptLifetime && answer.DecidedAt >= pending.CreatedAt &&
            pending.SessionId == request.SessionId && pending.CorrelationId == request.CorrelationId &&
            pending.CapabilityId == request.CapabilityId &&
            pending.Module == request.RequestingModuleIdentity &&
            pending.ArgumentHash == TokenIssuer.ComputeArgumentHash(request.Arguments) &&
            pending.Scopes.Contains(answer.Decision) &&
            _pendingPrompts.TryRemove(answer.PromptId, out _);
    }

    private sealed record PendingPrompt(Guid SessionId, CorrelationId CorrelationId, CapabilityId CapabilityId,
        string Module, string ArgumentHash, IReadOnlyList<PermissionGrantScope> Scopes, DateTimeOffset CreatedAt);

    /// <summary>
    /// The ONE risk decision. A capability that declares a per-invocation assessment (e.g.
    /// LaunchApplication) is judged by what this call would actually do; everything else uses its
    /// static tier. Unattended Medium is treated as High: nothing gains power by running while the
    /// user is absent.
    /// </summary>
    private static RiskTier EffectiveRisk(CapabilityMetadata metadata, object arguments, bool isAttended)
    {
        var tier = metadata.RiskTier;
        if (metadata.RiskAssessment is { } assess)
            tier = (RiskTier)Math.Max((int)tier, (int)assess(arguments));
        return !isAttended && tier == RiskTier.Medium ? RiskTier.High : tier;
    }

    private AuthorizationDecision Deny(AuthorizationRequest request, DenialCode code, string reason)
    {
        var decision = AuthorizationDecision.Denied(code, reason);
        AuditDecision(request, decision);
        return decision;
    }

    private AuthorizationDecision IssueToken(AuthorizationRequest request, CapabilityMetadata metadata)
    {
        // Critical tier gets a shorter TTL for additional security
        var ttl = metadata.RiskTier == RiskTier.Critical
            ? TimeSpan.FromSeconds(15)
            : (TimeSpan?)null;

        var token  = _tokenIssuer.Issue(
            request.CapabilityId,
            request.Arguments,
            request.RequestingModuleIdentity,
            request.CorrelationId,
            ttl);

        var decision = AuthorizationDecision.Authorized(token);
        AuditDecision(request, decision);
        return decision;
    }

    /// <summary>
    /// Issue an authorization token for a capability that was pre-approved at the plan level.
    /// This bypasses the normal policy evaluation since the plan (including this step) was
    /// already approved by the user via plan-level prompt. The token is still bound to the
    /// exact capability ID, arguments, and correlation ID.
    /// </summary>
    public AuthorizationToken IssuePreApprovedToken(
        CapabilityId capabilityId,
        object arguments,
        string requestingModuleIdentity,
        CorrelationId correlationId)
    {
        // Verify capability is registered (fail-closed)
        if (!_registry.TryGetMetadata(capabilityId, out var metadata) || metadata is null)
        {
            _diagLogger.LogError("Pre-approved token requested for unregistered capability: {Capability}", capabilityId);
            throw new InvalidOperationException($"Capability '{capabilityId}' is not registered.");
        }

        if (metadata.RiskTier == RiskTier.Critical || metadata.ConfirmEachUse)
        {
            _diagLogger.LogError("Pre-approved token requested for per-use capability: {Capability}", capabilityId);
            throw new InvalidOperationException(
                $"Capability '{capabilityId}' requires confirmation for every use and cannot be pre-approved.");
        }

        // Critical tier still gets shorter TTL for additional security
        var ttl = metadata.RiskTier == RiskTier.Critical
            ? TimeSpan.FromSeconds(15)
            : (TimeSpan?)null;

        var token = _tokenIssuer.Issue(
            capabilityId,
            arguments,
            requestingModuleIdentity,
            correlationId,
            ttl);

        // Audit the pre-approved token issuance
        _logger.LogAudit(new AuditEntry
        {
            EventCode           = "AUTH-PRE-APPROVED-TOKEN",
            CorrelationId       = correlationId,
            ActorModuleIdentity = requestingModuleIdentity,
            CapabilityId        = capabilityId.Value,
            Outcome             = "Authorized",
            Detail              = "Token issued for plan-pre-approved step",
            Timestamp           = DateTimeOffset.UtcNow,
            // A policy bypass is exactly the event an auditor must be able to find; hiding it as
            // non-security-relevant defeated the 100%-of-decisions-audited invariant.
            IsSecurityRelevant  = true
        });

        return token;
    }

    private void RecordGrantFromConfirmation(
        AuthorizationRequest request,
        CapabilityMetadata metadata,
        UserConfirmationDecision confirmation)
    {
        if (confirmation.Decision is PermissionGrantScope.AllowOnce or PermissionGrantScope.DenyOnce) return; // Nothing to persist

        var forSession = confirmation.Decision is PermissionGrantScope.AllowForSession or PermissionGrantScope.DenyForSession;
        var grant = new PermissionGrant
        {
            CapabilityId      = request.CapabilityId,
            PermissionScope   = metadata.PermissionScope,
            Scope             = confirmation.Decision,
            GrantedAt         = confirmation.DecidedAt,
            SessionId         = forSession ? request.SessionId : Guid.Empty,
            ExpiresAt         = forSession
                                    ? DateTimeOffset.UtcNow.AddHours(8)  // Session TTL
                                    : null,
            GrantedViaPromptId = confirmation.PromptId
        };
        _grantStore.RecordGrant(grant);
    }

    private static ConfirmationPromptSpec BuildPromptSpec(
        AuthorizationRequest request, CapabilityMetadata metadata, RiskTier effectiveRisk) => new()
    {
        PromptId              = Guid.NewGuid().ToString("N"),
        CapabilityId          = metadata.CapabilityId.Value,
        CapabilityDisplayName = metadata.DisplayName,
        RiskTier              = (RiskTierDisplay)(int)effectiveRisk,
        ScopeDescription      = metadata.PermissionScope,
        RequestingModuleIdentity = request.RequestingModuleIdentity,
        AvailableScopes = request.SessionId == Guid.Empty
            ? [PermissionGrantScope.AllowOnce, PermissionGrantScope.DenyOnce, PermissionGrantScope.Deny]
            : effectiveRisk == RiskTier.Critical || metadata.ConfirmEachUse
            ? [PermissionGrantScope.AllowOnce, PermissionGrantScope.DenyOnce, PermissionGrantScope.DenyForSession, PermissionGrantScope.Deny]
            : [PermissionGrantScope.AllowOnce, PermissionGrantScope.AllowForSession,
               PermissionGrantScope.DenyOnce, PermissionGrantScope.DenyForSession, PermissionGrantScope.Deny]
    };

    /// <summary>
    /// Write to Audit sink unconditionally — 100% of all authorization calls (Interface Spec §2.6).
    /// </summary>
    private void AuditDecision(AuthorizationRequest request, AuthorizationDecision decision)
    {
        _logger.LogAudit(new AuditEntry
        {
            EventCode            = decision.Outcome switch
            {
                AuthorizationOutcome.Authorized          => "AUTH-GRANTED",
                AuthorizationOutcome.Denied              => "AUTH-DENIED",
                AuthorizationOutcome.RequiresConfirmation => "AUTH-NEEDS-CONFIRMATION",
                _ => "AUTH-UNKNOWN"
            },
            CorrelationId        = request.CorrelationId,
            ActorModuleIdentity  = request.RequestingModuleIdentity,
            CapabilityId         = request.CapabilityId.Value,
            Outcome              = decision.Outcome.ToString(),
            Detail               = decision.DenialReason ?? decision.PromptSpec?.PromptId,
            Timestamp            = DateTimeOffset.UtcNow,
            IsSecurityRelevant   = decision.Outcome != AuthorizationOutcome.Authorized
        });
    }
}
