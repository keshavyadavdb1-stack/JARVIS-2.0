using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Grounded;

namespace JARVIS.ResultIntelligence.Reasoning;

/// <summary>Requirement kinds the reasoner understands (Phase 4C maps its requirement kinds onto these).</summary>
public enum ReasoningRequirementKind
{
    InformationRead,
    Comparison,
    Assessment,
    Explanation,
    Filtering,
    Ranking,
    NonExecutableResponse
}

/// <summary>Neutral requirement view independent of the Phase 4C RequestStructure implementation.</summary>
public sealed record ReasoningRequirement(
    string Id,
    ReasoningRequirementKind Kind,
    IReadOnlyList<string> InputRequirementIds,
    string SourceText,
    CapabilityId? CapabilityId = null,
    bool Unresolved = false,
    bool HandledByCapability = false,
    ReasoningFilterSpec? Filter = null)
{
    public bool IsResponseRequirement => Kind is not ReasoningRequirementKind.InformationRead;
}

/// <summary>
/// Structured filter/selection predicate for list results. Carries an optional numeric threshold
/// and/or label selection (for example the explicitly requested drives by row label).
/// </summary>
public sealed record ReasoningFilterSpec(
    string ListField,
    string MetricField,
    FilterOperator Operator = FilterOperator.Equal,
    double Threshold = 0,
    string? LabelField = null,
    FilterLabelOperator LabelOperator = FilterLabelOperator.Any,
    IReadOnlyList<string>? Labels = null,
    bool ApplyNumeric = true,
    string? MetricDisplayName = null)
{
    public bool IsLabelSelection => LabelOperator != FilterLabelOperator.Any && Labels is { Count: > 0 };
}

public enum FilterOperator { GreaterThan, GreaterOrEqual, LessThan, LessOrEqual, Equal }

public enum FilterLabelOperator { Any, In, NotIn }

/// <summary>
/// Neutral projection of the Phase 4C RequirementResultLink contract: links one requirement to
/// the executed step result(s) that can satisfy it. Never produced by the reasoner.
/// </summary>
public sealed record RequirementResultLinkView(
    string RequirementId,
    ReasoningRequirementKind Kind,
    IReadOnlyList<string> InputRequirementIds,
    IReadOnlyList<CapabilityId> RequiredReadCapabilities,
    int? StepIndex,
    StepExecutionResult? StepResult,
    bool Satisfied)
{
    /// <summary>Why no validated step result is associated with the requirement, when unsatisfied.</summary>
    public string? AssociationReason { get; init; }
}

/// <summary>Everything the reasoner receives from orchestration after execution has completed.</summary>
public sealed record ResultReasoningRequest
{
    public Guid SessionId { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required string UserRequestText { get; init; }
    public IReadOnlyList<StepExecutionResult> StepResults { get; init; } = [];
    public IReadOnlyList<ReasoningRequirement> Requirements { get; init; } = [];
    public IReadOnlyList<RequirementResultLinkView> Links { get; init; } = [];
    public TaskPlanningBudget? PlanningBudget { get; init; }
    /// <summary>True when the request asks for current/live values (context snapshot reuse is not allowed).</summary>
    public bool RequestsCurrentMeasurement { get; init; }
}

public enum ReasoningStrategy
{
    None,
    LocalDeterministic,
    LocalWithBoundedSynthesis,
    LocalFallbackAfterSynthesisFailure,
    LocalFallbackUnsupported
}

public enum ResultReasoningStatus
{
    NoReasoningRequired,
    Completed,
    CompletedWithFallback,
    MissingInformationOnly,
    Failed
}

public sealed record MissingInformationSlot(string CapabilityId, string Reason);

public sealed record ResultReasoningOutcome
{
    public required ResultReasoningStatus Status { get; init; }
    public required ReasoningStrategy Strategy { get; init; }
    public required string DisplayText { get; init; }
    public IReadOnlyList<GroundedResult> GroundedResults { get; init; } = [];
    public IReadOnlyList<ComputedFact> Facts { get; init; } = [];
    public IReadOnlyList<MissingInformationSlot> Missing { get; init; } = [];
    public bool UsedProvider { get; init; }
    public int ProviderCalls { get; init; }
    public string? ProviderUsed { get; init; }
    public int ProviderTokensConsumed { get; init; }
    public PrivacyTier MaxTransmittedSensitivity { get; init; }
    public string? SynthesisFallbackReason { get; init; }
    public string? FailureReason { get; init; }
}
