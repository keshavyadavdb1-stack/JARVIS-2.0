using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Workflows;
using Microsoft.Extensions.Logging;
using System.Timers;

namespace JARVIS.WorkflowRuntime;

/// <summary>
/// Phase 2: Executes workflows on schedule (daily, weekly, intervals).
/// 
/// Manages timers for scheduled workflows and triggers execution at the right time.
/// Timers recalculate on each trigger to account for drift and schedule changes.
/// </summary>
public sealed class WorkflowScheduler : IDisposable
{
    private readonly IWorkflowExecution _executor;
    private readonly IWorkflowDefinitionCatalog _catalog;
    private readonly ILogger<WorkflowScheduler> _logger;
    private readonly Dictionary<string, System.Timers.Timer> _timers = new();
    private readonly Dictionary<string, JARVIS.Contracts.Workflows.ScheduleInfo> _schedules = new();
    private bool _disposed;

    public WorkflowScheduler(
        IWorkflowExecution executor,
        IWorkflowDefinitionCatalog catalog,
        ILogger<WorkflowScheduler> logger)
    {
        _executor = executor;
        _catalog = catalog;
        _logger = logger;
    }

    /// <summary>
    /// Registers a workflow with its schedule and starts the timer.
    /// </summary>
    public void RegisterWorkflow(string definitionId, JARVIS.Contracts.Workflows.ScheduleInfo schedule)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WorkflowScheduler));

        if (schedule is null)
        {
            _logger.LogWarning("Cannot register workflow {DefId} with null schedule", definitionId);
            return;
        }

        if (schedule.Type == ScheduleType.None)
        {
            _logger.LogInformation("Workflow {DefId} has no schedule, skipping registration", definitionId);
            return;
        }

        _logger.LogInformation(
            "Registering scheduled workflow {DefId}: {Type}",
            definitionId, schedule.Type);

        // Store schedule for recalculation
        _schedules[definitionId] = schedule;

        // Create and start timer
        var interval = CalculateNextInterval(schedule);
        var timer = new System.Timers.Timer(interval.TotalMilliseconds)
        {
            AutoReset = false // Manual reset after each trigger to recalculate
        };

        timer.Elapsed += async (sender, e) => await OnTimerElapsedAsync(definitionId);

        _timers[definitionId] = timer;
        timer.Start();

        _logger.LogInformation(
            "Workflow {DefId} scheduled to run in {Interval}",
            definitionId, interval);
    }

    /// <summary>
    /// Unregisters a workflow and stops its timer.
    /// </summary>
    public void UnregisterWorkflow(string definitionId)
    {
        if (_timers.Remove(definitionId, out var timer))
        {
            timer.Stop();
            timer.Dispose();
            _schedules.Remove(definitionId);

            _logger.LogInformation("Unregistered workflow {DefId}", definitionId);
        }
    }

    /// <summary>
    /// Gets the next scheduled run time for a workflow.
    /// </summary>
    public DateTimeOffset? GetNextRunTime(string definitionId)
    {
        if (!_schedules.TryGetValue(definitionId, out var schedule))
            return null;

        var interval = CalculateNextInterval(schedule);
        return DateTimeOffset.Now.Add(interval);
    }

    private async Task OnTimerElapsedAsync(string definitionId)
    {
        if (_disposed)
            return;

        _logger.LogInformation("Triggering scheduled workflow: {DefId}", definitionId);

        try
        {
            // Verify workflow still exists
            if (!_catalog.TryGet(definitionId, out var definition) || definition is null)
            {
                _logger.LogWarning("Workflow {DefId} no longer exists, unregistering", definitionId);
                UnregisterWorkflow(definitionId);
                return;
            }

            // Start workflow execution
            var handle = await _executor.StartAsync(
                definitionId,
                new { },
                CorrelationId.New(),
                CancellationToken.None);

            _logger.LogInformation(
                "Started scheduled workflow {DefId}, run {RunId}",
                definitionId, handle.RunId);

            // Execute workflow (fire-and-forget for scheduled runs)
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var progress in _executor.ResumeAsync(handle.RunId, CancellationToken.None))
                    {
                        _logger.LogDebug(
                            "Scheduled workflow {DefId} progress: {Status}",
                            definitionId, progress.Status);

                        if (progress.IsTerminal)
                        {
                            _logger.LogInformation(
                                "Scheduled workflow {DefId} completed with status: {Status}",
                                definitionId, progress.Status);
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error executing scheduled workflow {DefId}", definitionId);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to trigger scheduled workflow: {DefId}", definitionId);
        }
        finally
        {
            // Reschedule for next run (if schedule still exists)
            if (_schedules.ContainsKey(definitionId))
            {
                RescheduleWorkflow(definitionId);
            }
        }
    }

    private void RescheduleWorkflow(string definitionId)
    {
        if (!_schedules.TryGetValue(definitionId, out var schedule))
            return;

        if (!_timers.TryGetValue(definitionId, out var timer))
            return;

        var interval = CalculateNextInterval(schedule);
        timer.Interval = interval.TotalMilliseconds;
        timer.Start();

        _logger.LogDebug(
            "Rescheduled workflow {DefId} to run in {Interval}",
            definitionId, interval);
    }

    private TimeSpan CalculateNextInterval(JARVIS.Contracts.Workflows.ScheduleInfo schedule)
    {
        var now = DateTime.Now;

        return schedule.Type switch
        {
            ScheduleType.Interval => CalculateIntervalSchedule(schedule),
            ScheduleType.Hourly => CalculateHourlySchedule(now),
            ScheduleType.Daily => CalculateDailySchedule(now, schedule.TimeOfDay),
            ScheduleType.Weekly => CalculateWeeklySchedule(now, schedule.DayOfWeek, schedule.TimeOfDay),
            _ => throw new NotSupportedException($"Schedule type {schedule.Type} not supported")
        };
    }

    private TimeSpan CalculateIntervalSchedule(JARVIS.Contracts.Workflows.ScheduleInfo schedule)
    {
        var minutes = schedule.IntervalMinutes ?? 60;
        return TimeSpan.FromMinutes(minutes);
    }

    private TimeSpan CalculateHourlySchedule(DateTime now)
    {
        // Next hour on the hour
        var nextRun = now.Date.AddHours(now.Hour + 1);
        var interval = nextRun - now;

        // Ensure minimum 1 second to avoid immediate re-trigger
        return interval.TotalSeconds < 1 ? TimeSpan.FromSeconds(1) : interval;
    }

    private TimeSpan CalculateDailySchedule(DateTime now, TimeOnly? targetTime)
    {
        var target = targetTime ?? new TimeOnly(0, 0); // Default: midnight
        var nextRun = now.Date.Add(target.ToTimeSpan());

        // If target time already passed today, schedule for tomorrow
        if (nextRun <= now)
            nextRun = nextRun.AddDays(1);

        var interval = nextRun - now;
        return interval.TotalSeconds < 1 ? TimeSpan.FromSeconds(1) : interval;
    }

    private TimeSpan CalculateWeeklySchedule(DateTime now, DayOfWeek? targetDay, TimeOnly? targetTime)
    {
        var day = targetDay ?? DayOfWeek.Monday; // Default: Monday
        var time = targetTime ?? new TimeOnly(0, 0); // Default: midnight

        // Calculate days until target day of week
        var daysUntilTarget = ((int)day - (int)now.DayOfWeek + 7) % 7;
        
        // If 0 days (today), check if time has passed
        if (daysUntilTarget == 0)
        {
            var todayTarget = now.Date.Add(time.ToTimeSpan());
            if (todayTarget > now)
            {
                // Target time today hasn't passed yet
                var interval = todayTarget - now;
                return interval.TotalSeconds < 1 ? TimeSpan.FromSeconds(1) : interval;
            }
            else
            {
                // Target time today already passed, schedule for next week
                daysUntilTarget = 7;
            }
        }

        var nextRun = now.Date.AddDays(daysUntilTarget).Add(time.ToTimeSpan());
        var finalInterval = nextRun - now;
        return finalInterval.TotalSeconds < 1 ? TimeSpan.FromSeconds(1) : finalInterval;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        foreach (var timer in _timers.Values)
        {
            timer.Stop();
            timer.Dispose();
        }

        _timers.Clear();
        _schedules.Clear();

        _logger.LogInformation("WorkflowScheduler disposed");
    }
}
