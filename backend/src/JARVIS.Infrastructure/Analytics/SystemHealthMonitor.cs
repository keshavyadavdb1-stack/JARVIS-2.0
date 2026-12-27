using System.Diagnostics;
using System.Management;
using System.Net.NetworkInformation;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Analytics;

/// <summary>
/// Background service that periodically captures system health snapshots
/// for the dashboard analytics timeline.
/// Runs every 5 minutes by default.
/// </summary>
public sealed class SystemHealthMonitor : BackgroundService
{
    private readonly IDashboardAnalytics _analytics;
    private readonly ILogger<SystemHealthMonitor> _logger;
    private readonly TimeSpan _captureInterval = TimeSpan.FromMinutes(5);

    /// <summary>Whole-machine CPU percent, or a negative value when Windows gives no reading.</summary>
    internal Func<double> ReadCpuUsage { get; init; } = CpuUsage.Read;

    public SystemHealthMonitor(
        IDashboardAnalytics analytics,
        ILogger<SystemHealthMonitor> logger)
    {
        _analytics = analytics;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("System Health Monitor started (interval: {Interval})", _captureInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CaptureSystemHealthSnapshotAsync(stoppingToken);
                await Task.Delay(_captureInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error capturing system health snapshot");
                // Continue monitoring even if one snapshot fails
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }

        _logger.LogInformation("System Health Monitor stopped");
    }

    internal async Task CaptureSystemHealthSnapshotAsync(CancellationToken ct)
    {
        var snapshot = new SystemHealthSnapshot
        {
            SnapshotAt = DateTime.UtcNow,
            CpuUsagePercent = GetCpuUsage(),
            MemoryUsagePercent = GetMemoryUsage(),
            DiskUsagePercent = GetDiskUsage(),
            BatteryPercent = GetBatteryLevel(),
            ActiveProcesses = GetActiveProcessCount(),
            NetworkConnected = IsNetworkConnected()
        };

        await _analytics.RecordSystemHealthSnapshotAsync(snapshot, ct);

        _logger.LogDebug(
            "Health snapshot: CPU={Cpu:F1}%, Mem={Mem:F1}%, Disk={Disk:F1}%, Battery={Battery}%, Processes={Procs}, Network={Net}",
            snapshot.CpuUsagePercent, snapshot.MemoryUsagePercent, snapshot.DiskUsagePercent,
            snapshot.BatteryPercent, snapshot.ActiveProcesses, snapshot.NetworkConnected);
    }

    private double? GetCpuUsage()
    {
        try
        {
            var usage = ReadCpuUsage();
            return usage < 0 ? null : usage;
        }
        catch
        {
            return null;
        }
    }

    private static double? GetMemoryUsage()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_OperatingSystem");
            foreach (ManagementObject obj in searcher.Get())
            {
                var totalMem = Convert.ToDouble(obj["TotalVisibleMemorySize"]);
                var freeMem = Convert.ToDouble(obj["FreePhysicalMemory"]);
                var usedMem = totalMem - freeMem;
                return (usedMem / totalMem) * 100.0;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static double? GetDiskUsage()
    {
        try
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed);

            long totalSize = 0;
            long usedSize = 0;

            foreach (var drive in drives)
            {
                totalSize += drive.TotalSize;
                usedSize += drive.TotalSize - drive.AvailableFreeSpace;
            }

            if (totalSize > 0)
            {
                return (usedSize / (double)totalSize) * 100.0;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static int? GetBatteryLevel()
    {
        try
        {
            var powerStatus = System.Windows.Forms.SystemInformation.PowerStatus;
            if (powerStatus.BatteryChargeStatus == System.Windows.Forms.BatteryChargeStatus.NoSystemBattery)
            {
                return null; // Desktop machine, no battery
            }

            return (int)(powerStatus.BatteryLifePercent * 100);
        }
        catch
        {
            return null;
        }
    }

    private static int GetActiveProcessCount()
    {
        try
        {
            return Process.GetProcesses().Length;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsNetworkConnected()
    {
        try
        {
            return NetworkInterface.GetIsNetworkAvailable();
        }
        catch
        {
            return false;
        }
    }
}
