using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Authorization;

/// <summary>
/// Cryptographically signed, single-use token issued exclusively by Policy and Trust
/// after a successful IFC-PT-01 authorization decision.
///
/// Interface Spec §2.6.1 — Authorization Token Contract.
///
/// Five validation checks enforced by Capability Platform on every IFC-CP-01 call:
///   1. Signature valid (signed by Policy and Trust's current signing key)
///   2. Not expired (default TTL: 30 seconds)
///   3. Not previously consumed (single-use replay ledger)
///   4. Capability ID matches exactly
///   5. Argument hash matches exactly
///
/// All five checks must pass. Failure of any one = Unauthorized.
/// </summary>
public sealed record AuthorizationToken
{
    /// <summary>Unique ID used for single-use replay protection ledger.</summary>
    public required Guid TokenId { get; init; }

    /// <summary>The one capability this token authorizes. Binding: presenting for any other = Unauthorized.</summary>
    public required string CapabilityId { get; init; }

    /// <summary>
    /// SHA-256 of the canonical JSON serialization of the normalized argument set.
    /// Prevents reuse of a token issued for one argument set against different arguments.
    /// </summary>
    public required string ArgumentHash { get; init; }

    /// <summary>Identity of the requesting module (from ModuleIdentity constants).</summary>
    public required string RequestingModuleIdentity { get; init; }

    /// <summary>UTC timestamp when this token was issued by Policy and Trust.</summary>
    public required DateTimeOffset IssuedAt { get; init; }

    /// <summary>UTC timestamp after which this token is expired. Default: IssuedAt + 30 seconds.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Turn or workflow-run correlation ID for audit trail cross-referencing.</summary>
    public required CorrelationId CorrelationId { get; init; }

    /// <summary>
    /// HMAC-SHA256 signature over (TokenId + CapabilityId + ArgumentHash +
    /// RequestingModuleIdentity + IssuedAt + ExpiresAt), signed by Policy and Trust's
    /// current signing key (managed by Infrastructure via ISecretsAdapter).
    /// Base64-encoded.
    /// </summary>
    public required string Signature { get; init; }

    public bool IsExpired(DateTimeOffset? now = null) =>
        (now ?? DateTimeOffset.UtcNow) >= ExpiresAt;
}
