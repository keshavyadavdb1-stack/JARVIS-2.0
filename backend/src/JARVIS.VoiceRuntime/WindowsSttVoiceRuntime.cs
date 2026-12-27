using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.VoiceRuntime;

/// <summary>Online Google speech recognition through the existing local Python IPC worker.</summary>
public sealed class WindowsSttVoiceRuntime : ISpeechToText, IDisposable
{
    private const string PipeName = "jarvis_stt_v1";
    private const int PipeConnectionTimeoutMs = 5000;
    private static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web);

    private readonly ILogger<WindowsSttVoiceRuntime> _logger;
    private readonly IEventBus? _eventBus;
    private readonly IWakeWordDetector? _wakeWordDetector;
    private readonly Func<string?>? _speechLanguage;
    private readonly string _pipeName;
    private readonly TimeSpan _requestTimeout;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Action? _ensureWorker;

    public WindowsSttVoiceRuntime(ILogger<WindowsSttVoiceRuntime> logger, IEventBus? eventBus = null,
        IWakeWordDetector? wakeWordDetector = null, Func<string?>? speechLanguage = null,
        Action? ensureWorker = null)
        : this(logger, eventBus, wakeWordDetector, speechLanguage, PipeName, TimeSpan.FromSeconds(36), ensureWorker) { }

    internal WindowsSttVoiceRuntime(ILogger<WindowsSttVoiceRuntime> logger, IEventBus? eventBus,
        IWakeWordDetector? wakeWordDetector, Func<string?>? speechLanguage, string pipeName, TimeSpan requestTimeout,
        Action? ensureWorker = null)
    {
        _logger = logger;
        _eventBus = eventBus;
        _wakeWordDetector = wakeWordDetector;
        _speechLanguage = speechLanguage;
        _pipeName = pipeName;
        _requestTimeout = requestTimeout;
        _ensureWorker = ensureWorker;
    }

    public async IAsyncEnumerable<SpeechTranscriptFragment> TranscribeAsync(
        SpeechCaptureSession session,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (session.IsDisposed) yield break;
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = active.Token;
        var configured = _speechLanguage?.Invoke();
        var language = VoiceSettings.IsSpeechLanguageSupported(configured) ? configured! : VoiceSettings.DefaultSpeechLanguage;

        await _lock.WaitAsync(token).ConfigureAwait(false);
        SpeechTranscriptFragment fragment;
        try
        {
            _ensureWorker?.Invoke();
            fragment = await RunPipeRequestAsync(language, token).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
        token.ThrowIfCancellationRequested();

        if (fragment.Failure is { } failure)
        {
            _logger.LogWarning("[STT] Recognition failed: {Failure}", failure);
            _eventBus?.Publish(new VoiceRecognitionFailedEvent
            {
                CorrelationId = session.CorrelationId, SessionId = session.SessionId, ErrorMessage = failure.ToString()
            });
        }
        else
        {
            _eventBus?.Publish(new VoiceRecognitionCompletedEvent
            {
                CorrelationId = session.CorrelationId, SessionId = session.SessionId,
                FinalTranscript = fragment.Text, Confidence = (float)(fragment.Confidence ?? 0),
                Language = language, Success = true
            });
        }
        yield return fragment;
    }

    private async Task<SpeechTranscriptFragment> RunPipeRequestAsync(string language, CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_requestTimeout);
        var token = deadline.Token;
        try
        {
            await pipe.ConnectAsync(PipeConnectionTimeoutMs, token).ConfigureAwait(false);
            var request = new { command = "transcribe", language, deviceName = _wakeWordDetector?.GetDeviceIdentifier() };
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"), token).ConfigureAwait(false);
            await pipe.FlushAsync(token).ConfigureAwait(false);

            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            var response = line is null ? null : JsonSerializer.Deserialize<SttResponse>(line, ResponseJson);
            return response switch
            {
                null => Failed(SpeechRecognitionFailure.WorkerUnavailable),
                { Success: true } when !string.IsNullOrWhiteSpace(response.Text) =>
                    new() { Text = response.Text.Trim(), IsFinal = true, Confidence = response.Confidence },
                { ErrorCode: "no_speech" } => Failed(SpeechRecognitionFailure.NoSpeech),
                { ErrorCode: "microphone" } => Failed(SpeechRecognitionFailure.MicrophoneUnavailable),
                { ErrorCode: "provider" } => Failed(SpeechRecognitionFailure.ProviderUnavailable),
                { ErrorCode: "timeout" } => Failed(SpeechRecognitionFailure.TimedOut),
                _ => Failed(SpeechRecognitionFailure.Unrecognized)
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(SpeechRecognitionFailure.TimedOut);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return Failed(SpeechRecognitionFailure.WorkerUnavailable);
        }
    }

    private static SpeechTranscriptFragment Failed(SpeechRecognitionFailure failure) =>
        new() { Text = string.Empty, IsFinal = true, Confidence = 0, Failure = failure };

    public void Dispose() => _shutdown.Cancel();

    private sealed record SttResponse(bool Success, string? Text, string? ErrorCode, double? Confidence);
}
