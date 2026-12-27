using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-NET-005 — SetRadioState
/// Turns the Wi-Fi or Bluetooth radio on or off (or toggles it), like the Quick Settings buttons.
///
/// Uses the Windows Radio API (Windows.Devices.Radios, no admin rights needed). This project
/// targets plain net10.0-windows, which has no WinRT projection, so the call runs in the
/// built-in Windows PowerShell 5.1 (which can call WinRT). The script is fixed; only the
/// validated radio kind and target state are inserted — no user text reaches it.
///
/// Risk: Medium — turning Wi-Fi off disconnects the internet (trivially reversible).
/// Argument contract:
///   { "radio": "wifi" | "bluetooth", "enable": bool? }   — enable null = toggle
/// </summary>
public sealed class SetRadioStateHandler : CapabilityHandlerBase<SetRadioStateArgs>
{
    public SetRadioStateHandler(ILogger<SetRadioStateHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(SetRadioStateArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (kind, display) = NormalizeRadio(args.Radio);
        if (kind is null)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"Unknown radio '{args.Radio}'. Supported: wifi, bluetooth.", sw.Elapsed);

        var want = args.Enable switch { true => "On", false => "Off", null => "Toggle" };

        string[] parts;
        try
        {
            parts = await WindowsPowerShellScript.RunAsync(BuildScript(kind, want), TimeSpan.FromSeconds(15), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[CAP-NET-005] Radio script failed");
            return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                $"Could not change {display}: {ex.Message}", sw.Elapsed);
        }

        sw.Stop();
        switch (parts[0])
        {
            case "NORADIO":
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"This PC has no {display} radio.", sw.Elapsed);
            case "DENIED":
                return CapabilityResult.Failure(CapabilityFailureCause.InsufficientPrivilege,
                    $"Windows did not allow changing {display} (Settings > Privacy > Radios: let apps control device radios).", sw.Elapsed);
            case "RESULT" when parts.Length >= 4:
                var before = parts[1];
                var after = parts[2];
                var target = want == "Toggle" ? (before == "On" ? "Off" : "On") : want;
                if (after != target)
                {
                    // "Disabled" = blocked by a hardware switch or airplane mode.
                    var reason = after == "Disabled" ? " It is disabled (airplane mode or a hardware switch)." : $" ({parts[3]})";
                    Logger.LogWarning("[CAP-NET-005] {Radio} stayed {State} ({Status})", display, after, parts[3]);
                    return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                        $"Could not turn {display} {target.ToLowerInvariant()}; it is still {after.ToLowerInvariant()}.{reason}", sw.Elapsed);
                }
                var message = before == after
                    ? $"{display} was already {after.ToLowerInvariant()}."
                    : $"{display} is {after.ToLowerInvariant()}.";
                Logger.LogInformation("[CAP-NET-005] {Radio}: {Before} -> {After}", display, before, after);
                return CapabilityResult.Success(
                    new { radio = kind, state = after, changed = before != after, message }, sw.Elapsed);
            default:
                Logger.LogWarning("[CAP-NET-005] Unexpected radio script output: {Output}", string.Join("|", parts));
                return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                    $"Could not change {display}.", sw.Elapsed);
        }
    }

    internal static (string? Kind, string Display) NormalizeRadio(string? radio)
    {
        var r = (radio ?? "").Trim().ToLowerInvariant().Replace("-", "").Replace(" ", "");
        return r switch
        {
            "wifi" or "wlan" or "wireless" => ("WiFi", "Wi-Fi"),
            "bluetooth" or "bt" => ("Bluetooth", "Bluetooth"),
            _ => (null, "")
        };
    }

    private static string BuildScript(string kind, string want) => WindowsPowerShellScript.WinRtPrelude + "\n" + $$"""
        $null = [Windows.Devices.Radios.Radio, Windows.System.Devices, ContentType = WindowsRuntime]
        $access = Await ([Windows.Devices.Radios.Radio]::RequestAccessAsync()) ([Windows.Devices.Radios.RadioAccessStatus])
        if ("$access" -ne 'Allowed') { "DENIED|$access"; exit }
        function Find-Radio { (Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]])) | Where-Object { "$($_.Kind)" -eq '{{kind}}' } | Select-Object -First 1 }
        $radio = Find-Radio
        if (-not $radio) { 'NORADIO|'; exit }
        $before = "$($radio.State)"
        $target = '{{want}}'
        if ($target -eq 'Toggle') { $target = if ($before -eq 'On') { 'Off' } else { 'On' } }
        $status = 'Unchanged'
        if ($before -ne $target) {
            $status = Await ($radio.SetStateAsync([Windows.Devices.Radios.RadioState]::$target)) ([Windows.Devices.Radios.RadioAccessStatus])
            Start-Sleep -Milliseconds 300
        }
        "RESULT|$before|$((Find-Radio).State)|$status"
        """;

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.SetRadioState,
        Version             = SemanticVersion.V1,
        DisplayName         = "Set Radio State",
        Description         = "Turns Wi-Fi or Bluetooth on or off (radio: wifi|bluetooth; enable true=on, false=off, omit to toggle).",
        CategoryCode        = "NET",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Medium,
        PermissionScope     = "NET.Radio.Write",
        IdempotencyClass    = IdempotencyClass.Idempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(20),
        MaxTimeout          = TimeSpan.FromSeconds(30),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = true,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record SetRadioStateArgs
{
    /// <summary>"wifi" or "bluetooth".</summary>
    public string? Radio { get; init; }

    /// <summary>true = on, false = off, null = toggle.</summary>
    public bool? Enable { get; init; }
}
