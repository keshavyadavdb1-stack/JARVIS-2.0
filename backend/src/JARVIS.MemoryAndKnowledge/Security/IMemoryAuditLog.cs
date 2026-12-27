using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.3: Audit logging for memory operations.
/// Provides tamper-evident logging of all memory access, modifications, and security events.
/// 
/// INVARIANT: All audit entries are append-only (never updated or deleted).
/// INVARIANT: Security-relevant events (access denied, encryption failures) are always logged.
/// INVARIANT: Audit log includes sufficient detail for forensics and compliance.
/// </summary>
public interface IMemoryAuditLog
{
    /// <summary>
    /// Log a memory read operation.
    /// </summary>
    Task LogReadAsync(
        string capabilityId,
        Guid recordId,
        PrivacyTier tier,
        bool accessGranted,
        string? denialReason = null,
        CancellationToken ct = default);

    /// <summary>
    /// Log a memory write operation.
    /// </summary>
    Task LogWriteAsync(
        string capabilityId,
        Guid recordId,
        PrivacyTier tier,
        MemoryRecordType recordType,
        bool wasEncrypted,
        bool accessGranted,
        string? denialReason = null,
        CancellationToken ct = default);

    /// <summary>
    /// Log a memory delete operation.
    /// </summary>
    Task LogDeleteAsync(
        string capabilityId,
        Guid recordId,
        PrivacyTier tier,
        bool accessGranted,
        string? denialReason = null,
        CancellationToken ct = default);

    /// <summary>
    /// Log an access grant modification.
    /// </summary>
    Task LogAccessGrantChangeAsync(
        string capabilityId,
        PrivacyTier newMaxTier,
        AccessGrantType grantType,
        DateTimeOffset? expiresAt,
        string grantedBy,
        CancellationToken ct = default);

    /// <summary>
    /// Log an access grant revocation.
    /// </summary>
    Task LogAccessRevocationAsync(
        string capabilityId,
        string revokedBy,
        CancellationToken ct = default);

    /// <summary>
    /// Log an encryption/decryption event.
    /// </summary>
    Task LogEncryptionEventAsync(
        Guid recordId,
        EncryptionEventType eventType,
        bool success,
        string? errorDetail = null,
        CancellationToken ct = default);

    /// <summary>
    /// Log a security violation (e.g., tampered ciphertext, unauthorized access attempt).
    /// </summary>
    Task LogSecurityViolationAsync(
        string capabilityId,
        string violationType,
        string description,
        Guid? recordId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Query audit log entries for a specific record.
    /// </summary>
    Task<IReadOnlyList<AuditEntry>> GetAuditTrailAsync(
        Guid recordId,
        DateTimeOffset? since = null,
        CancellationToken ct = default);

    /// <summary>
    /// Query audit log entries for a specific capability.
    /// </summary>
    Task<IReadOnlyList<AuditEntry>> GetCapabilityAuditTrailAsync(
        string capabilityId,
        DateTimeOffset? since = null,
        CancellationToken ct = default);

    /// <summary>
    /// Get security violations within a time range.
    /// </summary>
    Task<IReadOnlyList<AuditEntry>> GetSecurityViolationsAsync(
        DateTimeOffset? since = null,
        int maxResults = 100,
        CancellationToken ct = default);
}

/// <summary>
/// Represents a single audit log entry.
/// </summary>
public sealed record AuditEntry
{
    public required Guid AuditId { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public required AuditEventType EventType { get; init; }
    public required string CapabilityId { get; init; }
    public Guid? RecordId { get; init; }
    public PrivacyTier? PrivacyTier { get; init; }
    public required bool Success { get; init; }
    public string? DenialReason { get; init; }
    public string? AdditionalData { get; init; }
    public required bool IsSecurityRelevant { get; init; }
}

/// <summary>
/// Types of auditable events.
/// </summary>
public enum AuditEventType
{
    MemoryRead,
    MemoryWrite,
    MemoryDelete,
    AccessGranted,
    AccessRevoked,
    EncryptionSuccess,
    EncryptionFailure,
    DecryptionSuccess,
    DecryptionFailure,
    SecurityViolation,
    AccessDenied
}

/// <summary>
/// Types of encryption events.
/// </summary>
public enum EncryptionEventType
{
    Encrypt,
    Decrypt,
    KeyRotation,
    KeyGeneration
}
