using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Runtime.InteropServices;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-APP-001 — ControlMediaPlayback
/// Controls system media playback (play/pause/stop/next/previous) using Windows media keys.
///
/// Risk: Low (trivially reversible).
/// Idempotent: yes.
///
/// Argument contract:
///   { "command": string }  — one of {Play, Pause, Stop, Next, Previous, TogglePlayPause}
/// </summary>
public sealed class ControlMediaPlaybackHandler : CapabilityHandlerBase<ControlMediaPlaybackArgs>
{
    // Windows API for sending keyboard input
    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const int KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const int KEYEVENTF_KEYUP = 0x0002;

    // Virtual-Key codes for media keys
    private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const byte VK_MEDIA_STOP = 0xB2;
    private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    private const byte VK_MEDIA_PREV_TRACK = 0xB1;

    public ControlMediaPlaybackHandler(ILogger<ControlMediaPlaybackHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(ControlMediaPlaybackArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (string.IsNullOrWhiteSpace(args.Command))
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "ControlMediaPlayback requires 'command' parameter.");
            }

            var command = args.Command.Trim();
            byte? virtualKey = command.ToLowerInvariant() switch
            {
                "play" => VK_MEDIA_PLAY_PAUSE,
                "pause" => VK_MEDIA_PLAY_PAUSE,
                "toggleplaypause" => VK_MEDIA_PLAY_PAUSE,
                "stop" => VK_MEDIA_STOP,
                "next" => VK_MEDIA_NEXT_TRACK,
                "previous" => VK_MEDIA_PREV_TRACK,
                _ => null
            };

            if (!virtualKey.HasValue)
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    $"Unknown media command: {command}. Valid commands: Play, Pause, Stop, Next, Previous, TogglePlayPause");
            }

            // Windows only has a play/pause TOGGLE key (APPCOMMAND play/pause are toggles too), so
            // "pause" while paused would start playback and "play" while playing would pause it.
            var lower = command.ToLowerInvariant();
            if (lower is "play" or "pause")
            {
                // Fast path: sound is coming out, so "pause" can safely press the toggle.
                var playing = IsOtherAudioPlaying(500);
                if (playing == true)
                {
                    if (lower == "play") return Done(command, "alreadyPlaying", sw);
                    PressKey(virtualKey.Value);
                    return Done(command, "executed", sw);
                }

                // No sound: a muted or silent tab may still be playing. Ask the Windows media
                // sessions, which play or pause exactly (no toggle).
                var session = await MediaSessionAsync(lower, ct);
                switch (session)
                {
                    case "paused" or "played":
                        return Done(command, "executed", sw);
                    case "alreadyplaying":
                        return Done(command, "alreadyPlaying", sw);
                    case "nothing" or "nosession" when lower == "pause":
                        return Done(command, "alreadyPaused", sw);
                    case null when lower == "pause" && playing == false:
                        return Done(command, "alreadyPaused", sw);
                }
                // "play" with no media session (players that do not register one, or a browser
                // that ended its session on "stop"): fall back to the media key.
            }

            PressKey(virtualKey.Value);

            // A play key that reaches no player does nothing: say so instead of claiming playback started.
            if (lower == "play" && IsOtherAudioPlaying(1500) == false)
            {
                Logger.LogInformation("[CAP-APP-001] Play sent but no audio started");
                return Done(command, "noPlayer", sw);
            }

            return Done(command, "executed", sw);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-APP-001] Failed to control media playback");
            return CapabilityResult.Failure(
                CapabilityFailureCause.DeviceUnavailable,
                $"Media control error: {ex.Message}", sw.Elapsed);
        }
    }

    private CapabilityResult Done(string command, string status, System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        Logger.LogInformation("[CAP-APP-001] Media command '{Command}': {Status}", command, status);
        return CapabilityResult.Success(new { command, status }, sw.Elapsed);
    }

    private static void PressKey(byte virtualKey)
    {
        keybd_event(virtualKey, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        keybd_event(virtualKey, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>
    /// Plays or pauses through the Windows media sessions (Windows.Media.Control).
    /// pause → "paused" | "nothing" (sessions, none playing) | "nosession";
    /// play  → "alreadyplaying" | "played" | "nothing" | "nosession"; null if they cannot be read.
    /// </summary>
    private async Task<string?> MediaSessionAsync(string action, CancellationToken ct)
    {
        var script = WindowsPowerShellScript.WinRtPrelude + "\n" + $$"""
            $null = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
            $mgr = Await ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager]::RequestAsync()) ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager])
            $sessions = @($mgr.GetSessions())
            if ($sessions.Count -eq 0) { 'RESULT|nosession'; exit }
            $playing = @($sessions | Where-Object { "$($_.GetPlaybackInfo().PlaybackStatus)" -eq 'Playing' })
            if ('{{action}}' -eq 'pause') {
                if ($playing.Count -eq 0) { 'RESULT|nothing'; exit }
                $ok = $false
                foreach ($s in $playing) { if (Await ($s.TryPauseAsync()) ([bool])) { $ok = $true } }
                if ($ok) { 'RESULT|paused' } else { 'RESULT|nothing' }
                exit
            }
            if ($playing.Count -gt 0) { 'RESULT|alreadyplaying'; exit }
            $target = $mgr.GetCurrentSession()
            if (-not $target) { $target = $sessions[0] }
            if (Await ($target.TryPlayAsync()) ([bool])) { 'RESULT|played' } else { 'RESULT|nothing' }
            """;
        try
        {
            var parts = await WindowsPowerShellScript.RunAsync(script, TimeSpan.FromSeconds(8), ct);
            return parts.Length >= 2 && parts[0] == "RESULT" ? parts[1] : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[CAP-APP-001] Media sessions unavailable");
            return null;
        }
    }

    /// <summary>
    /// True when an app other than JARVIS is producing sound on the default output device
    /// (peak meter sampled for <paramref name="sampleMs"/>, so short gaps in music do not count as paused);
    /// null when the audio device cannot be read (then the key is sent as before).
    /// </summary>
    private bool? IsOtherAudioPlaying(int sampleMs)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var ownPid = (uint)Environment.ProcessId;
            var until = DateTime.UtcNow.AddMilliseconds(sampleMs);
            while (true)
            {
                // Re-read the session list each pass: a player that starts may open a new stream.
                device.AudioSessionManager.RefreshSessions();
                var sessions = device.AudioSessionManager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    if (session.GetProcessID != ownPid
                        && session.State == AudioSessionState.AudioSessionStateActive
                        && session.AudioMeterInformation.MasterPeakValue > 0.0005f)
                        return true;
                }
                if (DateTime.UtcNow >= until) return false;
                Thread.Sleep(50);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[CAP-APP-001] Could not read audio sessions; sending the media key unchecked");
            return null;
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ControlMediaPlayback,
        Version          = SemanticVersion.V1,
        DisplayName      = "Control Media Playback",
        Description      = "Controls system media playback (play/pause/stop/next/previous)",
        CategoryCode     = "APP",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "APP.Control",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(12),  // play/pause: audio meter + media-session check
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Media key plus short audio-meter / media-session checks.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record ControlMediaPlaybackArgs
{
    /// <summary>Media command: Play, Pause, Stop, Next, Previous, or TogglePlayPause.</summary>
    public string Command { get; init; } = string.Empty;
}
