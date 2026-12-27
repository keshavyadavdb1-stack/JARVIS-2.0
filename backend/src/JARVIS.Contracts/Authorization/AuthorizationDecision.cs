namespace JARVIS.Contracts.Authorization;

/// <summary>
/// The three possible outcomes of IFC-PT-01 IAuthorizeExecution.
/// Interface Spec §2.6 — fail-closed means any error = Denied, never Authorized.
/// </summary>
public enum AuthorizationOutcome
{
    Authorized,
    Denied,
    RequiresConfirmation
}

/// <summary>
/// Discriminated result returned by IAuthorizeExecution (IFC-PT-01).
/// </summary>
public sealed class AuthorizationDecision
{
    private AuthorizationDecision() { }

    public AuthorizationOutcome Outcome { get; private init; }

    /// <summary>Present when Outcome = Authorized. Cryptographically bound to capability + args.</summary>
    public AuthorizationToken? Token { get; private init; }

    /// <summary>Present when Outcome = Denied. Human-readable reason for audit log.</summary>
    public string? DenialReason { get; private init; }

    /// <summary>Machine-readable denial code for structured audit.</summary>
    public DenialCode? Code { get; private init; }

    /// <summary>Present when Outcome = RequiresConfirmation. Describes the prompt to show the user.</summary>
    public ConfirmationPromptSpec? PromptSpec { get; private init; }

    // --- Factory methods ---

    public static AuthorizationDecision Authorized(AuthorizationToken token) => new()
    {
        Outcome = AuthorizationOutcome.Authorized,
        Token = token
    };

    public static AuthorizationDecision Denied(DenialCode code, string reason) => new()
    {
        Outcome = AuthorizationOutcome.Denied,
        Code = code,
        DenialReason = reason
    };

    public static AuthorizationDecision NeedsConfirmation(ConfirmationPromptSpec spec) => new()
    {
        Outcome = AuthorizationOutcome.RequiresConfirmation,
        PromptSpec = spec
    };
}

public enum DenialCode
{
    UnknownCapability,
    InsufficientPermission,
    TokenExpired,
    TokenReplayed,
    TokenSignatureInvalid,
    TokenCapabilityMismatch,
    TokenArgumentHashMismatch,
    PolicyEvaluationError,       // Always resolves to Denied per fail-closed invariant
    UnatendedContextForbidden,
    PrivacyConstraintViolation
}

/// <summary>
/// Describes the permission prompt that Policy and Trust wants Product Shell to render
/// via IFC-PS-02 IPermissionPromptSurface.
/// </summary>
public sealed record ConfirmationPromptSpec
{
    public required string PromptId { get; init; }
    public required string CapabilityId { get; init; }
    public required string CapabilityDisplayName { get; init; }
    public required RiskTierDisplay RiskTier { get; init; }
    public required string ScopeDescription { get; init; }
    public required string RequestingModuleIdentity { get; init; }
    public required IReadOnlyList<PermissionGrantScope> AvailableScopes { get; init; }

    /// <summary>What exactly is being approved, when the capability can say. May hold personal data: show it, never log it.</summary>
    public string? Details { get; init; }
}

public enum RiskTierDisplay { Low, Medium, High, Critical }

public enum PermissionGrantScope
{
    AllowOnce,
    AllowForSession,
    AllowPersistent,

    /// <summary>Always deny: stored until the user removes it. Only ever the result of an explicit choice.</summary>
    Deny,

    /// <summary>Deny this operation only. Closing, cancelling or not answering a prompt means this.</summary>
    DenyOnce,

    /// <summary>Deny the capability for the rest of this conversation.</summary>
    DenyForSession
}

public static class PermissionGrantScopes
{
    /// <summary>Anything that is not an explicit approval is a denial.</summary>
    public static bool IsDenial(this PermissionGrantScope scope) => scope is not
        (PermissionGrantScope.AllowOnce or PermissionGrantScope.AllowForSession or PermissionGrantScope.AllowPersistent);
}
