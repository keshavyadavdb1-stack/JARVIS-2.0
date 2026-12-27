namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-DASH-01 — Dashboard Analytics Service
/// Provides usage statistics, command history, and system health data for the dashboard.
/// </summary>
public interface IDashboardAnalytics
{
    /// <summary>
    /// Record a command execution for analytics.
    /// </summary>
    Task RecordCommandExecutionAsync(CommandExecutionRecord record, CancellationToken ct = default);

    /// <summary>
    /// Get command history for a time range.
    /// </summary>
    Task<IReadOnlyList<CommandHistoryEntry>> GetCommandHistoryAsync(
        DateTime fromDate,
        DateTime toDate,
        int limit = 100,
        CancellationToken ct = default);

    /// <summary>
    /// Get capability usage statistics.
    /// </summary>
    Task<IReadOnlyList<CapabilityUsageStats>> GetCapabilityUsageStatsAsync(
        int topN = 10,
        CancellationToken ct = default);

    /// <summary>
    /// Get daily activity summary for the last N days.
    /// </summary>
    Task<IReadOnlyList<DailySummary>> GetDailySummaryAsync(
        int days = 7,
        CancellationToken ct = default);

    /// <summary>
    /// Get command frequency heatmap data (hour of day x day of week).
    /// </summary>
    Task<CommandFrequencyHeatmap> GetCommandFrequencyHeatmapAsync(
        int days = 7,
        CancellationToken ct = default);

    /// <summary>
    /// Get system health timeline.
    /// </summary>
    Task<IReadOnlyList<SystemHealthSnapshot>> GetSystemHealthTimelineAsync(
        DateTime fromDate,
        DateTime toDate,
        CancellationToken ct = default);

    /// <summary>
    /// Record a system health snapshot.
    /// </summary>
    Task RecordSystemHealthSnapshotAsync(SystemHealthSnapshot snapshot, CancellationToken ct = default);

    /// <summary>
    /// Get plugin performance metrics.
    /// </summary>
    Task<IReadOnlyList<PluginPerformanceMetrics>> GetPluginPerformanceAsync(
        CancellationToken ct = default);
}

public sealed record CommandExecutionRecord
{
    public required string CommandText { get; init; }
    public required string CapabilityId { get; init; }
    public required string Status { get; init; }  // "success", "failure", "denied"
    public required DateTime ExecutedAt { get; init; }
    public int? ExecutionTimeMs { get; init; }
    public string? UserSessionId { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record CommandHistoryEntry
{
    public required int Id { get; init; }
    public required string CommandText { get; init; }
    public required string CapabilityId { get; init; }
    public required string Status { get; init; }
    public required DateTime ExecutedAt { get; init; }
    public int? ExecutionTimeMs { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record CapabilityUsageStats
{
    public required string CapabilityId { get; init; }
    public required string DisplayName { get; init; }
    public int TotalInvocations { get; init; }
    public int SuccessfulInvocations { get; init; }
    public int FailedInvocations { get; init; }
    public int DeniedInvocations { get; init; }
    public double AvgExecutionTimeMs { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? FirstUsedAt { get; init; }
}

public sealed record DailySummary
{
    public required string Date { get; init; }  // YYYY-MM-DD
    public int TotalCommands { get; init; }
    public int SuccessfulCommands { get; init; }
    public int UniqueCapabilitiesUsed { get; init; }
    public double AvgResponseTimeMs { get; init; }
    public int? PeakHour { get; init; }
    public string? MostUsedCapability { get; init; }
}

public sealed record CommandFrequencyHeatmap
{
    /// <summary>
    /// Heatmap data: [dayOfWeek][hourOfDay] = commandCount
    /// dayOfWeek: 0=Sunday, 6=Saturday
    /// hourOfDay: 0-23
    /// </summary>
    public required int[][] Data { get; init; }
}

public sealed record SystemHealthSnapshot
{
    public required DateTime SnapshotAt { get; init; }
    public double? CpuUsagePercent { get; init; }
    public double? MemoryUsagePercent { get; init; }
    public double? DiskUsagePercent { get; init; }
    public int? BatteryPercent { get; init; }
    public int? ActiveProcesses { get; init; }
    public bool NetworkConnected { get; init; }
}

public sealed record PluginPerformanceMetrics
{
    public required string PluginId { get; init; }
    public required string PluginName { get; init; }
    public int TotalCalls { get; init; }
    public double AvgResponseTimeMs { get; init; }
    public int ErrorCount { get; init; }
    public string? LastError { get; init; }
    public DateTime? LastCalledAt { get; init; }
    public bool Enabled { get; init; }
}
