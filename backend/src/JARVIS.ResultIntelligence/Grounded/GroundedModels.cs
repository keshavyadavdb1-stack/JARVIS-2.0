using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;

namespace JARVIS.ResultIntelligence.Grounded;

public enum GroundedOutcomeStatus
{
    Success,
    Failed,
    Denied,
    Skipped,
    Partial,
    Indeterminate,
    Unverified,
    Unavailable,
    MutatingNotReasoned,
    UnclassifiedNotReasoned
}

public enum GroundedFieldKind
{
    Number,
    Text,
    Boolean,
    Timestamp,
    List,
    Object
}

public enum MeasurementDimension
{
    None,
    Percent,
    Size,
    TimeDuration,
    Count,
    Ratio,
    Timestamp,
    Unknown
}

public enum CapturedAtSource
{
    None,
    PayloadTimestamp,
    ExecutionTimestamp
}

public enum ResultFreshness
{
    Fresh,
    Stale,
    Unknown
}

public sealed record GroundedListRow
{
    /// <summary>Whitelisted item fields; keys are descriptor field names.</summary>
    public required IReadOnlyDictionary<string, GroundedFieldValue> Fields { get; init; }

    /// <summary>Value of the descriptor's item label field, when present.</summary>
    public string? Label { get; init; }
}

public sealed record GroundedFieldValue
{
    public required string Name { get; init; }
    public string? DisplayName { get; init; }
    public GroundedFieldKind Kind { get; init; }
    public double? Number { get; init; }
    public string? Text { get; init; }
    public bool? Boolean { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public string? Unit { get; init; }
    public MeasurementDimension Dimension { get; init; }
    public IReadOnlyList<GroundedListRow>? Rows { get; init; }
    public IReadOnlyList<GroundedFieldValue>? ObjectFields { get; init; }
    public bool IsTruncated { get; init; }
    public bool AllowSnapshot { get; init; } = true;
}

/// <summary>
/// One capability execution outcome, reduced to whitelisted, typed, privacy-classified fields.
/// Failed, partial, indeterminate, unverified, mutating and unknown results never carry facts.
/// </summary>
public sealed record GroundedResult
{
    public required int StepIndex { get; init; }
    public string? StepId { get; init; }
    public required CapabilityId CapabilityId { get; init; }
    public required string CapabilityDisplayName { get; init; }
    public required GroundedOutcomeStatus Outcome { get; init; }
    public CapabilityFailureCause? FailureCause { get; init; }
    public string? FailureMessage { get; init; }
    public string? ReconciliationGuidance { get; init; }
    public string? CompensationRequired { get; init; }
    public StepVerificationStatus VerificationStatus { get; init; }
    public PrivacyTier Sensitivity { get; init; }
    public bool IsReadOnly { get; init; }
    public bool IsMutating { get; init; }
    public bool PayloadCollected { get; init; }
    public string? ExclusionReason { get; init; }
    public DateTimeOffset? CapturedAt { get; init; }
    public CapturedAtSource CapturedAtSource { get; init; }
    public ResultFreshness Freshness { get; init; }
    public bool IsStale => Freshness == ResultFreshness.Stale;
    public bool EligibleForReasoning { get; init; }
    public bool EligibleForCloud => EligibleForReasoning && Sensitivity <= PrivacyTier.Sensitive;
    public IReadOnlyList<GroundedFieldValue> Fields { get; init; } = [];
    public IReadOnlyList<string> MissingInformation { get; init; } = [];
    public string? ProvenanceNote { get; init; }

    public GroundedFieldValue? Field(string name) =>
        Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
}
