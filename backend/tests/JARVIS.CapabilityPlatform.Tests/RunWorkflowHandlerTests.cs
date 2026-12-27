using System.Runtime.CompilerServices;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class RunWorkflowHandlerTests
{
    [Fact]
    public async Task AcceptedRunDrivesExistingExecutorPastTheFirstProgressUpdate()
    {
        var workflows = new WorkflowExecution();
        var handler = new RunWorkflowHandler(workflows, NullLogger<RunWorkflowHandler>.Instance);
        using var turn = new CancellationTokenSource();

        var result = await handler.ExecuteAsync(new RunWorkflowArgs { DefinitionId = "qa-workflow" }, turn.Token);
        turn.Cancel();

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(workflows.RunId, await workflows.Driven.Task.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private sealed class WorkflowExecution : IWorkflowExecution
    {
        public Guid RunId { get; } = Guid.NewGuid();
        public TaskCompletionSource<Guid> Driven { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkflowRunHandle> StartAsync(string workflowDefinitionId, object initialArguments,
            CorrelationId correlationId, CancellationToken ct = default) =>
            Task.FromResult(new WorkflowRunHandle(RunId, workflowDefinitionId, DateTimeOffset.UtcNow));

        public async IAsyncEnumerable<WorkflowStepProgress> ResumeAsync(Guid runId,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new WorkflowStepProgress { RunId = runId, StepIndex = 0, Status = WorkflowRunStatus.StepExecuting };
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            Driven.SetResult(runId);
            yield return new WorkflowStepProgress
            {
                RunId = runId, StepIndex = 1, Status = WorkflowRunStatus.Completed, IsTerminal = true
            };
        }

        public Task CancelAsync(Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WorkflowRunState?> GetStateAsync(Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
