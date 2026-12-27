namespace JARVIS.Contracts.Events;

// EVT-10
public sealed record MemoryWritten : JarvisEventBase
{
    public required Guid RecordId { get; init; }
    public required string StoreType { get; init; }
    public required string SensitivityClassification { get; init; }
    // Content is NOT included — announces existence, not content
}

/// <summary>
/// EVT-11 — Published ONLY after FULL CASCADE completion (canonical + all derived indexes).
/// EXACTLY-ONCE EFFECT: unique EventId + subscriber deduplication.
/// Sensitivity: Privacy-Critical. Unconditional Audit sink.
/// Publishing before full cascade = Critical defect against ADR-027.
/// </summary>
public sealed record MemoryDeleted : JarvisEventBase
{
    public required IReadOnlyList<Guid> DeletedRecordIds { get; init; }
    public required string DeletionScope { get; init; }  // "single" | "category" | "all"
    public required bool CascadeComplete { get; init; }  // Must be true before publishing
}

/// <summary>
/// EVT-21 — Added per Engineering Review Board finding HIGH-02.
/// Published ONLY after canonical record AND all derived indexes reflect the corrected value.
/// EXACTLY-ONCE EFFECT. Sensitivity: Privacy-Critical.
/// </summary>
public sealed record MemoryCorrected : JarvisEventBase
{
    public required Guid RecordId { get; init; }
    public required string ProvenancePointer { get; init; }   // Reference to prior version, NOT raw content
    public required string NewValueSummary { get; init; }
    public required string CorrectionSource { get; init; }    // "user-initiated" | "system-detected"
    public required bool CascadeComplete { get; init; }       // Must be true before publishing
}
