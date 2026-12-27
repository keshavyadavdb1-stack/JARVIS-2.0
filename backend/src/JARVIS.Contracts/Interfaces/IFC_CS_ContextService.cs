using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-CS-01 — IAssembleContext
/// Builds a privacy-filtered, budget-fit context package for a specific AI request.
/// THE SOLE enforcement point for context-privacy filtering (ADR-022).
/// No other module may hand memory content directly to AI Gateway.
/// Interface Spec §2.9.
///
/// INVARIANT: No item classified cloud-excluded ever appears in a package for a cloud-tier target.
/// INVARIANT: Partial retrieval failure → Degraded package, never a hard failure.
/// </summary>
public interface IAssembleContext
{
    Task<ContextPackage> AssembleAsync(
        ContextAssemblyRequest request,
        CancellationToken ct = default);
}

public sealed record ContextAssemblyRequest
{
    public required Guid SessionId { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required ContextRequestType RequestType { get; init; }

    /// <summary>The current user input/query for this turn.</summary>
    public string? CurrentUserInput { get; init; }

    /// <summary>Determines which memory items may be included (cloud-excluded items never sent to cloud tier).</summary>
    public required PrivacyTier TargetProviderPrivacyTier { get; init; }

    public required int TokenBudget { get; init; }
}

public enum ContextRequestType { Conversational, ActionPlanning, Summarization }

public sealed record ContextPackage
{
    public required IReadOnlyList<ContextItem> Items { get; init; }
    public required string ExclusionSummary { get; init; }

    /// <summary>True when one or more context sources were unavailable. Caller may still proceed with a smaller package.</summary>
    public required bool Degraded { get; init; }

    public required int TotalTokensUsed { get; init; }
    public required CorrelationId CorrelationId { get; init; }
}

public sealed record ContextItem
{
    public required ContextItemSource Source { get; init; }
    public required PrivacyTier Sensitivity { get; init; }
    public required string Content { get; init; }
    public required DateTimeOffset AsOf { get; init; }
    public string? ProvenanceNote { get; init; }
}

public enum ContextItemSource
{
    CurrentTurn,
    RecentTurns,
    ExplicitPreference,
    SemanticMemory,
    EpisodicMemory,
    KnowledgeGraph,
    WorkflowState
}

public enum PrivacyTier
{
    /// <summary>May be sent to any provider.</summary>
    Internal,

    /// <summary>May be sent to approved cloud providers with appropriate policy.</summary>
    Sensitive,

    /// <summary>Must never be transmitted to any cloud provider.</summary>
    CloudExcluded,

    /// <summary>Highest sensitivity — memory / PII data.</summary>
    PrivacyCritical
}
