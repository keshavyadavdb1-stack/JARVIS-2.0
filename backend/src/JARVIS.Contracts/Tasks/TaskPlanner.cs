using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.Contracts.Tasks;

/// <summary>
/// IFC-TP-01 — ITaskPlanner
/// Plans a complete execution plan from a user request using AI.
/// AI planning phase ends here — plan is then executed locally.
/// </summary>
public interface ITaskPlanner
{
    Task<PlanResult> CreatePlanAsync(
        string userRequest,
        IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
        ExecutionPlanConstraints constraints,
        CancellationToken ct = default);
}

public sealed record PlanResult
{
    public ExecutionPlan? Plan { get; init; }
    public bool Failed { get; init; }
    public string? FailureReason { get; init; }
    /// <summary>True when no AI provider answered: <see cref="FailureReason"/> is then written for the user.</summary>
    public bool ProviderUnavailable { get; init; }
}

public sealed record ExecutionPlanConstraints
{
    public ContextPackage? Context { get; init; }
    public TaskPlanningBudget? PlanningBudget { get; init; }
    public Func<ExecutionPlan, string?>? ValidateIntent { get; init; }
    public bool StopOnFailure { get; init; }
    public required int MaxSteps { get; init; } = 10;
    public required TimeSpan TimeBudget { get; init; } = TimeSpan.FromSeconds(60);
    public required int MaxTokens { get; init; } = 2000;
    public required bool AllowHighRisk { get; init; } = false;
}

/// <summary>
/// IFC-TP-02 — IExecutionPlanValidator
/// Validates an execution plan against capability schemas and policy.
/// </summary>
public interface IExecutionPlanValidator
{
    ExecutionPlanValidationResult Validate(ExecutionPlan plan);
}

/// <summary>
/// IFC-TP-03 — ITaskOrchestrator
/// Executes a validated plan sequentially using existing capabilities.
/// AI planning has ENDED — this runs entirely locally.
/// </summary>
public interface ITaskOrchestrator
{
    IAsyncEnumerable<PlanExecutionUpdate> ExecuteAsync(
        ExecutionPlan plan,
        Guid sessionId,
        CorrelationId correlationId,
        bool isAttendedSession,
        bool planPreApproved = false,
        string? approvedPlanFingerprint = null,
        CancellationToken ct = default);
}

public sealed record PlanExecutionUpdate
{
    public required CorrelationId CorrelationId { get; init; }
    public required PlanExecutionState State { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public int? CurrentStepIndex { get; init; }
    public string? StatusMessage { get; init; }
    public StepExecutionResult? StepResult { get; init; }
    public ExecutionPlanResult? FinalResult { get; init; }
    public string? AssistantTextFragment { get; init; }
}

public enum PlanExecutionState
{
    Validating,
    Validated,
    Authorizing,
    Executing,
    StepCompleted,
    StepFailed,
    StepSkipped,
    Verifying,
    Composing,
    Completed,
    PartialSuccess,
    Failed,
    Cancelled,
    RequiresReconciliation
}
