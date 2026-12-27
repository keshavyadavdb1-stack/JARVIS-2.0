using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-MK-01 — IMemoryWrite
/// Records a completed turn or explicit user-directed memory into appropriate stores.
/// Async / off the turn-response critical path (fire and confirm).
/// Interface Spec §2.10.
///
/// INVARIANT: A record's sensitivity classification, once set, is never silently downgraded.
/// </summary>
public interface IMemoryWrite
{
    Task<MemoryWriteResult> WriteAsync(MemoryWriteRequest request, CancellationToken ct = default);
}

/// <summary>
/// IFC-MK-02 — IMemoryRetrieve
/// Unified retrieval across all memory store types (ADR-025 single-facade design).
/// Interface Spec §2.10.
///
/// INVARIANT: Never returns an item whose sensitivity exceeds the caller-specified ceiling.
/// </summary>
public interface IMemoryRetrieve
{
    Task<MemoryRetrievalResult> RetrieveAsync(MemoryRetrievalQuery query, CancellationToken ct = default);
}

/// <summary>
/// IFC-MK-03 — IMemoryGovernance
/// User-facing inspect/correct/delete/export. User-initiated ONLY.
/// No plugin or AI path may invoke this without a separately-authorized capability (CAP-MEM-003).
/// ADR-027, Interface Spec §2.10.
///
/// INVARIANT: Deletion is NOT complete until ALL derived indexes (vector, lexical, graph) are purged.
/// Reports PartiallyComplete with specific remaining index — never falsely reports Complete.
/// </summary>
public interface IMemoryGovernance
{
    Task<MemoryGovernanceResult> DeleteAsync(MemorySelector selector, CancellationToken ct = default);
    Task<MemoryGovernanceResult> CorrectAsync(Guid recordId, string correctedContent, CancellationToken ct = default);
    Task<MemoryExportResult> ExportAsync(MemorySelector selector, CancellationToken ct = default);
    Task<IReadOnlyList<MemoryRecord>> ViewAsync(MemorySelector selector, CancellationToken ct = default);
}

// --- Supporting types ---

public sealed record MemoryWriteRequest
{
    public required MemoryRecordType RecordType { get; init; }
    public required string Content { get; init; }
    public required PrivacyTier SensitivityClassification { get; init; }
    public required string ProvenanceSource { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public Guid? SessionOnly { get; init; }
}

public sealed record MemoryWriteResult(bool Committed, string? FailureDetail = null)
{
    public Guid? RecordId { get; init; }
}

public sealed record MemoryRetrievalQuery
{
    public required string Query { get; init; }
    public required PrivacyTier SensitivityCeiling { get; init; }  // Enforced by this module
    public required CorrelationId CorrelationId { get; init; }
    public required TimeSpan Deadline { get; init; }
    public IReadOnlyList<MemoryRecordType>? SourceFilter { get; init; }
    public DateTimeOffset? NotOlderThan { get; init; }
    public Guid? SessionId { get; init; }
    public bool MatchFactTopic { get; init; }
    public bool SessionNotesOnly { get; init; }
    public int MaxResults { get; init; } = 10;
    /// <summary>Capability performing the retrieval, for memory access control. Null = system default.</summary>
    public string? RequestingCapabilityId { get; init; }
}

public sealed record MemoryRetrievalResult
{
    public required IReadOnlyList<MemoryRecord> Candidates { get; init; }
    public bool HasExpiredMatch { get; init; }
    public required bool IsPartialSource { get; init; }  // Some source unavailable
    public required CorrelationId CorrelationId { get; init; }
}

public sealed record MemoryRecord
{
    public required Guid RecordId { get; init; }
    public required MemoryRecordType RecordType { get; init; }
    public required string Content { get; init; }
    public required PrivacyTier SensitivityClassification { get; init; }
    public required string ProvenanceSource { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastConfirmedAt { get; init; }
    public required double Confidence { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string? ProvenanceNote { get; init; }
}

public enum MemoryRecordType
{
    WorkingMemory,
    ConversationArchive,
    ExplicitPreference,
    SemanticPersonalMemory,
    EpisodicMemory,
    KnowledgeGraphNode
}

public sealed record MemorySelector
{
    public Guid? RecordId { get; init; }
    public MemoryRecordType? Category { get; init; }
    public bool AllRecords { get; init; }
}

public sealed class MemoryGovernanceResult
{
    public required bool Complete { get; init; }
    public required bool PartiallyComplete { get; init; }
    public string? RemainingIndexDescription { get; init; }  // Present when PartiallyComplete = true
    public string? FailureDetail { get; init; }

    public static MemoryGovernanceResult Success() => new() { Complete = true, PartiallyComplete = false };
    /// <summary>The selected record does not exist (or was already deleted): nothing changed.</summary>
    public bool RecordMissing { get; init; }
    public static MemoryGovernanceResult Missing(Guid recordId) => new()
    {
        Complete = false, PartiallyComplete = false, RecordMissing = true,
        FailureDetail = $"Record {recordId} not found or already deleted."
    };
    public static MemoryGovernanceResult Partial(string remaining) => new() { Complete = false, PartiallyComplete = true, RemainingIndexDescription = remaining };
}

public sealed record MemoryExportResult(byte[] Data, string ContentType, DateTimeOffset ExportedAt);

/// <summary>Matches a fact subject against active temporary notes in a specific session.</summary>
public interface ISessionFactTopics
{
    bool ContainsTopic(Guid sessionId, string topic);
}
