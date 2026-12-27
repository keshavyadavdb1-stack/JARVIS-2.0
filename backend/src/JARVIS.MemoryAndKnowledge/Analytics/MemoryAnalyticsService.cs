using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Analytics;

/// <summary>
/// Phase 11: Interface for memory analytics operations.
/// </summary>
public interface IMemoryAnalytics
{
    /// <summary>
    /// Get comprehensive memory statistics.
    /// </summary>
    Task<MemoryStatistics> GetStatisticsAsync(CancellationToken ct = default);

    /// <summary>
    /// Get memory growth data over time periods.
    /// </summary>
    Task<MemoryGrowthData> GetGrowthDataAsync(
        int daysBack = 30,
        CancellationToken ct = default);
}

/// <summary>
/// Phase 11: Memory analytics service for insights and visualization.
/// Provides statistics and metrics about stored memories.
/// </summary>
public sealed class MemoryAnalyticsService : IMemoryAnalytics
{
    private readonly MemoryRepository _repository;
    private readonly ILogger<MemoryAnalyticsService> _logger;

    public MemoryAnalyticsService(
        MemoryRepository repository,
        ILogger<MemoryAnalyticsService> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    /// <summary>
    /// Get comprehensive memory statistics.
    /// </summary>
    public async Task<MemoryStatistics> GetStatisticsAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("Calculating memory statistics");

        // Query all non-deleted memories (use empty query with high sensitivity ceiling)
        var query = new MemoryRetrievalQuery
        {
            Query = string.Empty,
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            SourceFilter = Array.Empty<MemoryRecordType>(),
            MaxResults = 100000,
            Deadline = TimeSpan.FromMinutes(2),
            CorrelationId = CorrelationId.New()
        };

        var memories = await _repository.SearchAsync(query, ct);

        if (memories.Count == 0)
        {
            return CreateEmptyStatistics();
        }

        // Calculate statistics
        var byType = memories
            .GroupBy(m => m.RecordType.ToString())
            .ToDictionary(g => g.Key, g => g.Count());

        var bySensitivity = memories
            .GroupBy(m => m.SensitivityClassification.ToString())
            .ToDictionary(g => g.Key, g => g.Count());

        var avgConfidence = memories.Average(m => m.Confidence);

        // Count confirmed memories (where LastConfirmedAt is recent)
        var now = DateTimeOffset.UtcNow;
        var confirmedCount = memories.Count(m => 
            (now - m.LastConfirmedAt).TotalDays < 30); // Confirmed in last 30 days

        // Detect potential duplicates (exact content match, case-insensitive)
        var potentialDuplicates = 0;
        var seen = new HashSet<string>();
        foreach (var memory in memories)
        {
            var normalized = memory.Content.Trim().ToLowerInvariant();
            if (!seen.Add(normalized))
            {
                potentialDuplicates++;
            }
        }

        var avgAgeInDays = memories.Average(m => (now - m.CreatedAt).TotalDays);
        var oldestMemory = memories.MinBy(m => m.CreatedAt)?.CreatedAt;
        var newestMemory = memories.MaxBy(m => m.CreatedAt)?.CreatedAt;

        // Calculate growth rate (memories per day)
        var memoriesPerDay = 0.0;
        if (oldestMemory.HasValue && newestMemory.HasValue)
        {
            var daySpan = (newestMemory.Value - oldestMemory.Value).TotalDays;
            if (daySpan > 0)
            {
                memoriesPerDay = memories.Count / daySpan;
            }
        }

        return new MemoryStatistics
        {
            TotalCount = memories.Count,
            ByType = byType,
            BySensitivity = bySensitivity,
            AverageConfidence = avgConfidence,
            ConfirmedCount = confirmedCount,
            ConfirmedPercentage = (double)confirmedCount / memories.Count * 100,
            PotentialDuplicates = potentialDuplicates,
            AverageAgeInDays = avgAgeInDays,
            OldestMemory = oldestMemory,
            NewestMemory = newestMemory,
            MemoriesPerDay = memoriesPerDay
        };
    }

    /// <summary>
    /// Get time-series data showing memory growth over time.
    /// </summary>
    public async Task<MemoryGrowthData> GetGrowthDataAsync(
        int daysBack = 30,
        CancellationToken ct = default)
    {
        var query = new MemoryRetrievalQuery
        {
            Query = string.Empty,
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            SourceFilter = Array.Empty<MemoryRecordType>(),
            MaxResults = 100000,
            Deadline = TimeSpan.FromMinutes(2),
            CorrelationId = CorrelationId.New(),
            NotOlderThan = DateTimeOffset.UtcNow.AddDays(-daysBack)
        };

        var memories = await _repository.SearchAsync(query, ct);

        // Group by date
        var byDate = memories
            .GroupBy(m => m.CreatedAt.Date)
            .OrderBy(g => g.Key)
            .Select(g => new DateCount
            {
                Date = g.Key,
                Count = g.Count()
            })
            .ToList();

        // Calculate cumulative counts
        var cumulative = new List<DateCount>();
        var runningTotal = 0;
        foreach (var item in byDate)
        {
            runningTotal += item.Count;
            cumulative.Add(new DateCount
            {
                Date = item.Date,
                Count = runningTotal
            });
        }

        return new MemoryGrowthData
        {
            DailyCounts = byDate,
            CumulativeCounts = cumulative,
            TotalInPeriod = memories.Count,
            StartDate = DateTimeOffset.UtcNow.AddDays(-daysBack),
            EndDate = DateTimeOffset.UtcNow
        };
    }

    private static MemoryStatistics CreateEmptyStatistics()
    {
        return new MemoryStatistics
        {
            TotalCount = 0,
            ByType = new Dictionary<string, int>(),
            BySensitivity = new Dictionary<string, int>(),
            AverageConfidence = 0,
            ConfirmedCount = 0,
            ConfirmedPercentage = 0,
            PotentialDuplicates = 0,
            AverageAgeInDays = 0,
            OldestMemory = null,
            NewestMemory = null,
            MemoriesPerDay = 0
        };
    }
}

/// <summary>
/// Memory statistics summary.
/// </summary>
public sealed record MemoryStatistics
{
    public required int TotalCount { get; init; }
    public required IReadOnlyDictionary<string, int> ByType { get; init; }
    public required IReadOnlyDictionary<string, int> BySensitivity { get; init; }
    public required double AverageConfidence { get; init; }
    public required int ConfirmedCount { get; init; }
    public required double ConfirmedPercentage { get; init; }
    public required int PotentialDuplicates { get; init; }
    public required double AverageAgeInDays { get; init; }
    public DateTimeOffset? OldestMemory { get; init; }
    public DateTimeOffset? NewestMemory { get; init; }
    public required double MemoriesPerDay { get; init; }
}

/// <summary>
/// Memory growth data over time.
/// </summary>
public sealed record MemoryGrowthData
{
    public required IReadOnlyList<DateCount> DailyCounts { get; init; }
    public required IReadOnlyList<DateCount> CumulativeCounts { get; init; }
    public required int TotalInPeriod { get; init; }
    public required DateTimeOffset StartDate { get; init; }
    public required DateTimeOffset EndDate { get; init; }
}

/// <summary>
/// Date and count pair for time-series data.
/// </summary>
public sealed record DateCount
{
    public required DateTime Date { get; init; }
    public required int Count { get; init; }
}
