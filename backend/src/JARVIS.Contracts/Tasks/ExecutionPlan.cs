using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Tasks;

/// <summary>
/// Strongly-typed execution plan for universal task execution.
/// Every user request (simple, compound, or complex) produces one of these.
/// AI plans once → Local orchestrator executes sequentially.
/// </summary>
public sealed record ExecutionPlan
{
    public required string PlanId { get; init; }
    public required string OriginalRequest { get; init; }
    public required string Goal { get; init; }
    public required int Version { get; init; } = 1;
    public required IReadOnlyList<ExecutionStep> Steps { get; init; }
    public required int MaxStepBudget { get; init; }
    public required TimeSpan TimeBudget { get; init; }
    public required RiskTier MaxRiskTier { get; init; }
    public required bool RequiresConfirmation { get; init; }
    public required bool IsAiGenerated { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ExecutionStep
{
    public required int StepIndex { get; init; }
    public string? StepId { get; init; }
    public required CapabilityId CapabilityId { get; init; }
    public required object Arguments { get; init; }
    public required RiskTier DeclaredRiskTier { get; init; }
    public required IdempotencyClass IdempotencyClass { get; init; }
    public required TimeSpan Timeout { get; init; }
    public string? IdempotencyKey { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> DependsOnOutputsFrom { get; init; } = [];
    public IReadOnlyList<OutputReference> ProducesOutputs { get; init; } = [];
    public IReadOnlyList<StepInputBinding> InputBindings { get; init; } = [];
    public StepInputBinding? ForEach { get; init; }
    public StepFailurePolicy FailurePolicy { get; init; } = StepFailurePolicy.StopOnFailure;
}

/// <summary>Binds an argument to a JSON value from a completed step. An empty path selects its whole output.</summary>
public sealed record StepInputBinding(string Argument, string SourceStepId, string OutputPath = "")
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseCurrentItem { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StepBindingTransform? Transform { get; init; }
}

public sealed record StepOutputSelector(string SourceStepId, string OutputPath = "");

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<StepBindingTransformKind>))]
public enum StepBindingTransformKind { ReadableText = 1, ComposeFilePath }

public sealed record StepBindingTransform(StepBindingTransformKind Kind)
{
    public string? Directory { get; init; }
    public StepOutputSelector? DirectoryFrom { get; init; }
    public string? Prefix { get; init; }
    public string? Suffix { get; init; }
    /// <summary>Null preserves the source extension. Empty removes it.</summary>
    public string? Extension { get; init; }
}

public sealed record OutputReference
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string? Description { get; init; }
}

// No CompensateAndStop member: compensation is intentionally not implemented (AUD-002/A1);
// advertising it without a real implementation misreports behavior.
public enum StepFailurePolicy
{
    StopOnFailure,
    ContinueOnFailure
}

public sealed record ExecutionPlanValidationResult
{
    public required ExecutionPlanValidationOutcome Outcome { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public ExecutionStep? OffendingStep { get; init; }
    public bool RequiresUserConfirmation { get; init; }
}

public enum ExecutionPlanValidationOutcome
{
    Valid,
    Invalid,
    RequiresConfirmation
}

public sealed record StepExecutionResult
{
    public required int StepIndex { get; init; }
    public string? StepId { get; init; }
    public required CapabilityId CapabilityId { get; init; }
    public required StepExecutionStatus Status { get; init; }
    public CapabilityResult? CapabilityResult { get; init; }
    public StepVerificationStatus VerificationStatus { get; init; }
    public string? ErrorMessage { get; init; }
    public TimeSpan Duration { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public IReadOnlyDictionary<string, object>? ResolvedArguments { get; init; }
    public IReadOnlyList<StepExecutionResult>? Iterations { get; init; }
}

public enum StepVerificationStatus
{
    NotAssessed,
    IndependentlyVerified,
    HandlerReported,
    Unverified
}

public enum StepExecutionStatus
{
    Pending,
    Authorizing,
    Executing,
    Verifying,
    Completed,
    Failed,
    Skipped,
    Compensated
}

public sealed record ExecutionPlanResult
{
    public required string PlanId { get; init; }
    public required ExecutionPlanStatus Status { get; init; }
    public required IReadOnlyList<StepExecutionResult> StepResults { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset CompletedAt { get; init; }
    public int CompletedStepCount { get; init; }
    public int FailedStepCount { get; init; }
    public string? TerminationReason { get; init; }
    public string? FinalResponse { get; init; }
}

public enum ExecutionPlanStatus
{
    Pending,
    Validating,
    Authorizing,
    Executing,
    Completed,
    PartialSuccess,
    Failed,
    Cancelled,
    RequiresReconciliation
}

public sealed record StepContext
{
    public required int CurrentStepIndex { get; init; }
    public required IReadOnlyDictionary<string, object> StepOutputs { get; init; }
    public required IReadOnlyDictionary<int, CapabilityResult> StepResults { get; init; }
    public required IReadOnlyDictionary<int, Dictionary<string, object>> ResolvedArguments { get; init; }
    public required ExecutionPlan Plan { get; init; }
}
