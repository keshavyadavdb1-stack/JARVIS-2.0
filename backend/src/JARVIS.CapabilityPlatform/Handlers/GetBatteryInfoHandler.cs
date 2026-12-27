using System.Diagnostics;
using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-015 — GetBatteryInfo
/// Returns battery status, charge percentage, charging state, and AC power status.
///
/// Risk: Low — read-only diagnostics.
/// Idempotent: yes.
///
/// Reuses GetSystemPowerStatus P/Invoke from GetSystemHealthReportHandler.
/// </summary>
public sealed class GetBatteryInfoHandler : CapabilityHandlerBase<GetBatteryInfoArgs>
{
    public GetBatteryInfoHandler(ILogger<GetBatteryInfoHandler> logger) : base(logger) { }

    /// <summary>Reads the Windows power status, or null when the call fails. Replaceable in tests.</summary>
    internal Func<PowerStatusReading?> ReadPowerStatus { get; init; } = SystemPowerStatus.Read;

    // SYSTEM_POWER_STATUS.BatteryFlag bits
    private const byte FlagCharging  = 8;
    private const byte FlagNoBattery = 128;
    private const byte FlagUnknown   = 255;

    protected override Task<CapabilityResult> ExecuteAsync(
        GetBatteryInfoArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var reading = ReadPowerStatus();
            sw.Stop();

            // F37: the API's return value was ignored, so a failed call (zeroed struct) read as
            // "battery present, 0%, on battery", and an unknown status (255) as present and charging.
            if (reading is null)
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.Unknown, "I couldn't read the battery status from Windows.", sw.Elapsed));
            if (reading.BatteryFlag == FlagUnknown)
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.Unknown, "Windows reports the battery status as unknown.", sw.Elapsed));

            var batteryInfo = ToBatteryInfo(reading);
            Logger.LogDebug("[CAP-SYS-015] Battery: Present={Present}, Charge={Charge}%",
                batteryInfo.IsPresent, batteryInfo.ChargePercent);

            return Task.FromResult(CapabilityResult.Success(batteryInfo, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-015] Failed to get battery info");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Battery info error: {ex.Message}", sw.Elapsed));
        }
    }

    internal static BatteryInfo ToBatteryInfo(PowerStatusReading reading)
    {
        var present = (reading.BatteryFlag & FlagNoBattery) == 0;
        return new BatteryInfo(
            IsPresent:     present,
            ChargePercent: present && reading.BatteryLifePercent <= 100 ? reading.BatteryLifePercent : -1,
            IsCharging:    present && (reading.BatteryFlag & FlagCharging) != 0,
            IsOnAcPower:   reading.ACLineStatus == 1);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.GetBatteryInfo,
        Version          = SemanticVersion.V1,
        DisplayName      = "Get Battery Info",
        Description      = "Returns battery status, charge percentage, charging state, and AC power status.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Info.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous P/Invoke call.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetBatteryInfoArgs
{
    // No required arguments
}

public sealed record BatteryInfo(
    bool IsPresent, int ChargePercent, bool IsCharging, bool IsOnAcPower);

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

/// <summary>The fields of SYSTEM_POWER_STATUS the handler uses.</summary>
internal sealed record PowerStatusReading(byte ACLineStatus, byte BatteryFlag, byte BatteryLifePercent);

file static class SystemPowerStatus
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    public static PowerStatusReading? Read() =>
        GetSystemPowerStatus(out var s)
            ? new PowerStatusReading(s.ACLineStatus, s.BatteryFlag, s.BatteryLifePercent)
            : null;
}
