using System.Management;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-002 — SetDisplayBrightness
/// Sets display brightness via WMI WmiMonitorBrightnessMethods.
/// Supported on laptops and WMI-capable monitors.
///
/// Risk: Low (reversible). Idempotent: yes.
///
/// Argument contract:
///   { "level": int }   — absolute 0-100
///   { "delta": int }   — relative adjustment
/// </summary>
public sealed class SetDisplayBrightnessHandler : CapabilityHandlerBase<SetDisplayBrightnessArgs>
{
    public SetDisplayBrightnessHandler(ILogger<SetDisplayBrightnessHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(SetDisplayBrightnessArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // F15: a PC whose monitor has no WMI brightness control (typical desktop) returns no
            // instances; that used to start from a made-up 50% and report success.
            if (ReadBrightness() is not { } current)
                return Task.FromResult(Unsupported(sw));
            int target;

            if (args.Delta.HasValue)
                target = Math.Clamp(current + args.Delta.Value, 0, 100);
            else if (args.Level.HasValue)
                target = Math.Clamp(args.Level.Value, 0, 100);
            else
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "SetDisplayBrightness requires 'level' or 'delta'."));

            if (!WriteBrightness((byte)target))
                return Task.FromResult(Unsupported(sw));
            sw.Stop();

            Logger.LogInformation("[CAP-SYS-002] Brightness set to {Level}%", target);
            return Task.FromResult(CapabilityResult.Success(new { level = target }, sw.Elapsed));
        }
        catch (ManagementException mex) when (
            mex.ErrorCode == ManagementStatus.NotFound ||
            mex.ErrorCode == ManagementStatus.InvalidQuery)
        {
            return Task.FromResult(Unsupported(sw));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-002] Failed to set brightness");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.DeviceUnavailable,
                $"WMI error: {ex.Message}", sw.Elapsed));
        }
    }

    // Seams for tests; production uses WMI.
    internal Func<int?> ReadBrightness { get; init; } = GetCurrentBrightness;
    internal Func<byte, bool> WriteBrightness { get; init; } = SetBrightness;

    private CapabilityResult Unsupported(System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        Logger.LogWarning("[CAP-SYS-002] WMI brightness not supported on this device.");
        return CapabilityResult.Failure(
            CapabilityFailureCause.Unsupported,
            "This display does not support WMI brightness control. " +
            "Use Windows Settings → Display to adjust manually.", sw.Elapsed);
    }

    /// <summary>Current level, or null when no display exposes WMI brightness.</summary>
    private static int? GetCurrentBrightness()
    {
        var scope  = new ManagementScope(@"\\.\root\wmi");
        var query  = new ObjectQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness");
        var search = new ManagementObjectSearcher(scope, query);
        var result = search.Get();

        foreach (ManagementObject obj in result)
        {
            int val = Convert.ToInt32(obj["CurrentBrightness"]);
            obj.Dispose();
            result.Dispose();
            search.Dispose();
            return val;
        }
        result.Dispose();
        search.Dispose();
        return null;
    }

    /// <summary>True when a display accepted the new level.</summary>
    private static bool SetBrightness(byte level)
    {
        var scope  = new ManagementScope(@"\\.\root\wmi");
        var query  = new ObjectQuery("SELECT * FROM WmiMonitorBrightnessMethods");
        var search = new ManagementObjectSearcher(scope, query);
        var result = search.Get();

        var applied = false;
        foreach (ManagementObject obj in result)
        {
            obj.InvokeMethod("WmiSetBrightness", new object[] { 0u, level });
            obj.Dispose();
            applied = true;
            break;
        }
        result.Dispose();
        search.Dispose();
        return applied;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.SetDisplayBrightness,
        Version          = SemanticVersion.V1,
        DisplayName      = "Set Display Brightness",
        Description      = "Sets display brightness via WMI. Supported on laptops and WMI-capable monitors.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Display.Write",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(3),
        MaxTimeout       = TimeSpan.FromSeconds(10),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous WMI call.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record SetDisplayBrightnessArgs
{
    [System.ComponentModel.DataAnnotations.Range(0, 100)]
    public int? Level { get; init; }
    [System.ComponentModel.DataAnnotations.Range(-100, 100)]
    public int? Delta { get; init; }
}
