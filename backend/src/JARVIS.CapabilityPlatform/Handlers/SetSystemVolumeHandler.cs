using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-001 — SetSystemVolume
/// Sets or adjusts the Windows master audio volume using the Core Audio API (WASAPI).
///
/// Risk: Low (trivially reversible).
/// Idempotent: yes.
///
/// Argument contract:
///   { "level": int }          — set absolute level 0-100
///   { "delta": int }          — apply relative adjustment (-100 to +100)
///   { "mute": bool }          — set mute state
/// </summary>
public sealed class SetSystemVolumeHandler : CapabilityHandlerBase<SetSystemVolumeArgs>
{
    public SetSystemVolumeHandler(ILogger<SetSystemVolumeHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(SetSystemVolumeArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device     = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var endpoint         = device.AudioEndpointVolume;

            if (args.Mute.HasValue)
            {
                endpoint.Mute = args.Mute.Value;
                sw.Stop();
                Logger.LogInformation("[CAP-SYS-001] Mute set to {Mute}", args.Mute.Value);
                return Task.FromResult(CapabilityResult.Success(
                    new { mute = args.Mute.Value }, sw.Elapsed));
            }

            float currentPct = endpoint.MasterVolumeLevelScalar * 100f;
            float targetPct;

            if (args.Delta.HasValue)
            {
                targetPct = Math.Clamp(currentPct + args.Delta.Value, 0f, 100f);
            }
            else if (args.Level.HasValue)
            {
                targetPct = Math.Clamp(args.Level.Value, 0f, 100f);
            }
            else
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "SetSystemVolume requires 'level', 'delta', or 'mute'."));
            }

            endpoint.MasterVolumeLevelScalar = targetPct / 100f;
            sw.Stop();

            Logger.LogInformation("[CAP-SYS-001] Volume set to {Level}%", (int)targetPct);
            return Task.FromResult(CapabilityResult.Success(
                new { level = (int)targetPct }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-001] Failed to set system volume");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.DeviceUnavailable,
                $"Core Audio API error: {ex.Message}", sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.SetSystemVolume,
        Version          = SemanticVersion.V1,
        DisplayName      = "Set System Volume",
        Description      = "Sets or adjusts the Windows master audio volume.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Audio.Write",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(2),
        MaxTimeout       = TimeSpan.FromSeconds(5),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous Windows API — completes in <10ms.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record SetSystemVolumeArgs
{
    /// <summary>Absolute level 0-100. Mutually exclusive with Delta.</summary>
    [System.ComponentModel.DataAnnotations.Range(0f, 100f)]
    public float? Level { get; init; }

    /// <summary>Relative adjustment -100 to +100. Mutually exclusive with Level.</summary>
    [System.ComponentModel.DataAnnotations.Range(-100f, 100f)]
    public float? Delta { get; init; }

    /// <summary>Set mute state explicitly.</summary>
    public bool? Mute { get; init; }
}

