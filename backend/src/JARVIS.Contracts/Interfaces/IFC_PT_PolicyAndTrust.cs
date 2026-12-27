using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-PT-01 — IAuthorizeExecution
/// THE SOLE gate for any consequential action.
/// ADR-014, Interface Spec §2.6.
///
/// INVARIANT: Fail-closed. Any internal error resolves to Denied, NEVER Authorized.
/// INVARIANT: 100% of calls logged to Audit sink — not sampled.
/// INVARIANT: Policy evaluation is purely local and synchronous; no external calls allowed.
/// </summary>
public interface IAuthorizeExecution
{
    /// <summary>
    /// Evaluate whether the requesting module may invoke the capability with these arguments.
    ///
    /// Returns:
    ///   Authorized(token) — proceed; token must be passed to IInvokeCapability
    ///   Denied(code, reason) — do not proceed; do not retry without resolving the denial
    ///   RequiresConfirmation(spec) — show prompt via IPermissionPromptSurface; re-call after
    /// </summary>
    AuthorizationDecision Authorize(AuthorizationRequest request);

    /// <summary>
    /// Issue an authorization token for a capability that was pre-approved at the plan level.
    /// This bypasses the normal policy evaluation since the plan (including this step) was
    /// already approved by the user via plan-level prompt. The token is still bound to the
    /// exact capability ID, arguments, and correlation ID.
    /// </summary>
    AuthorizationToken IssuePreApprovedToken(
        CapabilityId capabilityId,
        object arguments,
        string requestingModuleIdentity,
        CorrelationId correlationId);
}

/// <summary>
/// The complete input to a policy evaluation. All fields influence the decision.
/// </summary>
public sealed record AuthorizationRequest
{
    public required CapabilityId CapabilityId { get; init; }

    /// <summary>
    /// The normalized argument object. Its canonical JSON hash is embedded in the issued token.
    /// </summary>
    public required object Arguments { get; init; }

    public required string RequestingModuleIdentity { get; init; }

    public required CorrelationId CorrelationId { get; init; }

    /// <summary>True when a user is actively present (vs. a scheduled/unattended execution).</summary>
    public required bool IsAttendedSession { get; init; }
    public Guid SessionId { get; init; }

    /// <summary>
    /// Optional: a confirmation decision the user already made for this prompt.
    /// Supplied when re-calling after IPermissionPromptSurface returns.
    /// </summary>
    public UserConfirmationDecision? UserConfirmation { get; init; }
}

public sealed record UserConfirmationDecision
{
    public required string PromptId { get; init; }
    public required PermissionGrantScope Decision { get; init; }
    public required DateTimeOffset DecidedAt { get; init; }
}

/// <summary>
/// IFC-PT-02 — IPermissionGrantStore
/// Records and queries persistent user permission grants.
/// Interface Spec §2.6.
/// </summary>
public interface IPermissionGrantStore
{
    PermissionGrant? GetCurrentGrant(CapabilityId capabilityId, string permissionScope, Guid sessionId = default);

    void RecordGrant(PermissionGrant grant);

    void RevokeGrant(CapabilityId capabilityId, string permissionScope);

    IReadOnlyList<PermissionGrant> GetAllGrants();
}

public sealed record PermissionGrant
{
    public required CapabilityId CapabilityId { get; init; }
    public required string PermissionScope { get; init; }
    public required PermissionGrantScope Scope { get; init; }
    public Guid SessionId { get; init; }
    public required DateTimeOffset GrantedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public required string GrantedViaPromptId { get; init; }

    public bool IsExpired(DateTimeOffset? now = null) =>
        ExpiresAt.HasValue && (now ?? DateTimeOffset.UtcNow) >= ExpiresAt.Value;
}
