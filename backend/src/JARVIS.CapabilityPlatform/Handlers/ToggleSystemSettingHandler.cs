using Microsoft.Win32;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-004 — ToggleSystemSetting.
/// Allowlisted HKCU settings only (no system-wide policy, no secrets).
/// Toggles per-user Explorer and Windows theme settings via Registry.
/// 
/// SCOPE: Dark mode, file extensions visibility, hidden files visibility, transparency effects,
/// microphone mute, screen-off / sleep timeouts (powercfg, current user scheme) and the power
/// mode (Best performance / Balanced / Best power efficiency) — all per-user, no admin rights.
/// OUT OF SCOPE: Connectivity toggles — Wi-Fi/Bluetooth are CAP-NET-005 SetRadioState.
/// </summary>
public sealed class ToggleSystemSettingHandler : CapabilityHandlerBase<ToggleSystemSettingArgs>
{
    public ToggleSystemSettingHandler(ILogger<ToggleSystemSettingHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(ToggleSystemSettingArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var name = (args.Setting ?? "").Trim().ToLowerInvariant();
        var enable = args.Enable;

        try
        {
            var extended = ApplyExtendedSetting(name, args);
            if (extended is not null)
            {
                sw.Stop();
                Logger.LogInformation("[CAP-SYS-004] Setting '{Setting}': {Message}", name, extended.Value.Message);
                return Task.FromResult(extended.Value.Ok
                    ? CapabilityResult.Success(new { setting = name, applied = true, message = extended.Value.Message }, sw.Elapsed)
                    : CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, extended.Value.Message, sw.Elapsed));
            }

            var applied = name switch
            {
                "darkmode" or "dark-mode" =>
                    SetDarkMode(enable is false ? 1 : enable is true ? 0 : Flip(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1)),
                "appsdarkmode" =>
                    SetDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                        "AppsUseLightTheme", enable is false ? 1 : enable is true ? 0 : Flip(
                            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1)),
                "showfileextensions" or "fileextensions" =>
                    SetDword(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                        "HideFileExt", enable is true ? 0 : enable is false ? 1 : Flip(
                            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", 1)),
                "showhiddenfiles" or "hiddenfiles" =>
                    SetDword(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                        "Hidden", enable is true ? 1 : enable is false ? 2 : Flip(
                            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden", 2)),
                _ => (bool?)null
            };

            sw.Stop();
            if (applied is null)
            {
                Logger.LogWarning("[CAP-SYS-004] Unsupported setting requested: {Setting}", args.Setting);
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                    $"Setting '{args.Setting}' is not supported. Supported: {SupportedSettings}.",
                    sw.Elapsed));
            }
            
            Logger.LogInformation("[CAP-SYS-004] Setting '{Setting}' toggled successfully", name);
            return Task.FromResult(CapabilityResult.Success(new { setting = name, applied = applied.Value }, sw.Elapsed));
        }
        catch (UnauthorizedAccessException ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-004] Access denied when modifying setting {Setting}", name);
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InsufficientPrivilege, 
                $"Registry access denied: {ex.Message}", sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-004] Failed to toggle setting {Setting}", name);
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unknown, 
                ex.Message, sw.Elapsed));
        }
    }

    private const string SupportedSettings =
        "darkmode, showfileextensions, showhiddenfiles, transparency, microphone, screentimeout, sleeptimeout, powermode";

    /// <summary>
    /// Settings beyond the registry toggles. Returns null for a setting it does not handle.
    /// </summary>
    private static (bool Ok, string Message)? ApplyExtendedSetting(string name, ToggleSystemSettingArgs args)
    {
        switch (name.Replace("-", "").Replace("_", "").Replace(" ", ""))
        {
            case "transparency" or "transparencyeffects":
            {
                const string personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
                var on = args.Enable ?? Flip(personalize, "EnableTransparency", 1) == 1;
                SetDword(personalize, "EnableTransparency", on ? 1 : 0);
                return (true, $"Transparency effects turned {(on ? "on" : "off")}.");
            }

            case "microphone" or "mic" or "micmute" or "microphonemute":
            {
                // enable=true: microphone on (unmuted); false: muted; null: toggle.
                using var enumerator = new MMDeviceEnumerator();
                if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                    && !enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
                    return (false, "No microphone was found.");
                var devices = new[] { Role.Console, Role.Communications }
                    .Where(role => enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, role))
                    .Select(role => enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role))
                    .GroupBy(d => d.ID).Select(g => g.First()).ToList();
                var mute = args.Enable is bool en ? !en : !devices[0].AudioEndpointVolume.Mute;
                foreach (var device in devices)
                {
                    device.AudioEndpointVolume.Mute = mute;
                    device.Dispose();
                }
                return (true, mute ? "Microphone muted." : "Microphone unmuted.");
            }

            case "screentimeout" or "displaytimeout" or "monitortimeout" or "sleeptimeout" or "standbytimeout":
            {
                var isScreen = !name.Contains("sleep") && !name.Contains("standby");
                // Minutes = 0 or enable=false means never.
                var minutes = args.Enable is false ? 0 : args.Minutes;
                if (minutes is null or < 0 or > 600)
                    return (false, "Give the timeout in minutes (0 = never), for example 10.");
                var what = isScreen ? "monitor-timeout" : "standby-timeout";
                foreach (var power in new[] { "ac", "dc" })
                    if (RunPowercfg($"/change {what}-{power} {minutes}") != 0)
                        return (false, "Windows did not accept the new timeout.");
                var subject = isScreen ? "The screen will turn off" : "The PC will sleep";
                return (true, minutes == 0
                    ? $"{(isScreen ? "The screen will no longer turn off" : "The PC will no longer sleep")} automatically."
                    : $"{subject} after {minutes} minute{(minutes == 1 ? "" : "s")} of inactivity.");
            }

            case "powermode" or "powerplan" or "performancemode":
            {
                var mode = (args.Mode ?? "").Trim().ToLowerInvariant();
                (Guid Id, string Label)? overlay =
                    mode.Contains("performance") || mode is "high" or "fast" ? (new Guid("ded574b5-45a0-4f42-8737-46345c09c238"), "Best performance")
                    : mode.Contains("balanced") || mode is "normal" or "default" ? (Guid.Empty, "Balanced")
                    : mode.Contains("efficien") || mode.Contains("saver") || mode.Contains("saving") || mode is "low" or "eco"
                        ? (new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), "Best power efficiency")
                    : null;
                if (overlay is null)
                    return (false, "Say which power mode: best performance, balanced or best power efficiency.");
                if (PowerSetActiveOverlayScheme(overlay.Value.Id) != 0
                    || PowerGetEffectiveOverlayScheme(out var effective) != 0 || effective != overlay.Value.Id)
                    return (false, $"Windows did not switch the power mode to {overlay.Value.Label}.");
                return (true, $"Power mode set to {overlay.Value.Label}.");
            }

            default:
                return null;
        }
    }

    private static int RunPowercfg(string arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "powercfg.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = System.Diagnostics.Process.Start(psi);
        if (process is null) return -1;
        if (!process.WaitForExit(5000)) { try { process.Kill(); } catch { } return -1; }
        return process.ExitCode;
    }

    [System.Runtime.InteropServices.DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

    [System.Runtime.InteropServices.DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlaySchemeGuid);

    private static bool SetDword(string subkey, string valueName, int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subkey, writable: true);
        key.SetValue(valueName, value, RegistryValueKind.DWord);
        NotifySettingChanged(subkey.Contains(@"\Explorer\") ? null : "ImmersiveColorSet");
        return true;
    }

    /// <summary>Windows "dark mode" covers apps and the system (taskbar, Start), as in Settings.</summary>
    private static bool SetDarkMode(int useLightTheme)
    {
        const string personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        using (var key = Registry.CurrentUser.CreateSubKey(personalize, writable: true))
        {
            key.SetValue("AppsUseLightTheme", useLightTheme, RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", useLightTheme, RegistryValueKind.DWord);
        }
        NotifySettingChanged("ImmersiveColorSet");
        return true;
    }

    /// <summary>Tells running windows to re-read the setting, so the change shows without a refresh.</summary>
    private static void NotifySettingChanged(string? area)
    {
        try
        {
            if (area is null)
                SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
            else
                SendMessageTimeout(new IntPtr(0xFFFF) /* HWND_BROADCAST */, 0x001A /* WM_SETTINGCHANGE */,
                    IntPtr.Zero, area, 0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _);
        }
        catch { /* best effort: the registry value is already written */ }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    private static int Flip(string subkey, string valueName, int defaultCurrent)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subkey, writable: false);
        var current = key?.GetValue(valueName) is int i ? i : defaultCurrent;
        // For HideFileExt/AppsUseLightTheme, 0/1 invert; for Hidden 1<->2
        if (valueName == "Hidden")
            return current == 1 ? 2 : 1;
        return current == 0 ? 1 : 0;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ToggleSystemSetting,
        Version = SemanticVersion.V1,
        DisplayName = "Toggle System Setting",
        Description = "Changes Windows settings. setting: darkmode | showfileextensions | showhiddenfiles | transparency | microphone (enable=false mutes) | screentimeout / sleeptimeout (minutes, 0 = never) | powermode (mode: best performance, balanced, best power efficiency). enable: true/false, omit to toggle.",
        CategoryCode = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "SYS.Settings",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Single registry write.",
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.ToggleSystemSetting,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record ToggleSystemSettingArgs
{
    public required string Setting { get; init; }
    public bool? Enable { get; init; }

    /// <summary>screentimeout / sleeptimeout: minutes of inactivity, 0 = never.</summary>
    public int? Minutes { get; init; }

    /// <summary>powermode: "best performance", "balanced" or "best power efficiency".</summary>
    public string? Mode { get; init; }
}
