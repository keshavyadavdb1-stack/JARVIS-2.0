using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using Vosk;

namespace JARVIS.VoiceRuntime;

/// <summary>
/// ADR-031: offline speech-to-text with the same Vosk engine and model as the wake word.
/// Audio stays in memory on this PC (THR-VOI-01).
/// </summary>
public sealed class VoskSttVoiceRuntime : ISpeechToText, IDisposable
{
    private const int SampleRate = 16000;
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PhraseLimit = TimeSpan.FromSeconds(12);

    private readonly ILogger<VoskSttVoiceRuntime> _logger;
    private readonly string? _modelPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Model? _model;
    private bool _disposed;

    public VoskSttVoiceRuntime(ILogger<VoskSttVoiceRuntime> logger, string? modelPath)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _modelPath = modelPath;
    }

    public bool RequiresInternet => false;

    public async IAsyncEnumerable<SpeechTranscriptFragment> TranscribeAsync(
        SpeechCaptureSession session,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (session.IsDisposed) yield break;

        SpeechTranscriptFragment result;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            result = await ListenAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "[STT] Offline recognition failed");
            result = Nothing;
        }
        finally
        {
            _gate.Release();
        }
        yield return result;
    }

    private static SpeechTranscriptFragment Nothing => new() { Text = string.Empty, IsFinal = true, Confidence = 0 };

    private async Task<SpeechTranscriptFragment> ListenAsync(CancellationToken ct)
    {
        var audio = Channel.CreateUnbounded<byte[]>();
        // Created on a worker so NAudio never posts its events to the WPF thread. Loading the
        // model first means nothing said while it loads is lost.
        using var capture = await Task.Run(() =>
        {
            LoadModel();
            return new WaveInEvent { DeviceNumber = -1, WaveFormat = new WaveFormat(SampleRate, 16, 1), BufferMilliseconds = 50 };
        }, ct).ConfigureAwait(false);
        capture.DataAvailable += (_, e) => audio.Writer.TryWrite(e.Buffer[..e.BytesRecorded]);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.RecordingStopped += (_, e) =>
        {
            audio.Writer.TryComplete(e.Exception);
            stopped.TrySetResult();
        };
        capture.StartRecording();
        _logger.LogInformation("[STT] Listening (offline)");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SilenceLimit + PhraseLimit + TimeSpan.FromSeconds(2));
        try
        {
            return await RecognizeAsync(audio.Reader.ReadAllAsync(deadline.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Nothing with { Failure = SpeechRecognitionFailure.TimedOut };
        }
        finally
        {
            capture.StopRecording();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }

    /// <summary>First phrase in 16 kHz mono PCM16 audio; empty when nobody speaks.</summary>
    internal async Task<SpeechTranscriptFragment> RecognizeAsync(IAsyncEnumerable<byte[]> audio)
    {
        using var recognizer = new VoskRecognizer(LoadModel(), SampleRate);
        recognizer.SetWords(true);

        // Measured in audio, not wall-clock time.
        long total = 0, phraseStart = -1;
        static TimeSpan Length(long bytes) => TimeSpan.FromSeconds(bytes / (SampleRate * 2.0));

        await foreach (var buffer in audio.ConfigureAwait(false))
        {
            total += buffer.Length;
            if (recognizer.AcceptWaveform(buffer, buffer.Length))
            {
                if (Read(recognizer.Result()) is { Text.Length: > 0 } phrase) return Report(phrase);
                phraseStart = -1; // that was only silence or noise
            }
            else if (phraseStart < 0)
            {
                if (HasPartial(recognizer.PartialResult())) phraseStart = total;
                else if (Length(total) >= SilenceLimit) break;
            }
            else if (Length(total - phraseStart) >= PhraseLimit) break;
        }
        return Report(Read(recognizer.FinalResult()));
    }

    private SpeechTranscriptFragment Report(SpeechTranscriptFragment phrase)
    {
        if (phrase.Text.Length == 0) _logger.LogWarning("[STT] Nothing recognized (offline)");
        else _logger.LogInformation("[STT] Recognized offline: '{Text}' (conf={Conf:P0})", phrase.Text, phrase.Confidence);
        return phrase;
    }

    private static bool HasPartial(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("partial", out var text) && !string.IsNullOrWhiteSpace(text.GetString());
    }

    private static SpeechTranscriptFragment Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var text = doc.RootElement.TryGetProperty("text", out var value) ? value.GetString()?.Trim() ?? "" : "";
        // The small model often reports a lone "the" or "huh" for background noise.
        if (text is "the" or "huh" or "") return Nothing;
        var confidence = doc.RootElement.TryGetProperty("result", out var words) && words.GetArrayLength() > 0
            ? words.EnumerateArray().Average(w => w.GetProperty("conf").GetDouble())
            : 0.5;
        return new SpeechTranscriptFragment { Text = text, IsFinal = true, Confidence = confidence };
    }

    private Model LoadModel()
    {
        if (_model is not null) return _model;
        if (!VoskModelFolder.IsValid(_modelPath))
            throw new DirectoryNotFoundException($"Vosk model not found: {_modelPath}");
        return _model = new Model(_modelPath!);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _model?.Dispose();
        _gate.Dispose();
    }
}

/// <summary>Recognises an unpacked Vosk model folder.</summary>
public static class VoskModelFolder
{
    public static bool IsValid(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(Path.Combine(path, "am")) && Directory.Exists(Path.Combine(path, "conf"));
}
