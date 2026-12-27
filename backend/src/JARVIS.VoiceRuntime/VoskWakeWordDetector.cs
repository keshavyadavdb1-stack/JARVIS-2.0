using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using Vosk;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.VoiceRuntime;

/// <summary>Processes default-microphone PCM locally with the small Vosk wake model.</summary>
public sealed class VoskWakeWordDetector : IWakeWordDetector, IDisposable
{
    private readonly ILogger<VoskWakeWordDetector> _logger;
    private readonly Func<double>? _wakeSensitivity;
    private Model? _model;
    private VoskRecognizer? _recognizer;
    // Knows only the wake phrases, so it finds them through JARVIS's own voice. It also
    // mishears ordinary talk as "jarvis", so it is used only while JARVIS is speaking.
    private VoskRecognizer? _interruptRecognizer;
    private const double InterruptConfidence = 0.8;
    private volatile string? _assistantSpeech;
    private string? _heardDuring;   // audio thread only: the speech the last buffer belonged to
    private WaveInEvent? _audioCapture;
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private TaskCompletionSource? _recordingStopped;
    private volatile bool _isArmed;
    private bool _sawFrames;
    private bool _sawSignal;
    private TaskCompletionSource<SpeechCaptureSession>? _wakeTcs;
    private readonly object _recognizerLock = new();
    private volatile bool _disposed;
    
    public bool IsArmed => _isArmed;
    public string? UnavailableReason { get; private set; }
    public string? SelectedDeviceName { get; private set; }
    public string? GetDeviceIdentifier() => SelectedDeviceName;
    
    // The normal decoder keeps its full vocabulary. This set also constrains the interruption decoder.
    private static readonly HashSet<string> WakeSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "hey jarvis",
        "okay jarvis",
        "hi jarvis",
        "yo jarvis",
        "utho jarvis",
        "jarvis",
    };
    
    public VoskWakeWordDetector(
        ILogger<VoskWakeWordDetector> logger,
        string? modelPath = null, Func<double>? wakeSensitivity = null)
    {
        _logger = logger;
        _wakeSensitivity = wakeSensitivity;
        
        try
        {
            // Vosk requires model directory (download once, reuse)
            // Priority: 1) Passed parameter, 2) Solution-relative path (for development), 3) BaseDirectory fallback
            if (string.IsNullOrEmpty(modelPath))
            {
                // Try solution-relative path first (works in development from bin/Debug/net10.0-windows)
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                _logger.LogDebug("[WakeWord] BaseDirectory: {BaseDir}", baseDir);
                
                var solutionRelative = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "models", "vosk", "vosk-model-small-en-us-0.15"));
                _logger.LogDebug("[WakeWord] Checking solution-relative path: {Path}", solutionRelative);
                
                if (Directory.Exists(solutionRelative))
                {
                    modelPath = solutionRelative;
                    _logger.LogInformation("[WakeWord] ✅ Found Vosk model at solution-relative path: {Path}", modelPath);
                }
                else
                {
                    // Fallback to BaseDirectory (for deployed scenarios)
                    modelPath = Path.Combine(baseDir, "models", "vosk", "vosk-model-small-en-us-0.15");
                    _logger.LogDebug("[WakeWord] Solution-relative not found, trying BaseDirectory: {Path}", modelPath);
                }
            }
            else
            {
                _logger.LogInformation("[WakeWord] Using configured Vosk model path: {Path}", modelPath);
            }
            
            if (!Directory.Exists(modelPath))
            {
                _logger.LogError(
                    "[WakeWord] Vosk model not found at: {Path}. " +
                    "Please run 'download-vosk-model.ps1' to download the model to csharp-rebuild/models/vosk/",
                    modelPath
                );
                throw new DirectoryNotFoundException($"Vosk model not found: {modelPath}");
            }
            
            // Load Vosk model (neural network weights, phoneme data, etc.)
            _logger.LogInformation("[WakeWord] Loading Vosk model from {Path}...", modelPath);
            _model = new Model(modelPath);
            
            // Create recognizer (16kHz sample rate, no grammar - just constrain by confidence)
            // Vosk will transcribe continuously, we filter for wake words in our code
            _recognizer = new VoskRecognizer(_model, 16000.0f);
            _recognizer.SetWords(true);
            _recognizer.SetPartialWords(true);

            _interruptRecognizer = new VoskRecognizer(_model, 16000.0f,
                JsonSerializer.Serialize(WakeSet.Append("[unk]")));
            _interruptRecognizer.SetWords(true);
            _interruptRecognizer.SetPartialWords(true);
            
            _logger.LogInformation(
                "[WakeWord] Vosk recognizer loaded: {Count} wake phrases to detect",
                WakeSet.Count
            );
            
            SelectedDeviceName = "Windows Default Recording Device";
            
            _logger.LogInformation(
                "[WakeWord] Initialized — Vosk engine, {N} wake phrases",
                WakeSet.Count
            );
        }
        catch (Exception ex)
        {
            // Typing and the mic button work without a wake word, so JARVIS must still start.
            _logger.LogError(ex, "[WakeWord] Vosk initialization failed; wake word is off");
            _interruptRecognizer?.Dispose();
            _recognizer?.Dispose();
            _model?.Dispose();
            _interruptRecognizer = _recognizer = null;
            _model = null;
            UnavailableReason = ex is DirectoryNotFoundException
                ? "Wake word is off: the voice model is missing. Run backend\\download-vosk-model.ps1, then restart JARVIS."
                : "Wake word is off: the voice model could not be loaded. Delete it, run backend\\download-vosk-model.ps1, then restart JARVIS.";
        }
    }
    
    public async Task ArmAsync(CancellationToken ct = default)
    {
        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || IsArmed || _recognizer is null) return;
            if (_recordingStopped is { } previous)
                await previous.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            ReleaseCapture();

            // Construct on a worker so NAudio never posts its stop event to WPF.
            var capture = await Task.Run(() => new WaveInEvent
            {
                DeviceNumber = -1,
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 50
            }, ct).ConfigureAwait(false);
            capture.DataAvailable += OnAudioDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            _audioCapture = capture;
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _recordingStopped = stopped;
            _sawFrames = _sawSignal = false;
            _isArmed = true;
            try
            {
                capture.StartRecording();
                _logger.LogInformation("[WakeWord] Armed on the Windows default input (16000 Hz, mono PCM16)");
            }
            catch
            {
                _isArmed = false;
                stopped.TrySetResult();
                ReleaseCapture();
                throw;
            }
        }
        finally
        {
            _captureGate.Release();
        }
    }

    public async Task DisarmAsync(CancellationToken ct = default)
    {
        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_audioCapture is null || _recordingStopped is not { } stopped) return;
            if (IsArmed) _audioCapture.StopRecording();
            try
            {
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("[WakeWord] Microphone did not confirm stop within 2 seconds");
                _isArmed = false;
                stopped.TrySetResult();
            }
            ReleaseCapture();
            lock (_recognizerLock)
            {
                _recognizer?.Reset();
                _interruptRecognizer?.Reset();
            }
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private void ReleaseCapture()
    {
        if (_audioCapture is not { } capture) return;
        _audioCapture = null;
        capture.DataAvailable -= OnAudioDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        // RecordingStopped means recording ended; Dispose closes the WinMM handle.
        capture.Dispose();
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs args)
    {
        _isArmed = false;
        _recordingStopped?.TrySetResult();
        if (args.Exception is not null)
            _logger.LogWarning(args.Exception, "[WakeWord] Microphone capture stopped unexpectedly");
    }

    public async Task<SpeechCaptureSession> WaitForWakeAsync(CancellationToken ct = default)
    {
        if (_recognizer is null)
            throw new InvalidOperationException(UnavailableReason ?? "Vosk not initialized");

        var wake = new TaskCompletionSource<SpeechCaptureSession>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _wakeTcs = wake;
        try
        {
            await ArmAsync(ct).ConfigureAwait(false);
            var stopped = _recordingStopped?.Task ?? Task.CompletedTask;
            var completed = await Task.WhenAny(wake.Task, stopped).WaitAsync(ct).ConfigureAwait(false);
            if (completed == wake.Task) return await wake.Task.ConfigureAwait(false);
            throw new InvalidOperationException("Wake-word microphone stopped before detection.");
        }
        finally
        {
            _wakeTcs = null;
            if (ct.IsCancellationRequested) await DisarmAsync().ConfigureAwait(false);
        }
    }

    private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_disposed) return;
        if (!_sawFrames && e.BytesRecorded > 0)
        {
            _sawFrames = true;
            _logger.LogInformation("[WakeWord] First microphone PCM frame received");
        }
        if (!_sawSignal)
        {
            for (var index = 0; index + 1 < e.BytesRecorded; index += 2)
            {
                if (e.Buffer[index] == 0 && e.Buffer[index + 1] == 0) continue;
                _sawSignal = true;
                _logger.LogInformation("[WakeWord] First nonzero microphone PCM received");
                break;
            }
        }

        if (_wakeTcs is not { } wake || wake.Task.IsCompleted)
            return;

        try
        {
            if (HearsWakeWord(e.Buffer, e.BytesRecorded))
                wake.TrySetResult(new SpeechCaptureSession(Guid.NewGuid(), CorrelationId.New()));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[WakeWord] Audio processing error");
        }
    }

    public void SetAssistantSpeech(string? text)
    {
        if (_disposed || _recognizer is null) return;
        _assistantSpeech = text;
        _logger.LogInformation(text is null
            ? "[WakeWord] JARVIS stopped speaking"
            : "[WakeWord] JARVIS started speaking; listening for an interruption");
    }

    /// <summary>Feeds 16 kHz mono PCM16 to the recognizers. True when the wake word was heard.</summary>
    internal bool HearsWakeWord(byte[] buffer, int count)
    {
        lock (_recognizerLock)
        {
            if (_disposed || _recognizer is null || _interruptRecognizer is null) return false;

            var speech = _assistantSpeech;
            if (!ReferenceEquals(speech, _heardDuring))
            {
                _interruptRecognizer.Reset();
                // Don't let JARVIS saying its own name count once it has stopped.
                if (SaysWakeWord(_heardDuring)) _recognizer.Reset();
                _heardDuring = speech;
            }

            var heard = Feed(_recognizer, buffer, count, _wakeSensitivity?.Invoke() ?? 0.5);
            if (speech is not null)
                heard |= Feed(_interruptRecognizer, buffer, count, InterruptConfidence);

            // When the reply itself contains "Jarvis", its own voice can't be told from the user's.
            return heard && !SaysWakeWord(speech);
        }
    }

    private static bool SaysWakeWord(string? text) =>
        text?.Contains("jarvis", StringComparison.OrdinalIgnoreCase) == true;

    private bool Feed(VoskRecognizer recognizer, byte[] buffer, int count, double threshold)
    {
        var isFinal = recognizer.AcceptWaveform(buffer, count);
        return IsWakeResult(isFinal ? recognizer.Result() : recognizer.PartialResult(), isFinal, threshold);
    }

    internal static bool MeetsWakeConfidence(JsonElement root, bool isFinal, double threshold)
    {
        if (!root.TryGetProperty(isFinal ? "result" : "partial_result", out var words) ||
            words.ValueKind != JsonValueKind.Array)
            return threshold <= 0.5;

        // Judge the wake word itself: an unclear word elsewhere in the same stretch of
        // audio (JARVIS talking, background chatter) says nothing about it.
        static bool IsJarvis(JsonElement word) => word.ValueKind == JsonValueKind.Object &&
            word.TryGetProperty("word", out var name) && name.ValueKind == JsonValueKind.String &&
            name.GetString() == "jarvis";
        var heard = words.EnumerateArray().ToList();
        if (heard.Any(IsJarvis))
            return heard.Any(word => IsJarvis(word) && word.TryGetProperty("conf", out var value) &&
                value.ValueKind == JsonValueKind.Number && value.GetDouble() >= threshold);

        var found = false;
        foreach (var word in heard)
        {
            if (word.ValueKind != JsonValueKind.Object || !word.TryGetProperty("conf", out var value) ||
                value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var confidence))
                continue;
            if (confidence < threshold) return false;
            found = true;
        }
        return found || threshold <= 0.5;
    }

    internal static bool ContainsWakeWord(string? text) =>
        text?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("jarvis", StringComparer.OrdinalIgnoreCase) == true;

    private bool IsWakeResult(string resultJson, bool isFinal, double threshold)
    {
        using var doc = JsonDocument.Parse(resultJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty(isFinal ? "text" : "partial", out var text) ||
            !ContainsWakeWord(text.GetString()) || !MeetsWakeConfidence(root, isFinal, threshold))
            return false;

        _logger.LogInformation("[WakeWord] Wake word detected ({ResultType})", isFinal ? "final" : "partial");
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            DisarmAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException)
        {
            _logger.LogWarning(ex, "[WakeWord] Microphone stop was incomplete during shutdown");
        }
        lock (_recognizerLock)
        {
            _interruptRecognizer?.Dispose();
            _recognizer?.Dispose();
            _model?.Dispose();
            _interruptRecognizer = _recognizer = null;
            _model = null;
        }
    }
}
