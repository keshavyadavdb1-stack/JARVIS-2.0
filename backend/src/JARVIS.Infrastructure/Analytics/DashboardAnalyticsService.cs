using Microsoft.Data.Sqlite;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Analytics;

/// <summary>
/// IFC-DASH-01 implementation — Dashboard Analytics Service.
/// Tracks command execution history, usage statistics, and system health for the dashboard.
/// SQLite-backed storage for historical data and aggregated metrics.
///
/// RISK-002 fix: all database operations (reads and writes) are routed through
/// JarvisDatabase.ExecuteWriteAsync so they participate in the existing single-writer
/// SemaphoreSlim lock. This prevents concurrent access to the shared SqliteConnection
/// from SystemHealthMonitor and TurnOrchestrator calling this service simultaneously.
/// </summary>
public sealed class DashboardAnalyticsService : IDashboardAnalytics
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<DashboardAnalyticsService> _logger;

    public DashboardAnalyticsService(
        JarvisDatabase db,
        ILogger<DashboardAnalyticsService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task RecordCommandExecutionAsync(
        CommandExecutionRecord record,
        CancellationToken ct = default)
    {
        try
        {
            await _db.ExecuteWriteAsync(async conn =>
            {
                // Insert into command_history
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        INSERT INTO command_history
                        (command_text, capability_id, status, executed_at, execution_time_ms, user_session_id, error_message)
                        VALUES (@CommandText, @CapabilityId, @Status, @ExecutedAt, @ExecutionTimeMs, @UserSessionId, @ErrorMessage)
                        """;
                    cmd.Parameters.AddWithValue("@CommandText",    record.CommandText ?? (object)DBNull.Value);
                    cmd.Parameters.AddWithValue("@CapabilityId",   record.CapabilityId ?? (object)DBNull.Value);
                    cmd.Parameters.AddWithValue("@Status",         record.Status ?? (object)DBNull.Value);
                    cmd.Parameters.AddWithValue("@ExecutedAt",     record.ExecutedAt.ToString("o"));
                    cmd.Parameters.AddWithValue("@ExecutionTimeMs",record.ExecutionTimeMs.HasValue ? (object)record.ExecutionTimeMs.Value : DBNull.Value);
                    cmd.Parameters.AddWithValue("@UserSessionId",  record.UserSessionId ?? (object)DBNull.Value);
                    cmd.Parameters.AddWithValue("@ErrorMessage",   record.ErrorMessage  ?? (object)DBNull.Value);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                // Update capability_usage_stats
                await UpdateCapabilityStatsAsync(conn, record, ct);

                // Update daily_activity_summary
                await UpdateDailySummaryAsync(conn, record, ct);
            }, ct);

            _logger.LogDebug("Recorded command execution: {Capability} - {Status}",
                record.CapabilityId, record.Status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record command execution");
            // Don't throw - analytics recording should not break command execution
        }
    }

    public async Task<IReadOnlyList<CommandHistoryEntry>> GetCommandHistoryAsync(
        DateTime fromDate,
        DateTime toDate,
        int limit = 100,
        CancellationToken ct = default)
    {
        try
        {
            var results = new List<CommandHistoryEntry>();
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT id, command_text, capability_id, status, executed_at, execution_time_ms, error_message
                    FROM command_history
                    WHERE executed_at >= @FromDate AND executed_at <= @ToDate
                    ORDER BY executed_at DESC
                    LIMIT @Limit
                    """;
                cmd.Parameters.AddWithValue("@FromDate", fromDate.ToUniversalTime().ToString("o"));
                cmd.Parameters.AddWithValue("@ToDate",   toDate.ToUniversalTime().ToString("o"));
                cmd.Parameters.AddWithValue("@Limit",    limit);
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    results.Add(new CommandHistoryEntry
                    {
                        Id              = reader.IsDBNull(0) ? 0            : reader.GetInt32(0),
                        CommandText     = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                        CapabilityId    = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                        Status          = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                        ExecutedAt      = reader.IsDBNull(4) ? DateTime.MinValue : DateTime.Parse(reader.GetString(4)),
                        ExecutionTimeMs = reader.IsDBNull(5) ? null : (int?)reader.GetInt32(5),
                        ErrorMessage    = reader.IsDBNull(6) ? null : reader.GetString(6)
                    });
                }
            }, ct);
            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get command history");
            return Array.Empty<CommandHistoryEntry>();
        }
    }

    public async Task<IReadOnlyList<CapabilityUsageStats>> GetCapabilityUsageStatsAsync(
        int topN = 10,
        CancellationToken ct = default)
    {
        try
        {
            var results = new List<CapabilityUsageStats>();
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT capability_id, display_name, total_invocations, successful_invocations,
                           failed_invocations, denied_invocations, avg_execution_time_ms,
                           last_used_at, first_used_at
                    FROM capability_usage_stats
                    ORDER BY total_invocations DESC
                    LIMIT @TopN
                    """;
                cmd.Parameters.AddWithValue("@TopN", topN);
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    results.Add(new CapabilityUsageStats
                    {
                        CapabilityId          = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                        DisplayName           = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                        TotalInvocations      = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                        SuccessfulInvocations = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                        FailedInvocations     = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                        DeniedInvocations     = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                        AvgExecutionTimeMs    = reader.IsDBNull(6) ? 0.0 : reader.GetDouble(6),
                        LastUsedAt            = reader.IsDBNull(7) ? null : (DateTime?)DateTime.Parse(reader.GetString(7)),
                        FirstUsedAt           = reader.IsDBNull(8) ? null : (DateTime?)DateTime.Parse(reader.GetString(8))
                    });
                }
            }, ct);
            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get capability usage stats");
            return Array.Empty<CapabilityUsageStats>();
        }
    }

    public async Task<IReadOnlyList<DailySummary>> GetDailySummaryAsync(
        int days = 7,
        CancellationToken ct = default)
    {
        try
        {
            var results = new List<DailySummary>();
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT date, total_commands, successful_commands, unique_capabilities_used,
                           avg_response_time_ms, peak_hour, most_used_capability
                    FROM daily_activity_summary
                    WHERE date >= date('now', '-' || @Days || ' days')
                    ORDER BY date DESC
                    """;
                cmd.Parameters.AddWithValue("@Days", days);
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    results.Add(new DailySummary
                    {
                        Date                   = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                        TotalCommands          = reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                        SuccessfulCommands     = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                        UniqueCapabilitiesUsed = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                        AvgResponseTimeMs      = reader.IsDBNull(4) ? 0.0 : reader.GetDouble(4),
                        PeakHour               = reader.IsDBNull(5) ? null : (int?)reader.GetInt32(5),
                        MostUsedCapability     = reader.IsDBNull(6) ? null : reader.GetString(6)
                    });
                }
            }, ct);
            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get daily summary");
            return Array.Empty<DailySummary>();
        }
    }

    public async Task<CommandFrequencyHeatmap> GetCommandFrequencyHeatmapAsync(
        int days = 7,
        CancellationToken ct = default)
    {
        // Initialize 7x24 matrix
        var matrix = new int[7][];
        for (int i = 0; i < 7; i++) matrix[i] = new int[24];

        try
        {
            var fromDate = DateTime.Now.AddDays(-days).ToString("o");
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT
                        CAST(strftime('%w', executed_at) AS INTEGER) as day_of_week,
                        CAST(strftime('%H', executed_at) AS INTEGER) as hour,
                        COUNT(*) as count
                    FROM command_history
                    WHERE executed_at >= @FromDate
                    GROUP BY day_of_week, hour
                    """;
                cmd.Parameters.AddWithValue("@FromDate", fromDate);
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    int dow   = reader.GetInt32(0);
                    int hour  = reader.GetInt32(1);
                    int count = reader.GetInt32(2);
                    if (dow >= 0 && dow < 7 && hour >= 0 && hour < 24)
                        matrix[dow][hour] = count;
                }
            }, ct);
            return new CommandFrequencyHeatmap { Data = matrix };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get command frequency heatmap");
            return new CommandFrequencyHeatmap { Data = matrix };
        }
    }

    public async Task<IReadOnlyList<SystemHealthSnapshot>> GetSystemHealthTimelineAsync(
        DateTime fromDate,
        DateTime toDate,
        CancellationToken ct = default)
    {
        try
        {
            var results = new List<SystemHealthSnapshot>();
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT snapshot_at, cpu_usage_percent, memory_usage_percent, disk_usage_percent,
                           battery_percent, active_processes, network_connected
                    FROM system_health_snapshots
                    WHERE snapshot_at >= @FromDate AND snapshot_at <= @ToDate
                    ORDER BY snapshot_at ASC
                    """;
                // Snapshots are stored in UTC and compared as text.
                cmd.Parameters.AddWithValue("@FromDate", fromDate.ToUniversalTime().ToString("o"));
                cmd.Parameters.AddWithValue("@ToDate",   toDate.ToUniversalTime().ToString("o"));
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    results.Add(new SystemHealthSnapshot
                    {
                        SnapshotAt           = DateTime.Parse(reader.GetString(0)),
                        CpuUsagePercent      = reader.IsDBNull(1) ? null : (double?)reader.GetDouble(1),
                        MemoryUsagePercent   = reader.IsDBNull(2) ? null : (double?)reader.GetDouble(2),
                        DiskUsagePercent     = reader.IsDBNull(3) ? null : (double?)reader.GetDouble(3),
                        BatteryPercent       = reader.IsDBNull(4) ? null : (int?)reader.GetInt32(4),
                        ActiveProcesses      = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                        NetworkConnected     = !reader.IsDBNull(6) && reader.GetInt32(6) == 1
                    });
                }
            }, ct);
            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get system health timeline");
            return Array.Empty<SystemHealthSnapshot>();
        }
    }

    public async Task RecordSystemHealthSnapshotAsync(
        SystemHealthSnapshot snapshot,
        CancellationToken ct = default)
    {
        try
        {
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO system_health_snapshots
                    (snapshot_at, cpu_usage_percent, memory_usage_percent, disk_usage_percent,
                     battery_percent, active_processes, network_connected)
                    VALUES (@SnapshotAt, @CpuUsagePercent, @MemoryUsagePercent, @DiskUsagePercent,
                            @BatteryPercent, @ActiveProcesses, @NetworkConnected)
                    """;
                cmd.Parameters.AddWithValue("@SnapshotAt",          snapshot.SnapshotAt.ToString("o"));
                cmd.Parameters.AddWithValue("@CpuUsagePercent",     snapshot.CpuUsagePercent.HasValue    ? (object)snapshot.CpuUsagePercent.Value    : DBNull.Value);
                cmd.Parameters.AddWithValue("@MemoryUsagePercent",  snapshot.MemoryUsagePercent.HasValue ? (object)snapshot.MemoryUsagePercent.Value  : DBNull.Value);
                cmd.Parameters.AddWithValue("@DiskUsagePercent",    snapshot.DiskUsagePercent.HasValue   ? (object)snapshot.DiskUsagePercent.Value    : DBNull.Value);
                cmd.Parameters.AddWithValue("@BatteryPercent",      snapshot.BatteryPercent.HasValue     ? (object)snapshot.BatteryPercent.Value      : DBNull.Value);
                cmd.Parameters.AddWithValue("@ActiveProcesses",     snapshot.ActiveProcesses);
                cmd.Parameters.AddWithValue("@NetworkConnected",    snapshot.NetworkConnected ? 1 : 0);
                await cmd.ExecuteNonQueryAsync(ct);
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record system health snapshot");
        }
    }

    public async Task<IReadOnlyList<PluginPerformanceMetrics>> GetPluginPerformanceAsync(
        CancellationToken ct = default)
    {
        try
        {
            var results = new List<PluginPerformanceMetrics>();
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT plugin_id, plugin_name, total_calls, avg_response_time_ms,
                           error_count, last_error, last_called_at, enabled
                    FROM plugin_performance
                    ORDER BY total_calls DESC
                    """;
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    results.Add(new PluginPerformanceMetrics
                    {
                        PluginId          = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                        PluginName        = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                        TotalCalls        = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                        AvgResponseTimeMs = reader.IsDBNull(3) ? 0.0 : reader.GetDouble(3),
                        ErrorCount        = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                        LastError         = reader.IsDBNull(5) ? null : reader.GetString(5),
                        LastCalledAt      = reader.IsDBNull(6) ? null : (DateTime?)DateTime.Parse(reader.GetString(6)),
                        Enabled           = !reader.IsDBNull(7) && reader.GetInt32(7) == 1
                    });
                }
            }, ct);
            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get plugin performance");
            return Array.Empty<PluginPerformanceMetrics>();
        }
    }

    // ── Internals ─────────────────────────────────────────────────────────────

    private static async Task UpdateCapabilityStatsAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        CommandExecutionRecord record,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO capability_usage_stats
            (capability_id, display_name, total_invocations, successful_invocations,
             failed_invocations, denied_invocations, avg_execution_time_ms, last_used_at, first_used_at)
            VALUES (@CapabilityId, @CapabilityId, 1,
                    CASE WHEN @Status = 'success' THEN 1 ELSE 0 END,
                    CASE WHEN @Status = 'failure' THEN 1 ELSE 0 END,
                    CASE WHEN @Status = 'denied'  THEN 1 ELSE 0 END,
                    COALESCE(@ExecutionTimeMs, 0),
                    @ExecutedAt, @ExecutedAt)
            ON CONFLICT(capability_id) DO UPDATE SET
                total_invocations = total_invocations + 1,
                successful_invocations = successful_invocations +
                    CASE WHEN @Status = 'success' THEN 1 ELSE 0 END,
                failed_invocations = failed_invocations +
                    CASE WHEN @Status = 'failure' THEN 1 ELSE 0 END,
                denied_invocations = denied_invocations +
                    CASE WHEN @Status = 'denied'  THEN 1 ELSE 0 END,
                avg_execution_time_ms =
                    (avg_execution_time_ms * total_invocations + COALESCE(@ExecutionTimeMs, 0)) / (total_invocations + 1),
                last_used_at = @ExecutedAt
            """;
        cmd.Parameters.AddWithValue("@CapabilityId",    record.CapabilityId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@Status",          record.Status ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ExecutionTimeMs", record.ExecutionTimeMs.HasValue ? (object)record.ExecutionTimeMs.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@ExecutedAt",      record.ExecutedAt.ToString("o"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpdateDailySummaryAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        CommandExecutionRecord record,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO daily_activity_summary
            (date, total_commands, successful_commands, unique_capabilities_used,
             avg_response_time_ms, peak_hour, most_used_capability)
            VALUES (@Date, 1,
                    CASE WHEN @Status = 'success' THEN 1 ELSE 0 END,
                    1, COALESCE(@ExecutionTimeMs, 0), @Hour, @CapabilityId)
            ON CONFLICT(date) DO UPDATE SET
                total_commands = total_commands + 1,
                successful_commands = successful_commands +
                    CASE WHEN @Status = 'success' THEN 1 ELSE 0 END,
                avg_response_time_ms =
                    (avg_response_time_ms * total_commands + COALESCE(@ExecutionTimeMs, 0)) / (total_commands + 1)
            """;
        cmd.Parameters.AddWithValue("@Date",            record.ExecutedAt.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("@Status",          record.Status ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ExecutionTimeMs", record.ExecutionTimeMs.HasValue ? (object)record.ExecutionTimeMs.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@Hour",            record.ExecutedAt.Hour);
        cmd.Parameters.AddWithValue("@CapabilityId",    record.CapabilityId ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}