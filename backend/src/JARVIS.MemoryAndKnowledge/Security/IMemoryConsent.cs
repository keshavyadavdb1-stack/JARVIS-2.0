using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.4: Consent management for memory operations.
/// Tracks user consent for data collection, storage, and processing.
/// Ensures compliance with privacy regulations (GDPR, CCPA, etc.).
/// 
/// INVARIANT: Memory operations that require consent cannot proceed without valid consent.
/// INVARIANT: Consent can be withdrawn at any time - system must honor withdrawal immediately.
/// INVARIANT: Consent records are immutable (append-only with versioning).
/// </summary>
public interface IMemoryConsent
{
    /// <summary>
    /// Check if user has given consent for a specific purpose.
    /// </summary>
    Task<bool> HasConsentAsync(
        string userId,
        ConsentPurpose purpose,
        CancellationToken ct = default);

    /// <summary>
    /// Grant consent for a specific purpose.
    /// </summary>
    Task GrantConsentAsync(
        string userId,
        ConsentPurpose purpose,
        ConsentScope scope = ConsentScope.Ongoing,
        DateTimeOffset? expiresAt = null,
        CancellationToken ct = default);

    /// <summary>
    /// Withdraw consent for a specific purpose.
    /// </summary>
    Task WithdrawConsentAsync(
        string userId,
        ConsentPurpose purpose,
        string? reason = null,
        CancellationToken ct = default);

    /// <summary>
    /// Withdraw all consents for a user (right to be forgotten).
    /// </summary>
    Task WithdrawAllConsentsAsync(
        string userId,
        string? reason = null,
        CancellationToken ct = default);

    /// <summary>
    /// Get all active consents for a user.
    /// </summary>
    Task<IReadOnlyList<ConsentRecord>> GetUserConsentsAsync(
        string userId,
        CancellationToken ct = default);

    /// <summary>
    /// Get consent history for a user (including withdrawn consents).
    /// </summary>
    Task<IReadOnlyList<ConsentRecord>> GetConsentHistoryAsync(
        string userId,
        CancellationToken ct = default);

    /// <summary>
    /// Verify consent is valid for a memory operation.
    /// Checks consent exists, is not expired, and covers the required purpose.
    /// </summary>
    Task<ConsentVerification> VerifyConsentAsync(
        string userId,
        ConsentPurpose purpose,
        PrivacyTier tier,
        CancellationToken ct = default);
}

/// <summary>
/// Represents a consent record.
/// </summary>
public sealed record ConsentRecord
{
    public required Guid ConsentId { get; init; }
    public required string UserId { get; init; }
    public required ConsentPurpose Purpose { get; init; }
    public required ConsentScope Scope { get; init; }
    public required DateTimeOffset GrantedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? WithdrawnAt { get; init; }
    public string? WithdrawalReason { get; init; }
    public required bool IsActive { get; init; }
    public required int Version { get; init; }
}

/// <summary>
/// Result of consent verification.
/// </summary>
public sealed record ConsentVerification
{
    public required bool IsValid { get; init; }
    public required bool ConsentExists { get; init; }
    public required bool IsExpired { get; init; }
    public required bool IsWithdrawn { get; init; }
    public string? FailureReason { get; init; }
    public ConsentRecord? Consent { get; init; }
}

/// <summary>
/// Purpose for which consent is required.
/// </summary>
public enum ConsentPurpose
{
    /// <summary>Store conversation history</summary>
    StoreConversationHistory,
    
    /// <summary>Store explicit preferences</summary>
    StorePreferences,
    
    /// <summary>Store semantic/personal memories</summary>
    StorePersonalMemory,
    
    /// <summary>Store episodic memories (events, activities)</summary>
    StoreEpisodicMemory,
    
    /// <summary>Process data for AI/ML improvements</summary>
    ProcessForImprovements,
    
    /// <summary>Share data with third-party services</summary>
    ShareWithThirdParty,
    
    /// <summary>Use data for analytics</summary>
    Analytics,
    
    /// <summary>Send to cloud providers</summary>
    CloudProcessing
}

/// <summary>
/// Scope of consent.
/// </summary>
public enum ConsentScope
{
    /// <summary>One-time consent (single operation)</summary>
    OneTime,
    
    /// <summary>Session-scoped consent (expires when session ends)</summary>
    Session,
    
    /// <summary>Ongoing consent (remains until withdrawn or expired)</summary>
    Ongoing,
    
    /// <summary>Limited duration (explicit expiration time)</summary>
    Temporary
}
