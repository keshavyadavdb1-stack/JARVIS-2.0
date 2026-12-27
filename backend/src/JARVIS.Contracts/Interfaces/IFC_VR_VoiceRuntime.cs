using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-VR-01 — IVoiceActivation
/// Voice activation mode manager per Interface Spec §2.3.
/// Manages wake-word / push-to-talk / off modes and delegates to IWakeWordDetector.
/// ADR-004 Voice Runtime isolation.
/// </summary>
public interface IVoiceActivation
{
    /// <summary>Current activation state (mode, device availability, active status).</summary>
    VoiceActivationState State { get; }

    /// <summary>
    /// Sets the voice activation mode. Mode is applied within one audio buffer cycle.
    /// Per IFC-VR-01: requires microphone permission already granted (OS-level).
    /// </summary>
    /// <param name="mode">Desired activation mode (Off / WakeWord / PushToTalk).</param>
    /// <param name="sensitivityConfig">
    /// Optional sensitivity configuration for wake-word mode.
    /// Ignored for Off and PushToTalk modes. If null, uses previous setting or default.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Updated activation state after mode change.</returns>
    /// <exception cref="InvalidOperationException">
    /// If device is unavailable and attempting to activate (mode != Off).
    /// </exception>
    Task<VoiceActivationState> SetActivationModeAsync(
        VoiceActivationMode mode,
        VoiceSensitivityConfig? sensitivityConfig = null,
        CancellationToken ct = default);

    /// <summary>
    /// For push-to-talk mode: signals that user is holding the talk button.
    /// Returns a capture session that remains active until disposed or timeout.
    /// Only valid when CurrentMode == PushToTalk and DeviceState == Available.
    /// </summary>
    /// <param name="timeout">
    /// Maximum duration for push-to-talk session. If null, uses default (30 seconds).
    /// Session auto-closes after timeout or manual disposal.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Active speech capture session for the push-to-talk duration.</returns>
    /// <exception cref="InvalidOperationException">
    /// If CurrentMode != PushToTalk or device unavailable.
    /// </exception>
    Task<SpeechCaptureSession> BeginPushToTalkAsync(
        TimeSpan? timeout = null,
        CancellationToken ct = default);

    /// <summary>
    /// For wake-word mode: waits for wake word detection ("Hey JARVIS").
    /// Delegates to IWakeWordDetector.WaitForWakeAsync().
    /// Only valid when CurrentMode == WakeWord and DeviceState == Available.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Speech capture session opened by wake word detection.
    /// Completes when wake word is detected.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// If CurrentMode != WakeWord or device unavailable.
    /// </exception>
    Task<SpeechCaptureSession> WaitForActivationAsync(CancellationToken ct = default);

    /// <summary>
    /// Event raised when activation mode changes.
    /// Per IFC-VR-01 audit requirement: all mode changes must be logged.
    /// </summary>
    event EventHandler<VoiceActivationModeChangedEventArgs>? ActivationModeChanged;
}

/// <summary>
/// IFC-VR-02 — ISpeechToText
/// Streaming speech-to-text for an already-gated capture session.
/// ADR-031, Interface Spec §2.3.
///
/// HARD INVARIANT (THR-VOI-01): idle / pre-wake audio is NEVER persisted,
/// transmitted, or buffered beyond the in-memory VAD window required to
/// decide that a turn has started. This interface is only invoked after
/// wake-word or push-to-talk has opened a session.
/// </summary>
public interface ISpeechToText
{
    /// <summary>False when speech is recognized entirely on this PC.</summary>
    bool RequiresInternet => true;

    IAsyncEnumerable<SpeechTranscriptFragment> TranscribeAsync(
        SpeechCaptureSession session,
        CancellationToken ct = default);
}

/// <summary>
/// IFC-VR-03 — ITextToSpeech
/// Synthesizes spoken output. Never records microphone audio.
/// </summary>
public interface ITextToSpeech
{
    Task SpeakAsync(string text, VoicePersona? persona, CancellationToken ct = default);

    /// <summary>
    /// Speaks with a time limit on the speaking itself. Engines that serialise speech start
    /// the clock once it is this text's turn, so waiting behind another reply does not use
    /// up the limit (F27). The default applies the limit to the whole call.
    /// </summary>
    async Task SpeakAsync(string text, VoicePersona? persona, TimeSpan speakingLimit, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(speakingLimit);
        await SpeakAsync(text, persona, limit.Token);
    }

    Task CancelSpeechAsync(CancellationToken ct = default);
}

/// <summary>
/// IFC-VR-04 — IWakeWordDetector (internal to Voice Runtime, delegated by IFC-VR-01)
/// Local-only wake-word / VAD gate. The only Voice Runtime surface that
/// may observe the microphone while the product is idle.
///
/// HARD INVARIANT: this detector MUST NOT write audio to disk, to the
/// event bus, or to any network socket. A positive detection opens a
/// <see cref="SpeechCaptureSession"/> that IFC-VR-01 may then consume.
/// </summary>
public interface IWakeWordDetector
{
    /// <summary>True while the detector is armed. Never implies persistence.</summary>
    bool IsArmed { get; }

    /// <summary>Why wake-word detection can't run at all, or null when it can.</summary>
    string? UnavailableReason => null;

    /// <summary>
    /// Tells the detector what JARVIS is saying aloud (null once it stops), so it can listen
    /// for an interruption through JARVIS's own voice.
    /// </summary>
    void SetAssistantSpeech(string? text) { }

    Task ArmAsync(CancellationToken ct = default);

    Task DisarmAsync(CancellationToken ct = default);

    /// <summary>
    /// Completes when a wake event is observed. The returned session is
    /// ephemeral (in-memory only) and must be disposed after the turn.
    /// </summary>
    Task<SpeechCaptureSession> WaitForWakeAsync(CancellationToken ct = default);

    /// <summary>
    /// FIX-003 (REVIEW ITERATION 2): Get device identifier for STT coordination.
    /// Returns a device identifier string that can be used by STT services to
    /// attempt matching the same physical microphone device.
    /// May return null if device information is unavailable.
    /// ADR-031 § Pipeline Coordination: Ensures wake word and STT use same microphone.
    /// </summary>
    string? GetDeviceIdentifier();
}

/// <summary>
/// In-memory capture handle. Disposing MUST drop every audio buffer.
/// There is no persistence API on this type by design.
/// </summary>
public sealed class SpeechCaptureSession : IAsyncDisposable
{
    public SpeechCaptureSession(Guid sessionId, CorrelationId correlationId)
    {
        SessionId = sessionId;
        CorrelationId = correlationId;
    }

    public Guid SessionId { get; }
    public CorrelationId CorrelationId { get; }
    public bool IsDisposed { get; private set; }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

public sealed record SpeechTranscriptFragment
{
    public required string Text { get; init; }
    public required bool IsFinal { get; init; }
    public double? Confidence { get; init; }
    public SpeechRecognitionFailure? Failure { get; init; }
}

public enum SpeechRecognitionFailure
{
    NoSpeech,
    Unrecognized,
    MicrophoneUnavailable,
    ProviderUnavailable,
    WorkerUnavailable,
    TimedOut
}

public sealed record VoicePersona(string Id, string DisplayName);
