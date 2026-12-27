using System.Diagnostics;
using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using JARVIS.Infrastructure.Diagnostics;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-DIAG-001 — GetSystemHealthReport
/// Returns a snapshot of system health: CPU, RAM, disk, battery, uptime.
///
/// Risk: Low — read-only diagnostics.
/// Idempotent: yes.
///
/// Argument contract: none required.
///   { "includeDisk": bool? }    — include per-drive disk usage (default true)
///   { "includeBattery": bool? } — include battery status (default true)
/// </summary>
public sealed class GetSystemHealthReportHandler : CapabilityHandlerBase<GetSystemHealthArgs>
{
    public GetSystemHealthReportHandler(ILogger<GetSystemHealthReportHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(
        GetSystemHealthArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var memory = SystemMemory.Read();
            var report = new SystemHealthReport
            {
                CapturedAt       = DateTimeOffset.UtcNow,
                UptimeSeconds    = (long)GetUptime().TotalSeconds,
                CpuUsagePercent  = CpuUsage.Read(),
                RamUsedMb        = memory?.UsedMb ?? 0,
                RamTotalMb       = memory?.TotalMb ?? 0,
                Drives           = args.IncludeDisk != false ? GetDriveInfo() : [],
                Battery          = args.IncludeBattery != false ? GetBatteryInfo() : null
            };

            sw.Stop();
            Logger.LogDebug("[CAP-DIAG-001] Health report: CPU={Cpu}% RAM={Ram}/{Total}MB",
                report.CpuUsagePercent, report.RamUsedMb, report.RamTotalMb);

            return Task.FromResult(CapabilityResult.Success(report, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-DIAG-001] Failed to collect system health");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Health report error: {ex.Message}", sw.Elapsed));
        }
    }

    private static TimeSpan GetUptime()
    {
        var tickCount = (long)GetTickCount64();
        return TimeSpan.FromMilliseconds(tickCount);
    }

    private static List<DriveHealthInfo> GetDriveInfo()
    {
        var drives = new List<DriveHealthInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed) continue;
            try
            {
                drives.Add(new DriveHealthInfo(
                    Name:        drive.Name,
                    TotalGb:     Math.Round((double)drive.TotalSize / (1024 * 1024 * 1024), 1),
                    FreeGb:      Math.Round((double)drive.AvailableFreeSpace / (1024 * 1024 * 1024), 1),
                    UsedPercent: Math.Round(100.0 * (drive.TotalSize - drive.AvailableFreeSpace) / drive.TotalSize, 1)));
            }
            catch { /* inaccessible drive */ }
        }
        return drives;
    }

    private static BatteryInfo? GetBatteryInfo()
    {
        try
        {
            var status = SystemPowerStatus.Get();
            return new BatteryInfo(
                IsPresent:    status.BatteryFlag != 128,
                ChargePercent: status.BatteryLifePercent == 255 ? -1 : (int)status.BatteryLifePercent,
                IsCharging:   (status.BatteryFlag & 8) != 0,
                IsOnAcPower:  status.ACLineStatus == 1);
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.GetSystemHealthReport,
        Version          = SemanticVersion.V1,
        DisplayName      = "Get System Health Report",
        Description      = "Returns CPU usage, RAM, disk space, battery status and system uptime.",
        OutputSchema     = "{CapturedAt: string, UptimeSeconds: number, CpuUsagePercent: number, RamUsedMb: number, RamTotalMb: number, Drives: object[], Battery: object or null}",
        OutputType       = typeof(SystemHealthReport),
        CategoryCode     = "DIAG",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "DIAG.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous WMI queries.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetSystemHealthArgs
{
    public bool? IncludeDisk    { get; init; }
    public bool? IncludeBattery { get; init; }
}

public sealed record SystemHealthReport
{
    public required DateTimeOffset          CapturedAt       { get; init; }
    public required long                    UptimeSeconds    { get; init; }
    public required double                  CpuUsagePercent  { get; init; }
    public required long                    RamUsedMb        { get; init; }
    public required long                    RamTotalMb       { get; init; }
    public required IReadOnlyList<DriveHealthInfo> Drives   { get; init; }
    public BatteryInfo?                     Battery          { get; init; }
}

// Note: DriveHealthInfo and BatteryInfo are now defined in GetDiskInfoHandler.cs and GetBatteryInfoHandler.cs respectively
// This file uses those shared types to avoid duplication

// P/Invoke for battery status
[StructLayout(LayoutKind.Sequential)]
file struct SYSTEM_POWER_STATUS
{
    public byte ACLineStatus;
    public byte BatteryFlag;
    public byte BatteryLifePercent;
    public byte SystemStatusFlag;
    public int  BatteryLifeTime;
    public int  BatteryFullLifeTime;
}

file static class SystemPowerStatus
{
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    public static SYSTEM_POWER_STATUS Get()
    {
        GetSystemPowerStatus(out var s);
        return s;
    }
}
