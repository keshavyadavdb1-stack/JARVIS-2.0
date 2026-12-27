using System.Runtime.CompilerServices;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class WorkflowHandlerHonestyTests
{
    private static readonly WorkflowRecipe Morning = new()
    {
        Id = "builtin-morning-routine", Name = "Morning Routine", TriggerPhrase = "morning routine",
        Steps = [new WorkflowStep { Order = 1, CapabilityId = "SetSystemVolume", Parameters = new Dictionary<string, object>() }]
    };

    [Fact]
    public async Task NamedRecipe_Runs_WhenNoDurableDefinitionHasThatName()
    {
        var executor = new Executor(new WorkflowExecutionResult
            { Succeeded = true, CompletedSteps = 1, TotalSteps = 1, Duration = TimeSpan.Zero });
        var handler = new RunWorkflowHandler(new Runs(), NullLogger<RunWorkflowHandler>.Instance,
            new Recognizer(Morning), executor);

        var result = await handler.ExecuteAsync(new RunWorkflowArgs { DefinitionId = "morning routine" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Same(Morning, executor.Ran);
    }

    [Fact]
    public async Task RecipeThatStopsPartWay_IsNotReportedAsDone()
    {
        var executor = new Executor(new WorkflowExecutionResult
            { Succeeded = false, CompletedSteps = 1, TotalSteps = 2, FailedStep = 2, ErrorMessage = "denied", Duration = TimeSpan.Zero });
        var handler = new RunWorkflowHandler(new Runs(), NullLogger<RunWorkflowHandler>.Instance,
            new Recognizer(Morning), executor);

        var result = await handler.ExecuteAsync(new RunWorkflowArgs { DefinitionId = "morning routine" }, default);

        Assert.Equal(CapabilityResultOutcome.PartialSuccess, result.Outcome);
    }

    [Fact]
    public async Task UnknownWorkflow_IsNotFound()
    {
        var handler = new RunWorkflowHandler(new Runs(), NullLogger<RunWorkflowHandler>.Instance,
            new Recognizer(null), new Executor(null!));

        var result = await handler.ExecuteAsync(new RunWorkflowArgs { DefinitionId = "launch rockets" }, default);

        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(WorkflowRunStatus.Completed)]
    public async Task CancellingARunThatIsMissingOrFinished_IsNotReportedAsCancelled(WorkflowRunStatus? status)
    {
        var runs = new Runs { Status = status };
        var handler = new CancelWorkflowRunHandler(runs, NullLogger<CancelWorkflowRunHandler>.Instance);

        var result = await handler.ExecuteAsync(new CancelWorkflowRunArgs { RunId = Guid.NewGuid().ToString() }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    [Fact]
    public async Task CancellingARunningRun_IsReportedAsCancelled()
    {
        var runs = new Runs { Status = WorkflowRunStatus.StepExecuting };
        var handler = new CancelWorkflowRunHandler(runs, NullLogger<CancelWorkflowRunHandler>.Instance);

        var result = await handler.ExecuteAsync(new CancelWorkflowRunArgs { RunId = Guid.NewGuid().ToString() }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    private sealed class Recognizer(WorkflowRecipe? recipe) : IWorkflowTriggerRecognizer
    {
        public Task<WorkflowRecipe?> TryMatchAsync(string userInput) => Task.FromResult(recipe);
    }

    private sealed class Executor(WorkflowExecutionResult result) : IWorkflowExecutor
    {
        public WorkflowRecipe? Ran { get; private set; }
        public Task<WorkflowExecutionResult> ExecuteAsync(WorkflowRecipe recipe, CancellationToken ct = default)
        {
            Ran = recipe;
            return Task.FromResult(result);
        }
    }

    /// <summary>No durable definitions; one stored run whose status cancel changes.</summary>
    private sealed class Runs : IWorkflowExecution
    {
        public WorkflowRunStatus? Status { get; set; }

        public Task<WorkflowRunHandle> StartAsync(string workflowDefinitionId, object initialArguments,
            CorrelationId correlationId, CancellationToken ct = default) =>
            throw new InvalidOperationException($"Workflow definition '{workflowDefinitionId}' is not registered.");

        public async IAsyncEnumerable<WorkflowStepProgress> ResumeAsync(Guid runId,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task CancelAsync(Guid runId, CancellationToken ct = default)
        {
            if (Status is not (WorkflowRunStatus.Completed or WorkflowRunStatus.Failed or WorkflowRunStatus.Cancelled or null))
                Status = WorkflowRunStatus.Cancelled;
            return Task.CompletedTask;
        }

        public Task<WorkflowRunState?> GetStateAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(Status is { } s
                ? new WorkflowRunState { RunId = runId, DefinitionId = "d", Status = s, CurrentStepIndex = 0 }
                : null);
    }
}
