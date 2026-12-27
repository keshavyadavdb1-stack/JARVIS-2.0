using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.2: Fine-grained access control for memory records.
/// Enforces that components and plugins can only access memory records
/// appropriate to their authorization level.
/// 
/// INVARIANT: Access decisions are audited (all grant/revoke/check operations).
/// INVARIANT: Default-deny for Sensitive and above (explicit grant required).
/// INVARIANT: Internal tier is accessible to all authenticated components.
/// </summary>
public interface IMemoryAccessControl
{
    /// <summary>
    /// Check if a capability has read access to the specified privacy tier.
    /// </summary>
    Task<bool> CanReadAsync(PrivacyTier tier, string capabilityId, CancellationToken ct = default);

    /// <summary>
    /// Check if a capability has write access to the specified privacy tier.
    /// </summary>
    Task<bool> CanWriteAsync(PrivacyTier tier, string capabilityId, CancellationToken ct = default);

    /// <summary>
    /// Get the maximum privacy tier a capability is authorized to access.
    /// Returns Internal if no explicit grant exists (default authorization).
    /// </summary>
    Task<PrivacyTier> GetMaxAccessTierAsync(string capabilityId, CancellationToken ct = default);

    /// <summary>
    /// Grant access to a capability up to the specified privacy tier.
    /// </summary>
    /// <param name="capabilityId">Capability identifier (e.g., "CAP-MEM-001")</param>
    /// <param name="maxTier">Maximum privacy tier accessible</param>
    /// <param name="duration">Grant duration (null = persistent, else temporary)</param>
    /// <param name="grantType">Type of grant: Session, Persistent, Temporary</param>
    Task GrantAccessAsync(
        string capabilityId,
        PrivacyTier maxTier,
        TimeSpan? duration = null,
        AccessGrantType grantType = AccessGrantType.Session,
        CancellationToken ct = default);

    /// <summary>
    /// Revoke all access grants for a capability.
    /// </summary>
    Task RevokeAccessAsync(string capabilityId, CancellationToken ct = default);

    /// <summary>
    /// Get all active access grants (for audit/review).
    /// </summary>
    Task<IReadOnlyList<AccessGrant>> GetActiveGrantsAsync(CancellationToken ct = default);
}

/// <summary>
/// Represents an access grant for a capability.
/// </summary>
public sealed record AccessGrant
{
    public required string CapabilityId { get; init; }
    public required PrivacyTier MaxTier { get; init; }
    public required DateTimeOffset GrantedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public required AccessGrantType GrantType { get; init; }
    public required string GrantedBy { get; init; }  // User or system that granted access
}

/// <summary>
/// Type of access grant.
/// </summary>
public enum AccessGrantType
{
    /// <summary>Session-scoped grant (expires when session ends)</summary>
    Session,
    
    /// <summary>Persistent grant (remains until explicitly revoked)</summary>
    Persistent,
    
    /// <summary>Temporary grant (expires after specified duration)</summary>
    Temporary
}
