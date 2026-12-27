using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Common;

/// <summary>
/// Voice activation mode per IFC-VR-01 (Interface Spec §2.3).
/// Defines how voice input is triggered.
/// </summary>
public enum VoiceActivationMode
{
    /// <summary>Voice input completely disabled. No microphone access.</summary>
    Off = 0,

    /// <summary>Always-listening wake word detection ("Hey JARVIS").</summary>
    WakeWord = 1,

    /// <summary>Manual trigger only (button press to activate).</summary>
    PushToTalk = 2
}

/// <summary>
/// Voice device availability state per IFC-VR-01.
/// </summary>
public enum VoiceDeviceState
{
    /// <summary>Microphone available and ready.</summary>
    Available = 0,

    /// <summary>Microphone unavailable (disconnected, in use, or hardware failure).</summary>
    Unavailable = 1,

    /// <summary>Microphone access denied by OS or user.</summary>
    PermissionDenied = 2
}

/// <summary>
/// Voice sensitivity configuration per IFC-VR-01.
/// Controls wake word detection thresholds.
/// </summary>
public sealed record VoiceSensitivityConfig
{
    /// <summary>
    /// Confidence threshold for wake word detection (0.0 - 1.0).
    /// Lower values = more sensitive (more false positives).
    /// Higher values = less sensitive (may miss genuine wake words).
    /// Default: 0.55 (balanced).
    /// </summary>
    public required double ConfidenceThreshold { get; init; }

    /// <summary>
    /// Windows Speech Recognition CFG threshold (0-100).
    /// Platform-specific tuning parameter.
    /// Default: 55 (matched to ConfidenceThreshold * 100).
    /// </summary>
    public int? CfgThreshold { get; init; }

    /// <summary>Default balanced sensitivity configuration.</summary>
    public static VoiceSensitivityConfig Default => new()
    {
        ConfidenceThreshold = 0.55,
        CfgThreshold = 55
    };

    /// <summary>High sensitivity (more false positives, fewer misses).</summary>
    public static VoiceSensitivityConfig High => new()
    {
        ConfidenceThreshold = 0.30,
        CfgThreshold = 20
    };

    /// <summary>Low sensitivity (fewer false positives, may miss some wake words).</summary>
    public static VoiceSensitivityConfig Low => new()
    {
        ConfidenceThreshold = 0.75,
        CfgThreshold = 75
    };
}

/// <summary>
/// Current voice activation state (output of IFC-VR-01).
/// Immutable snapshot of activation manager state at query time.
/// </summary>
public sealed record VoiceActivationState
{
    /// <summary>Current activation mode.</summary>
    public required VoiceActivationMode CurrentMode { get; init; }

    /// <summary>Current device availability state.</summary>
    public required VoiceDeviceState DeviceState { get; init; }

    /// <summary>
    /// True if voice input is actively available (mode != Off AND device available).
    /// </summary>
    public required bool IsActive { get; init; }

    /// <summary>Timestamp of last mode change (null if never changed).</summary>
    public DateTime? LastModeChange { get; init; }

    /// <summary>Current sensitivity configuration (null if mode != WakeWord).</summary>
    public VoiceSensitivityConfig? CurrentSensitivity { get; init; }
}

/// <summary>
/// Event args for voice activation mode changes (IFC-VR-01 audit requirement).
/// </summary>
public sealed class VoiceActivationModeChangedEventArgs : EventArgs
{
    /// <summary>Mode before the change.</summary>
    public required VoiceActivationMode PreviousMode { get; init; }

    /// <summary>Mode after the change.</summary>
    public required VoiceActivationMode NewMode { get; init; }

    /// <summary>When the change occurred.</summary>
    public required DateTime Timestamp { get; init; }

    /// <summary>Optional reason for the mode change (e.g., "User request", "Device disconnected").</summary>
    public string? Reason { get; init; }
}
