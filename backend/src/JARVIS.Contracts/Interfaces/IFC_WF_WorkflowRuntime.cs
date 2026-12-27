using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-WF-01 — IWorkflowExecution
/// Starts, resumes, or cancels a durable workflow run.
/// Interface Spec §2.12.
///
/// INVARIANT: Workflows invoke capabilities ONLY through IFC-CP-01 — never a bypass.
/// INVARIANT: A crash during step N resumes from last checkpoint — never re-executes a committed non-idempotent step.
/// INVARIANT: A step returning Indeterminate → run marked Suspended(RequiresReconciliation).
///            Never auto-retried. Never treated as Failure or Success.
/// </summary>
public interface IWorkflowExecution
{
    Task<WorkflowRunHandle> StartAsync(
        string workflowDefinitionId,
        object initialArguments,
        CorrelationId correlationId,
        CancellationToken ct = default);

    IAsyncEnumerable<WorkflowStepProgress> ResumeAsync(
        Guid runId,
        CancellationToken ct = default);

    Task CancelAsync(Guid runId, CancellationToken ct = default);

    Task<WorkflowRunState?> GetStateAsync(Guid runId, CancellationToken ct = default);
}

public sealed record WorkflowRunHandle(Guid RunId, string DefinitionId, DateTimeOffset StartedAt);

public sealed record WorkflowStepProgress
{
    public required Guid RunId { get; init; }
    public required int StepIndex { get; init; }
    public required WorkflowRunStatus Status { get; init; }
    public string? StepDescription { get; init; }
    public bool IsTerminal { get; init; }
}

public sealed record WorkflowRunState
{
    public required Guid RunId { get; init; }
    public required string DefinitionId { get; init; }
    public required WorkflowRunStatus Status { get; init; }
    public required int CurrentStepIndex { get; init; }
    public string? SuspensionReason { get; init; }  // Present when Suspended
    public DateTimeOffset? CompletedAt { get; init; }
}

public enum WorkflowRunStatus
{
    Started,
    StepExecuting,
    Checkpointed,
    Suspended,                  // Awaiting approval or reconciliation
    SuspendedRequiresReconciliation,  // Indeterminate step — user/admin must resolve
    Compensating,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// PHASE 2: ICompensationCoordinator
/// Handles workflow compensation (rollback/undo) for failed workflows.
/// 
/// Compensation runs in reverse order (LIFO) to undo completed steps when a workflow fails.
/// Only compensable capabilities (per metadata) are compensated; non-compensable steps are skipped.
/// </summary>
public interface ICompensationCoordinator
{
    /// <summary>
    /// Compensate a failed workflow by undoing completed steps in reverse order.
    /// </summary>
    /// <param name="runId">Workflow run to compensate</param>
    /// <param name="fromStepIndex">Step index where failure occurred</param>
    /// <param name="reason">Reason for compensation</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Compensation result</returns>
    Task<object> CompensateAsync(
        Guid runId,
        int fromStepIndex,
        string reason,
        CancellationToken ct = default);
}
