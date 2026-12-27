using JARVIS.Contracts.Interfaces;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.5: PII (Personally Identifiable Information) detection for memory content.
/// Scans memory content for sensitive personal data and recommends privacy tier adjustments.
/// 
/// INVARIANT: PII detection is best-effort and may have false positives/negatives.
/// INVARIANT: Detection results should guide privacy tier assignment, not override explicit user choices.
/// INVARIANT: Detection runs before content is stored, allowing tier adjustment.
/// </summary>
public interface IMemoryPIIDetector
{
    /// <summary>
    /// Detect PII in content and recommend privacy tier.
    /// </summary>
    Task<PIIDetectionResult> DetectAsync(
        string content,
        PrivacyTier currentTier,
        CancellationToken ct = default);

    /// <summary>
    /// Detect specific PII types in content.
    /// </summary>
    Task<IReadOnlyList<PIIMatch>> FindPIIAsync(
        string content,
        CancellationToken ct = default);

    /// <summary>
    /// Redact detected PII from content (replace with placeholders).
    /// </summary>
    Task<string> RedactPIIAsync(
        string content,
        RedactionMode mode = RedactionMode.Placeholder,
        CancellationToken ct = default);

    /// <summary>
    /// Check if content contains PII of a specific type.
    /// </summary>
    Task<bool> ContainsPIITypeAsync(
        string content,
        PIIType type,
        CancellationToken ct = default);
}

/// <summary>
/// Result of PII detection analysis.
/// </summary>
public sealed record PIIDetectionResult
{
    /// <summary>Whether PII was detected</summary>
    public required bool ContainsPII { get; init; }

    /// <summary>Recommended privacy tier based on detected PII</summary>
    public required PrivacyTier RecommendedTier { get; init; }

    /// <summary>Original tier passed in</summary>
    public required PrivacyTier OriginalTier { get; init; }

    /// <summary>Should the tier be upgraded?</summary>
    public required bool ShouldUpgradeTier { get; init; }

    /// <summary>Types of PII detected</summary>
    public required IReadOnlyList<PIIType> DetectedTypes { get; init; }

    /// <summary>Specific PII matches found</summary>
    public required IReadOnlyList<PIIMatch> Matches { get; init; }

    /// <summary>Confidence level (0.0 to 1.0)</summary>
    public required double Confidence { get; init; }

    /// <summary>Human-readable explanation</summary>
    public string? Explanation { get; init; }
}

/// <summary>
/// A specific PII match in content.
/// </summary>
public sealed record PIIMatch
{
    /// <summary>Type of PII detected</summary>
    public required PIIType Type { get; init; }

    /// <summary>Matched text (may be truncated for privacy)</summary>
    public required string MatchedText { get; init; }

    /// <summary>Start position in original content</summary>
    public required int StartIndex { get; init; }

    /// <summary>Length of matched text</summary>
    public required int Length { get; init; }

    /// <summary>Confidence score (0.0 to 1.0)</summary>
    public required double Confidence { get; init; }

    /// <summary>Pattern or rule that triggered the match</summary>
    public string? DetectionPattern { get; init; }
}

/// <summary>
/// Types of PII that can be detected.
/// </summary>
public enum PIIType
{
    /// <summary>Email address</summary>
    EmailAddress,

    /// <summary>Phone number</summary>
    PhoneNumber,

    /// <summary>Social Security Number (US)</summary>
    SSN,

    /// <summary>Credit card number</summary>
    CreditCardNumber,

    /// <summary>Street address</summary>
    StreetAddress,

    /// <summary>Date of birth</summary>
    DateOfBirth,

    /// <summary>Person's full name</summary>
    FullName,

    /// <summary>IP address</summary>
    IPAddress,

    /// <summary>Driver's license number</summary>
    DriversLicense,

    /// <summary>Passport number</summary>
    PassportNumber,

    /// <summary>Bank account number</summary>
    BankAccountNumber,

    /// <summary>Medical record number</summary>
    MedicalRecordNumber,

    /// <summary>Government ID number (generic)</summary>
    GovernmentID,

    /// <summary>Biometric data reference</summary>
    BiometricData,

    /// <summary>Financial account information</summary>
    FinancialAccount,

    /// <summary>Health information</summary>
    HealthInformation,

    /// <summary>Location coordinates</summary>
    GeoLocation
}

/// <summary>
/// How to redact detected PII.
/// </summary>
public enum RedactionMode
{
    /// <summary>Replace with [REDACTED_TYPE] placeholder</summary>
    Placeholder,

    /// <summary>Replace with asterisks (***)</summary>
    Asterisks,

    /// <summary>Remove entirely</summary>
    Remove,

    /// <summary>Hash the value (deterministic)</summary>
    Hash,

    /// <summary>Keep first/last few characters, mask middle</summary>
    Partial
}
