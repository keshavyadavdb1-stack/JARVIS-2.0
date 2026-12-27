using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-014 — GetDiskInfo
/// Returns disk space information for all fixed drives.
///
/// Risk: Low — read-only diagnostics.
/// Idempotent: yes.
///
/// Reuses DriveInfo.GetDrives() logic from GetSystemHealthReportHandler.
/// </summary>
public sealed class GetDiskInfoHandler : CapabilityHandlerBase<GetDiskInfoArgs>
{
    private readonly Func<IReadOnlyList<DriveHealthInfo>> _driveSource;

    public GetDiskInfoHandler(
        ILogger<GetDiskInfoHandler> logger,
        Func<IReadOnlyList<DriveHealthInfo>>? driveSource = null) : base(logger)
    {
        _driveSource = driveSource ?? GetDriveInfo;
    }

    protected override Task<CapabilityResult> ExecuteAsync(
        GetDiskInfoArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!TryResolveScope(args, out var include, out var exclude, out var metric, out var error))
        {
            sw.Stop();
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue, error, sw.Elapsed));
        }
        try
        {
            var available = _driveSource();
            var selection = SelectDrives(available, include, exclude);

            sw.Stop();
            Logger.LogDebug("[CAP-SYS-014] Disk info: {Count} drives selected of {Total}",
                selection.Drives.Count, available.Count);

            return Task.FromResult(CapabilityResult.Success(
                new GetDiskInfoResult(
                    selection.Drives,
                    selection.Missing,
                    available.Select(drive => drive.Name).ToArray(),
                    include,
                    exclude,
                    metric), sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-014] Failed to get disk info");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Disk info error: {ex.Message}", sw.Elapsed));
        }
    }

    /// <summary>Applies an explicit drive scope to the available fixed drives; missing drives are reported, never fabricated.</summary>
    public static (IReadOnlyList<DriveHealthInfo> Drives, IReadOnlyList<string> Missing) SelectDrives(
        IReadOnlyList<DriveHealthInfo> available,
        IReadOnlyList<string> include,
        IReadOnlyList<string> exclude)
    {
        var missing = new List<string>();
        var selected = new List<DriveHealthInfo>();
        if (include.Count == 0)
        {
            foreach (var drive in available)
                if (!IsExcluded(drive.Name, exclude)) selected.Add(drive);
            return (selected, missing);
        }
        foreach (var label in include)
        {
            var match = available.FirstOrDefault(drive => DriveLabel.Same(drive.Name, label));
            if (match is null) missing.Add(label);
            else if (!IsExcluded(match.Name, exclude)) selected.Add(match);
        }
        return (selected, missing);
    }

    private static bool TryResolveScope(
        GetDiskInfoArgs args,
        out IReadOnlyList<string> include,
        out IReadOnlyList<string> exclude,
        out string? metric,
        out string error)
    {
        var includes = new List<string>();
        var excludes = new List<string>();
        include = includes;
        exclude = excludes;
        metric = args.Metric?.Trim().ToLowerInvariant() switch
        {
            "free" => "free",
            "used" => "used",
            "total" => "total",
            "percentage" => "percentage",
            _ => null
        };
        error = string.Empty;
        foreach (var raw in new[] { args.Drive }.Concat(args.Drives ?? Array.Empty<string>()))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var label = DriveLabel.Normalize(raw);
            if (label is null)
            {
                error = $"Drive label '{raw}' is not valid. Use a letter such as D:.";
                return false;
            }
            if (!includes.Contains(label, StringComparer.OrdinalIgnoreCase)) includes.Add(label);
        }
        foreach (var raw in args.ExcludeDrives ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var label = DriveLabel.Normalize(raw);
            if (label is null)
            {
                error = $"Drive label '{raw}' is not valid. Use a letter such as D:.";
                return false;
            }
            if (!excludes.Contains(label, StringComparer.OrdinalIgnoreCase)) excludes.Add(label);
        }
        return true;
    }

    private static bool IsExcluded(string driveName, IReadOnlyList<string> exclude) =>
        exclude.Any(label => DriveLabel.Same(driveName, label));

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

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.GetDiskInfo,
        Version          = SemanticVersion.V1,
        DisplayName      = "Get Disk Info",
        Description      = "Returns disk space information for fixed drives, optionally filtered to requested drives.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Info.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous file system queries.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetDiskInfoArgs
{
    /// <summary>One requested drive label: "D", "D:", "D:\\" or "D drive".</summary>
    public string? Drive { get; init; }

    /// <summary>Several explicitly requested drive labels.</summary>
    public string[]? Drives { get; init; }

    /// <summary>Drives to leave out of an all-drive request.</summary>
    public string[]? ExcludeDrives { get; init; }

    /// <summary>Optional requested measure: free, used, total or percentage.</summary>
    public string? Metric { get; init; }
}

public sealed record GetDiskInfoResult(
    IReadOnlyList<DriveHealthInfo> Drives,
    IReadOnlyList<string> MissingDrives,
    IReadOnlyList<string> AvailableDrives,
    IReadOnlyList<string> RequestedDrives,
    IReadOnlyList<string> ExcludedDrives,
    string? RequestedMetric);

public sealed record DriveHealthInfo(
    string Name, double TotalGb, double FreeGb, double UsedPercent)
{
    public double UsedGb => Math.Round(Math.Max(0, TotalGb - FreeGb), 1);
}
