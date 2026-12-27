using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Workflows;
using WFScheduleInfo = JARVIS.Contracts.Workflows.ScheduleInfo;
using WFScheduleType = JARVIS.Contracts.Workflows.ScheduleType;
using Microsoft.Extensions.Logging;
using Xunit;

namespace JARVIS.WorkflowRuntime.Tests;

public sealed class WorkflowSchedulerTests
{
    [Fact]
    public void RegisterWorkflow_WithDailySchedule_CreatesTimer()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        catalog.Register(new WorkflowDefinition
        {
            DefinitionId = "daily-wf",
            DisplayName = "Daily Workflow",
            Steps = new List<WorkflowStepDefinition>
            {
                new() { CapabilityId = new CapabilityId("CAP-TEST-001"), Arguments = new { }, Description = "Test" }
            }
        });

        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        var schedule = new WFScheduleInfo
        {
            Type = WFScheduleType.Daily,
            TimeOfDay = new TimeOnly(9, 0) // 9 AM
        };

        // Act
        scheduler.RegisterWorkflow("daily-wf", schedule);
        var nextRun = scheduler.GetNextRunTime("daily-wf");

        // Assert
        Assert.NotNull(nextRun);
        Assert.True(nextRun.Value > DateTimeOffset.Now);
    }

    [Fact]
    public void RegisterWorkflow_WithWeeklySchedule_CalculatesNextRun()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        catalog.Register(new WorkflowDefinition
        {
            DefinitionId = "weekly-wf",
            DisplayName = "Weekly Workflow",
            Steps = new List<WorkflowStepDefinition>
            {
                new() { CapabilityId = new CapabilityId("CAP-TEST-001"), Arguments = new { }, Description = "Test" }
            }
        });

        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        var schedule = new WFScheduleInfo
        {
            Type = WFScheduleType.Weekly,
            DayOfWeek = DayOfWeek.Monday,
            TimeOfDay = new TimeOnly(10, 30) // Monday 10:30 AM
        };

        // Act
        scheduler.RegisterWorkflow("weekly-wf", schedule);
        var nextRun = scheduler.GetNextRunTime("weekly-wf");

        // Assert
        Assert.NotNull(nextRun);
        Assert.True(nextRun.Value > DateTimeOffset.Now);
    }

    [Fact]
    public void RegisterWorkflow_WithIntervalSchedule_UsesIntervalMinutes()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        catalog.Register(new WorkflowDefinition
        {
            DefinitionId = "interval-wf",
            DisplayName = "Interval Workflow",
            Steps = new List<WorkflowStepDefinition>
            {
                new() { CapabilityId = new CapabilityId("CAP-TEST-001"), Arguments = new { }, Description = "Test" }
            }
        });

        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        var schedule = new WFScheduleInfo
        {
            Type = WFScheduleType.Interval,
            IntervalMinutes = 30
        };

        // Act
        scheduler.RegisterWorkflow("interval-wf", schedule);
        var nextRun = scheduler.GetNextRunTime("interval-wf");

        // Assert
        Assert.NotNull(nextRun);
        // Should be approximately 30 minutes from now (allow 1 second variance)
        var expectedTime = DateTimeOffset.Now.AddMinutes(30);
        Assert.True(Math.Abs((nextRun.Value - expectedTime).TotalSeconds) < 1);
    }

    [Fact]
    public void RegisterWorkflow_WithHourlySchedule_SchedulesNextHour()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        catalog.Register(new WorkflowDefinition
        {
            DefinitionId = "hourly-wf",
            DisplayName = "Hourly Workflow",
            Steps = new List<WorkflowStepDefinition>
            {
                new() { CapabilityId = new CapabilityId("CAP-TEST-001"), Arguments = new { }, Description = "Test" }
            }
        });

        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        var schedule = new WFScheduleInfo
        {
            Type = WFScheduleType.Hourly
        };

        // Act
        scheduler.RegisterWorkflow("hourly-wf", schedule);
        var nextRun = scheduler.GetNextRunTime("hourly-wf");

        // Assert
        Assert.NotNull(nextRun);
        Assert.True(nextRun.Value > DateTimeOffset.Now);
        Assert.True(nextRun.Value < DateTimeOffset.Now.AddHours(1).AddMinutes(1));
    }

    [Fact]
    public void UnregisterWorkflow_RemovesTimer()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        catalog.Register(new WorkflowDefinition
        {
            DefinitionId = "temp-wf",
            DisplayName = "Temp Workflow",
            Steps = new List<WorkflowStepDefinition>
            {
                new() { CapabilityId = new CapabilityId("CAP-TEST-001"), Arguments = new { }, Description = "Test" }
            }
        });

        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        var schedule = new WFScheduleInfo
        {
            Type = WFScheduleType.Daily,
            TimeOfDay = new TimeOnly(9, 0)
        };

        scheduler.RegisterWorkflow("temp-wf", schedule);

        // Act
        scheduler.UnregisterWorkflow("temp-wf");
        var nextRun = scheduler.GetNextRunTime("temp-wf");

        // Assert
        Assert.Null(nextRun);
    }

    [Fact]
    public void RegisterWorkflow_WithNullSchedule_DoesNotCreateTimer()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        // Act
        scheduler.RegisterWorkflow("no-schedule-wf", null!);
        var nextRun = scheduler.GetNextRunTime("no-schedule-wf");

        // Assert
        Assert.Null(nextRun);
    }

    [Fact]
    public void RegisterWorkflow_WithNoneScheduleType_DoesNotCreateTimer()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        var schedule = new WFScheduleInfo
        {
            Type = WFScheduleType.None
        };

        // Act
        scheduler.RegisterWorkflow("none-schedule-wf", schedule);
        var nextRun = scheduler.GetNextRunTime("none-schedule-wf");

        // Assert
        Assert.Null(nextRun);
    }

    [Fact]
    public void Dispose_StopsAllTimers()
    {
        // Arrange
        var catalog = new InMemoryWorkflowDefinitionCatalog();
        catalog.Register(new WorkflowDefinition
        {
            DefinitionId = "wf-1",
            DisplayName = "Workflow 1",
            Steps = new List<WorkflowStepDefinition>
            {
                new() { CapabilityId = new CapabilityId("CAP-TEST-001"), Arguments = new { }, Description = "Test" }
            }
        });

        var executor = new FakeWorkflowExecutor();
        var scheduler = new WorkflowScheduler(executor, catalog, new FakeLogger<WorkflowScheduler>());

        scheduler.RegisterWorkflow("wf-1", new WFScheduleInfo
        {
            Type = WFScheduleType.Daily,
            TimeOfDay = new TimeOnly(9, 0)
        });

        // Act
        scheduler.Dispose();

        // Assert - Should not throw after dispose
        var nextRun = scheduler.GetNextRunTime("wf-1");
        Assert.Null(nextRun);
    }

    // Fake implementations
    private sealed class FakeWorkflowExecutor : IWorkflowExecution
    {
        public Task<WorkflowRunHandle> StartAsync(
            string workflowDefinitionId,
            object initialArguments,
            CorrelationId correlationId,
            CancellationToken ct = default)
        {
            return Task.FromResult(new WorkflowRunHandle(
                Guid.NewGuid(),
                workflowDefinitionId,
                DateTimeOffset.UtcNow));
        }

        public async IAsyncEnumerable<WorkflowStepProgress> ResumeAsync(
            Guid runId,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new WorkflowStepProgress
            {
                RunId = runId,
                StepIndex = 0,
                Status = WorkflowRunStatus.Completed,
                StepDescription = "Completed",
                IsTerminal = true
            };
            await Task.CompletedTask;
        }

        public Task CancelAsync(Guid runId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<WorkflowRunState?> GetStateAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult<WorkflowRunState?>(null);
    }

    private sealed class FakeLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}




