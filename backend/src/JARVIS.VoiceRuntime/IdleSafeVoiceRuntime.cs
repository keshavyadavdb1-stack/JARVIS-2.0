using System.Runtime.CompilerServices;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.VoiceRuntime;

/// <summary>
/// Phase 2 contract-compliant Voice Runtime stub.
/// ADR-031 / THR-VOI-01: this implementation never opens a microphone and
/// never persists audio. Wake waits until cancelled. TTS is a no-op.
/// Real capture lands only after the idle-audio invariant is tested first.
/// </summary>
public sealed class IdleSafeVoiceRuntime : ISpeechToText, ITextToSpeech, IWakeWordDetector
{
    public bool IsArmed { get; private set; }

    public async IAsyncEnumerable<SpeechTranscriptFragment> TranscribeAsync(
        SpeechCaptureSession session,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (session.IsDisposed)
            yield break;
        await Task.CompletedTask;
        yield break;
    }

    public Task SpeakAsync(string text, VoicePersona? persona, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task CancelSpeechAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task ArmAsync(CancellationToken ct = default)
    {
        IsArmed = true;
        return Task.CompletedTask;
    }

    public Task DisarmAsync(CancellationToken ct = default)
    {
        IsArmed = false;
        return Task.CompletedTask;
    }

    public async Task<SpeechCaptureSession> WaitForWakeAsync(CancellationToken ct = default)
    {
        // Never synthesizes a false wake; never captures audio.
        await Task.Delay(Timeout.Infinite, ct);
        throw new OperationCanceledException(ct);
    }

    /// <summary>
    /// FIX-003 (REVIEW ITERATION 2): Implement IWakeWordDetector.GetDeviceIdentifier()
    /// Stub implementation returns null since this runtime never opens a microphone.
    /// </summary>
    public string? GetDeviceIdentifier() => null;
}
