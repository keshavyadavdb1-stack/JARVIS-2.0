using System.Runtime.CompilerServices;
using System.Text.Json;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.WorkflowRuntime;

/// <summary>
/// IFC-WF-01 — durable workflow execution.
///
/// INVARIANT: every step goes through IAuthorizeExecution then IInvokeCapability.
/// INVARIANT: Indeterminate → SuspendedRequiresReconciliation; never auto-retried.
/// INVARIANT: crash resumes from last checkpoint; committed non-idempotent steps are not re-run.
/// </summary>
public sealed class WorkflowExecutionEngine : IWorkflowExecution
{
    private readonly JarvisDatabase _db;
    private readonly IWorkflowDefinitionCatalog _catalog;
    private readonly IAuthorizeExecution _policy;
    private readonly IInvokeCapability _invoke;
    private readonly IEventBus _bus;
    private readonly ILogger<WorkflowExecutionEngine> _logger;

    public WorkflowExecutionEngine(
        JarvisDatabase db,
        IWorkflowDefinitionCatalog catalog,
        IAuthorizeExecution policy,
        IInvokeCapability invoke,
        IEventBus bus,
        ILogger<WorkflowExecutionEngine> logger)
    {
        _db = db;
        _catalog = catalog;
        _policy = policy;
        _invoke = invoke;
        _bus = bus;
        _logger = logger;
    }

    public async Task<WorkflowRunHandle> StartAsync(
        string workflowDefinitionId,
        object initialArguments,
        CorrelationId correlationId,
        CancellationToken ct = default)
    {
        if (!_catalog.TryGet(workflowDefinitionId, out var def) || def is null)
            throw new InvalidOperationException($"Unknown workflow definition '{workflowDefinitionId}'.");

        var runId = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;
        await PersistAsync(runId, def.DefinitionId, WorkflowRunStatus.Started, 0, null, started, null, ct);
        Publish(runId, def.DefinitionId, "None", nameof(WorkflowRunStatus.Started), correlationId);

        return new WorkflowRunHandle(runId, def.DefinitionId, started);
    }

    public async IAsyncEnumerable<WorkflowStepProgress> ResumeAsync(
        Guid runId,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var state = await GetStateAsync(runId, ct)
                    ?? throw new InvalidOperationException($"Unknown run {runId}.");

        if (state.Status is WorkflowRunStatus.Completed or WorkflowRunStatus.Failed or WorkflowRunStatus.Cancelled)
        {
            yield return Progress(runId, state.CurrentStepIndex, state.Status, "terminal", true);
            yield break;
        }

        if (state.Status == WorkflowRunStatus.SuspendedRequiresReconciliation)
        {
            yield return Progress(runId, state.CurrentStepIndex, state.Status,
                state.SuspensionReason ?? "Requires reconciliation", true);
            yield break;
        }

        if (!_catalog.TryGet(state.DefinitionId, out var def) || def is null)
            throw new InvalidOperationException($"Definition '{state.DefinitionId}' no longer registered.");

        var corr = CorrelationId.New();
        var stepIndex = state.CurrentStepIndex;

        async Task<WorkflowStepProgress> AdvanceAsync(WorkflowRunStatus status, int index, string? reason,
            string? description, WorkflowRunStatus? previous = null, DateTimeOffset? completedAt = null)
        {
            if (!await PersistAsync(runId, def.DefinitionId, status, index, reason, null, completedAt, ct))
            {
                // CancelAsync may have durably stopped a run while its handler was in flight.
                var terminal = await GetStateAsync(runId, ct);
                return Progress(runId, terminal?.CurrentStepIndex ?? index,
                    terminal?.Status ?? WorkflowRunStatus.Failed, terminal?.SuspensionReason, true);
            }

            if (previous is { } prior) Publish(runId, def.DefinitionId, prior.ToString(), status.ToString(), corr);
            return Progress(runId, index, status, description, previous.HasValue);
        }

        for (; stepIndex < def.Steps.Count; stepIndex++)
        {
            ct.ThrowIfCancellationRequested();

            var step = def.Steps[stepIndex];
            var executing = await AdvanceAsync(WorkflowRunStatus.StepExecuting, stepIndex, null, step.Description);
            yield return executing;
            if (executing.IsTerminal) yield break;

            var auth = _policy.Authorize(new AuthorizationRequest
            {
                CapabilityId = step.CapabilityId,
                Arguments = step.Arguments,
                RequestingModuleIdentity = ModuleIdentity.WorkflowRuntime,
                CorrelationId = corr,
                IsAttendedSession = false
            });

            if (auth.Outcome == AuthorizationOutcome.RequiresConfirmation)
            {
                yield return await AdvanceAsync(WorkflowRunStatus.Suspended, stepIndex,
                    "step requires user confirmation", "requires confirmation", WorkflowRunStatus.StepExecuting);
                yield break;
            }

            if (auth.Outcome != AuthorizationOutcome.Authorized || auth.Token is null)
            {
                yield return await AdvanceAsync(WorkflowRunStatus.Failed, stepIndex,
                    auth.DenialReason ?? "authorization denied", auth.DenialReason,
                    WorkflowRunStatus.StepExecuting, DateTimeOffset.UtcNow);
                yield break;
            }

            CapabilityResult? result = null;
            WorkflowStepProgress? exceptionProgress = null;
            try
            {
                result = await _invoke.InvokeAsync(step.CapabilityId, step.Arguments, auth.Token, corr, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                // Unknown mid-flight exception on a step → Indeterminate, never coerced.
                exceptionProgress = await AdvanceAsync(WorkflowRunStatus.SuspendedRequiresReconciliation, stepIndex,
                    $"step threw: {ex.GetType().Name}", ex.Message, WorkflowRunStatus.StepExecuting);
            }

            if (exceptionProgress is not null)
            {
                yield return exceptionProgress;
                yield break;
            }

            if (result is null)
                throw new InvalidOperationException("unreachable: step exception handled above");

            if (result.Outcome == CapabilityResultOutcome.Indeterminate)
            {
                yield return await AdvanceAsync(WorkflowRunStatus.SuspendedRequiresReconciliation, stepIndex,
                    result.ReconciliationGuidance ?? "indeterminate step", result.ReconciliationGuidance,
                    WorkflowRunStatus.StepExecuting);
                yield break;
            }

            if (result.Outcome == CapabilityResultOutcome.Failure)
            {
                yield return await AdvanceAsync(WorkflowRunStatus.Failed, stepIndex,
                    result.FailureMessage, result.FailureMessage, WorkflowRunStatus.StepExecuting, DateTimeOffset.UtcNow);
                yield break;
            }

            // Checkpoint AFTER a committed success so a crash will not re-run this step.
            var checkpoint = await AdvanceAsync(WorkflowRunStatus.Checkpointed, stepIndex + 1, null, step.Description);
            yield return checkpoint.IsTerminal ? checkpoint : checkpoint with { StepIndex = stepIndex };
            if (checkpoint.IsTerminal) yield break;
        }

        yield return await AdvanceAsync(WorkflowRunStatus.Completed, def.Steps.Count, null, "done",
            WorkflowRunStatus.Checkpointed, DateTimeOffset.UtcNow);
    }

    public async Task CancelAsync(Guid runId, CancellationToken ct = default)
    {
        var state = await GetStateAsync(runId, ct);
        if (state is null) return;
        if (state.Status is WorkflowRunStatus.Completed or WorkflowRunStatus.Failed or WorkflowRunStatus.Cancelled)
            return;
        if (await PersistAsync(runId, state.DefinitionId, WorkflowRunStatus.Cancelled, state.CurrentStepIndex,
                "cancelled", null, DateTimeOffset.UtcNow, ct))
            Publish(runId, state.DefinitionId, state.Status.ToString(), nameof(WorkflowRunStatus.Cancelled),
                CorrelationId.New());
    }

    public async Task<WorkflowRunState?> GetStateAsync(Guid runId, CancellationToken ct = default)
    {
        WorkflowRunState? result = null;
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT definition_id, status, current_step_index, suspension_reason, completed_at
                FROM workflow_runs WHERE id=@id
                """;
            cmd.Parameters.AddWithValue("@id", runId.ToString());
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                result = new WorkflowRunState
                {
                    RunId = runId,
                    DefinitionId = reader.GetString(0),
                    Status = Enum.Parse<WorkflowRunStatus>(reader.GetString(1)),
                    CurrentStepIndex = reader.GetInt32(2),
                    SuspensionReason = reader.IsDBNull(3) ? null : reader.GetString(3),
                    CompletedAt = reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4))
                };
            }
        }, ct);
        return result;
    }

    private async Task<bool> PersistAsync(
        Guid runId, string definitionId, WorkflowRunStatus status, int step,
        string? reason, DateTimeOffset? startedAt, DateTimeOffset? completedAt, CancellationToken ct)
    {
        var checkpoint = JsonSerializer.Serialize(new { step, status = status.ToString() });
        return await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO workflow_runs
                    (id, definition_id, status, current_step_index, suspension_reason, started_at, completed_at, checkpoint_json)
                VALUES
                    (@id, @def, @status, @step, @reason, @started, @completed, @ckpt)
                ON CONFLICT(id) DO UPDATE SET
                    status=@status, current_step_index=CASE WHEN @status='Cancelled' THEN current_step_index ELSE @step END,
                    suspension_reason=@reason,
                    completed_at=CASE WHEN @status='SuspendedRequiresReconciliation' THEN NULL
                                      ELSE COALESCE(@completed, completed_at) END,
                    checkpoint_json=CASE WHEN @status='Cancelled'
                                         THEN json_object('step', current_step_index, 'status', @status)
                                         ELSE @ckpt END
                WHERE workflow_runs.status NOT IN ('Completed', 'Failed', 'Cancelled')
                    OR (workflow_runs.status='Cancelled' AND @status='SuspendedRequiresReconciliation')
                """;
            cmd.Parameters.AddWithValue("@id", runId.ToString());
            cmd.Parameters.AddWithValue("@def", definitionId);
            cmd.Parameters.AddWithValue("@status", status.ToString());
            cmd.Parameters.AddWithValue("@step", step);
            cmd.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@started", (startedAt ?? DateTimeOffset.UtcNow).ToString("O"));
            cmd.Parameters.AddWithValue("@completed", completedAt is null ? DBNull.Value : completedAt.Value.ToString("O"));
            cmd.Parameters.AddWithValue("@ckpt", checkpoint);
            return await cmd.ExecuteNonQueryAsync(ct) != 0;
        }, ct);
    }

    private void Publish(Guid runId, string defId, string prior, string next, CorrelationId corr) =>
        _bus.Publish(new WorkflowRunStateChanged
        {
            CorrelationId = corr,
            RunId = runId,
            WorkflowDefinitionId = defId,
            PriorStatus = prior,
            NewStatus = next
        });

    private static WorkflowStepProgress Progress(
        Guid runId, int step, WorkflowRunStatus status, string? desc, bool terminal) => new()
    {
        RunId = runId,
        StepIndex = step,
        Status = status,
        StepDescription = desc,
        IsTerminal = terminal
    };
}
