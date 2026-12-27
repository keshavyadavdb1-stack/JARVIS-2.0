using JARVIS.MemoryAndKnowledge.Consolidation;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Background hosted service that runs memory consolidation on a schedule.
/// Default: Runs nightly at 2:00 AM local time.
/// 
/// Scheduled review counts exact duplicate candidates without changing stored memories.
/// </summary>
public sealed class MemoryConsolidationHostedService : BackgroundService
{
    private readonly ConsolidationOrchestrator _orchestrator;
    private readonly ILogger<MemoryConsolidationHostedService> _logger;

    // Configuration
    private readonly TimeSpan _checkInterval = TimeSpan.FromHours(1);  // Check every hour if it's time to run
    private readonly TimeOnly _scheduledTime = new(2, 0);  // 2:00 AM local time
    private readonly int _consolidationAgeDays = 7;  // Consolidate memories older than 7 days

    private DateOnly _lastRunDate = DateOnly.MinValue;

    public MemoryConsolidationHostedService(
        ConsolidationOrchestrator orchestrator,
        ILogger<MemoryConsolidationHostedService> logger)
    {
        _orchestrator = orchestrator;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "[ConsolidationService] Started. Scheduled for {Time} daily, processing memories older than {Days} days",
            _scheduledTime, _consolidationAgeDays);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.Now;
                var today = DateOnly.FromDateTime(now.DateTime);
                var currentTime = TimeOnly.FromDateTime(now.DateTime);

                // Check if we should run consolidation
                if (ShouldRunConsolidation(today, currentTime))
                {
                    _logger.LogInformation("[ConsolidationService] Starting scheduled consolidation run");

                    var options = new ScheduledConsolidationOptions
                    {
                        AgeThresholdDays = _consolidationAgeDays
                    };

                    var result = await _orchestrator.RunScheduledConsolidationAsync(
                        options,
                        stoppingToken);

                    if (result.Success) _lastRunDate = today;

                    _logger.LogInformation(
                        "[ConsolidationService] Reviewed {Count} memories: {Candidates} exact duplicate candidates, {Skipped} unreadable",
                        result.OriginalCount, result.DuplicateCandidates, result.RecordsSkipped);

                    if (!result.Success)
                    {
                        _logger.LogWarning(
                            "[ConsolidationService] Consolidation failed: {Error}",
                            result.ErrorMessage);
                    }
                }

                // Wait before checking again
                await Task.Delay(_checkInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
                _logger.LogInformation("[ConsolidationService] Shutting down");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[ConsolidationService] Consolidation failed — will retry on next schedule");
                
                // Wait a bit before retrying on error
                await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
            }
        }

        _logger.LogInformation("[ConsolidationService] Stopped");
    }

    private bool ShouldRunConsolidation(DateOnly today, TimeOnly currentTime)
    {
        // Don't run if we already ran today
        if (_lastRunDate == today)
            return false;

        // Check if current time is past the scheduled time
        // Catch up at startup if JARVIS was unavailable at the scheduled time.
        return currentTime >= _scheduledTime;
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[ConsolidationService] Stop requested");
        return base.StopAsync(cancellationToken);
    }
}

/// <summary>
/// Configuration for memory consolidation scheduling.
/// Can be loaded from appsettings.json for runtime configuration.
/// </summary>
public sealed class ConsolidationScheduleConfig
{
    /// <summary>
    /// Time of day to run consolidation (24-hour format, e.g., "02:00" for 2 AM).
    /// </summary>
    public string ScheduledTime { get; set; } = "02:00";

    /// <summary>
    /// Only consolidate memories older than this many days.
    /// </summary>
    public int ConsolidationAgeDays { get; set; } = 7;

    /// <summary>
    /// Maximum number of memories to process per consolidation run.
    /// </summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// How often to check if consolidation should run (in hours).
    /// </summary>
    public int CheckIntervalHours { get; set; } = 1;

    /// <summary>
    /// Enable or disable automatic consolidation.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
