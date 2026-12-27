using System.Net.NetworkInformation;
using System.Text;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.ViewModels;
using Microsoft.Extensions.Logging;

namespace JARVIS.Shell.Services;

/// <summary>Coordinates wake and manual activation of one command microphone at a time.</summary>
public sealed class VoiceInputService : IDisposable
{
    private readonly OrbViewModel _vm;
    private readonly ISpeechToText? _stt;
    private readonly IWakeWordDetector? _wakeWord;
    private readonly ILogger<VoiceInputService>? _logger;
    private readonly object _captureLock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource? _manual;
    private bool _transcribing;
    private bool _disposed;

    public VoiceInputService(OrbViewModel vm, ISpeechToText? stt = null, IWakeWordDetector? wakeWord = null,
        ILogger<VoiceInputService>? logger = null)
    {
        _vm = vm;
        _stt = stt;
        _wakeWord = wakeWord;
        _logger = logger;
        vm.VoiceRecordingStartRequested += OnManualStart;
        vm.VoiceRecordingStopRequested += OnManualStop;
        _ = RunWakeLoopAsync(_shutdown.Token);
    }

    private async Task RunWakeLoopAsync(CancellationToken ct)
    {
        if (_wakeWord is null) return;
        if (_wakeWord.UnavailableReason is { } unavailable)
        {
            _logger?.LogWarning("{Reason}", unavailable);
            OnUi(() => _vm.StatusText = unavailable);
            return;
        }

        string? lastFailure = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Task<SpeechCaptureSession>? pending;
                // Initiate arming before manual capture can claim ownership and disarm it.
                lock (_captureLock)
                    pending = _transcribing ? null : _wakeWord.WaitForWakeAsync(ct);
                if (pending is null)
                {
                    await Task.Delay(150, ct);
                    continue;
                }

                await using var session = await pending;
                lock (_captureLock)
                {
                    if (_transcribing) continue;
                    _transcribing = true;
                }
                try
                {
                    lastFailure = null;
                    await _wakeWord.DisarmAsync(ct);
                    OnUi(() =>
                    {
                        if (_vm.IsTtsSpeaking) _vm.CancelTtsForBargeIn();
                        _vm.ActivateForWakeWord();
                    });
                    await TranscribeAsync(session, ct);
                }
                finally
                {
                    lock (_captureLock) _transcribing = false;
                }

                // Preserve the existing guard against immediately triggering another wake.
                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                lock (_captureLock)
                    if (_manual is not null) continue; // Manual capture deliberately stopped wake capture.

                var reason = MicrophoneAccess.BlockedReason() ?? ex.Message;
                if (reason != lastFailure)
                {
                    lastFailure = reason;
                    _logger?.LogWarning("Wake-word capture unavailable. {Reason}", reason);
                    OnUi(() => _vm.StatusText = reason);
                }
                try { await Task.Delay(3000, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }
    }

    private void OnManualStart(object? sender, EventArgs e) => _ = StartManualAsync();

    private void OnManualStop(object? sender, EventArgs e)
    {
        lock (_captureLock) _manual?.Cancel();
    }

    private async Task StartManualAsync()
    {
        CancellationTokenSource capture;
        lock (_captureLock)
        {
            if (_transcribing || _disposed) return;
            _transcribing = true;
            _manual = capture = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        }

        using (capture)
        {
            try
            {
                if (_wakeWord is not null) await _wakeWord.DisarmAsync(capture.Token);
                await using var session = new SpeechCaptureSession(Guid.NewGuid(), CorrelationId.New());
                await TranscribeAsync(session, capture.Token);
            }
            catch (OperationCanceledException) when (capture.IsCancellationRequested)
            {
                OnUi(() => _vm.OnTranscriptionComplete(string.Empty));
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Manual microphone handoff failed");
                Finish(string.Empty, MicrophoneAccess.BlockedReason() ?? "Microphone unavailable. Try again or type your command.");
            }
            finally
            {
                lock (_captureLock)
                {
                    _manual = null;
                    _transcribing = false;
                }
            }
        }
    }

    private async Task TranscribeAsync(SpeechCaptureSession session, CancellationToken ct)
    {
        if (_stt is null)
        {
            Finish(string.Empty, "Speech recognition is unavailable.");
            return;
        }
        if (_stt.RequiresInternet && !NetworkInterface.GetIsNetworkAvailable())
        {
            Finish(string.Empty, "Google speech recognition needs an internet connection. Type your command or choose Vosk in Voice Settings.");
            return;
        }

        try
        {
            var transcript = new StringBuilder();
            SpeechRecognitionFailure? failure = null;
            await foreach (var fragment in _stt.TranscribeAsync(session, ct))
            {
                if (!fragment.IsFinal) continue;
                if (!string.IsNullOrWhiteSpace(fragment.Text)) transcript.Append(fragment.Text).Append(' ');
                else failure = fragment.Failure;
            }

            ct.ThrowIfCancellationRequested();
            var text = transcript.ToString().Trim();
            _logger?.LogInformation("Voice capture completed: recognized={Recognized}, failure={Failure}",
                text.Length > 0, failure);
            Finish(text, text.Length == 0 ? FailureMessage(failure) : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            OnUi(() => _vm.OnTranscriptionComplete(string.Empty));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Voice capture failed");
            Finish(string.Empty, MicrophoneAccess.BlockedReason() ?? "Speech recognition failed. Try again or type your command.");
        }
        finally
        {
            OnUi(() => _vm.AudioLevel = 0);
        }
    }

    private static string FailureMessage(SpeechRecognitionFailure? failure) => failure switch
    {
        SpeechRecognitionFailure.NoSpeech => "No speech was detected. Try again or type your command.",
        SpeechRecognitionFailure.MicrophoneUnavailable => MicrophoneAccess.BlockedReason() ??
            "Microphone unavailable. Check the Windows default input device.",
        SpeechRecognitionFailure.ProviderUnavailable => "Google speech recognition is unavailable. Check your connection or type your command.",
        SpeechRecognitionFailure.WorkerUnavailable => "The speech recognition worker is unavailable. Try again or type your command.",
        SpeechRecognitionFailure.TimedOut => "Speech recognition timed out. Try again or type your command.",
        _ => "I didn't catch that. Please try again."
    };

    private void Finish(string text, string? error) => OnUi(() =>
    {
        if (error is not null) _vm.StatusText = "?? " + error;
        else if (_vm.StatusText.StartsWith("??", StringComparison.Ordinal)) _vm.StatusText = string.Empty;
        _vm.OnTranscriptionComplete(text);
    });

    private void OnUi(Action action)
    {
        if (_disposed) return;
        System.Windows.Application.Current?.Dispatcher.Invoke(action);
    }

    public void Dispose()
    {
        lock (_captureLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _vm.VoiceRecordingStartRequested -= OnManualStart;
        _vm.VoiceRecordingStopRequested -= OnManualStop;
        _shutdown.Cancel();
        _wakeWord?.DisarmAsync().GetAwaiter().GetResult();
        _shutdown.Dispose();
    }
}
