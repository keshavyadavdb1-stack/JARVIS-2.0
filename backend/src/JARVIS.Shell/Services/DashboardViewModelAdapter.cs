using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell.Services;

/// <summary>
/// NEXT-4 FIX: Dashboard view model adapter.
/// Transforms IDashboardAnalytics data into UI-friendly formats.
/// Replaces the old DashboardDataService that bypassed DI.
/// </summary>
public sealed class DashboardViewModelAdapter
{
    private readonly IDashboardAnalytics _analytics;

    public DashboardViewModelAdapter(IDashboardAnalytics analytics)
    {
        _analytics = analytics;
    }

    // ── Summary Statistics ────────────────────────────────────────────────

    public async Task<SummaryData> GetTodaySummaryAsync()
    {
        try
        {
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            
            // Get today's commands
            var commands = await _analytics.GetCommandHistoryAsync(today, tomorrow, limit: 1000);

            var totalCommands = commands.Count;
            var successfulCommands = commands.Count(c => c.Status == "success");
            var successRate = totalCommands > 0 ? (successfulCommands * 100.0 / totalCommands) : 0.0;
            var avgTime = commands.Where(c => c.ExecutionTimeMs.HasValue)
                                  .Select(c => c.ExecutionTimeMs!.Value)
                                  .DefaultIfEmpty(0)
                                  .Average();

            return new SummaryData
            {
                TotalCommands = totalCommands,
                SuccessRate = successRate,
                AvgResponseTime = avgTime
            };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardAdapter] Error getting summary: {ex.Message}");
            return new SummaryData { TotalCommands = 0, SuccessRate = 0, AvgResponseTime = 0 };
        }
    }

    // ── System Health ─────────────────────────────────────────────────────

    public async Task<SystemHealthData> GetLatestSystemHealthAsync()
    {
        try
        {
            // Get last hour of health data
            var toDate = DateTime.Now;
            var fromDate = toDate.AddHours(-1);
            
            var snapshots = await _analytics.GetSystemHealthTimelineAsync(fromDate, toDate);
            var latest = snapshots.OrderByDescending(s => s.SnapshotAt).FirstOrDefault();

            if (latest == null)
            {
                return new SystemHealthData
                {
                    MemoryUsage = 0,
                    DiskUsage = 0,
                    BatteryPercent = 0
                };
            }

            return new SystemHealthData
            {
                CpuUsage = latest.CpuUsagePercent,
                MemoryUsage = latest.MemoryUsagePercent ?? 0,
                DiskUsage = latest.DiskUsagePercent ?? 0,
                BatteryPercent = latest.BatteryPercent ?? 0
            };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardAdapter] Error getting health: {ex.Message}");
            return new SystemHealthData { MemoryUsage = 0, DiskUsage = 0, BatteryPercent = 0 };
        }
    }

    // ── Recent Commands ───────────────────────────────────────────────────

    public async Task<List<RecentCommandItem>> GetRecentCommandsAsync(int count)
    {
        try
        {
            var toDate = DateTime.Now;
            var fromDate = toDate.AddDays(-7); // Last week
            
            var commands = await _analytics.GetCommandHistoryAsync(fromDate, toDate, limit: count);

            return commands.Select(cmd => new RecentCommandItem
            {
                CommandText = cmd.CommandText,
                TimeAgo = FormatTimeAgo(cmd.ExecutedAt),
                Status = cmd.Status
            }).ToList();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardAdapter] Error getting recent commands: {ex.Message}");
            return new List<RecentCommandItem>();
        }
    }

    // ── Top Capabilities ──────────────────────────────────────────────────

    public async Task<List<CapabilityUsage>> GetTopCapabilitiesAsync(int count)
    {
        try
        {
            var stats = await _analytics.GetCapabilityUsageStatsAsync(topN: count);

            return stats.Select(cap => new CapabilityUsage
            {
                DisplayName = cap.DisplayName,
                Count = cap.TotalInvocations
            }).ToList();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardAdapter] Error getting top capabilities: {ex.Message}");
            return new List<CapabilityUsage>();
        }
    }

    // ── Activity Timeline ─────────────────────────────────────────────────

    public async Task<List<int>> GetHourlyActivityAsync()
    {
        try
        {
            var toDate = DateTime.Now;
            var fromDate = toDate.AddDays(-1); // Last 24 hours
            
            var commands = await _analytics.GetCommandHistoryAsync(fromDate, toDate, limit: 10000);

            // Group by hour bucket
            var hourlyData = new List<int>(24);
            for (int i = 23; i >= 0; i--)
            {
                var hourStart = DateTime.Now.AddHours(-i);
                var hourEnd = hourStart.AddHours(1);

                var count = commands.Count(c => c.ExecutedAt >= hourStart && c.ExecutedAt < hourEnd);
                hourlyData.Add(count);
            }

            return hourlyData;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardAdapter] Error getting hourly activity: {ex.Message}");
            return Enumerable.Repeat(0, 24).ToList();
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static string FormatTimeAgo(DateTime executedAt)
    {
        try
        {
            var elapsed = DateTime.Now - executedAt;

            if (elapsed.TotalSeconds < 60)
                return $"{(int)elapsed.TotalSeconds}s ago";
            if (elapsed.TotalMinutes < 60)
                return $"{(int)elapsed.TotalMinutes}m ago";
            if (elapsed.TotalHours < 24)
                return $"{(int)elapsed.TotalHours}h ago";
            
            return $"{(int)elapsed.TotalDays}d ago";
        }
        catch
        {
            return "recently";
        }
    }
}

// ── Public Data Models ────────────────────────────────────────────────────

public sealed class SummaryData
{
    public int TotalCommands { get; init; }
    public double SuccessRate { get; init; }
    public double AvgResponseTime { get; init; }
}

public sealed class SystemHealthData
{
    /// <summary>Null when there is no reading.</summary>
    public double? CpuUsage { get; init; }
    public double MemoryUsage { get; init; }
    public double DiskUsage { get; init; }
    public int BatteryPercent { get; init; }
}

public sealed class CapabilityUsage
{
    public required string DisplayName { get; init; }
    public int Count { get; init; }
}
