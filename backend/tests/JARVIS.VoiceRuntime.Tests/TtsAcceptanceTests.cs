using System.IO;
using System.Reflection;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using JARVIS.Contracts.Interfaces;
using JARVIS.VoiceRuntime;
using Xunit;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>
/// Objective acceptance checks for speech output. Output is redirected to an in-memory
/// stream (the same per-stream mechanism used by the synthesizer) so no sound plays.
/// </summary>
public sealed class TtsAcceptanceTests
{
    [Fact]
    public void SelectedVoice_IsMaleEnglishWhenAvailable()
    {
        using var tts = new WindowsTtsVoiceRuntime();
        var synth = Synthesizer(tts);
        var selected = synth.Voice;
        Assert.StartsWith("en", selected.Culture.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase);

        using var probe = new SpeechSynthesizer();
        var hasMaleEnglish = probe.GetInstalledVoices().Any(v =>
            v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en" &&
            v.VoiceInfo.Gender == VoiceGender.Male);
        if (hasMaleEnglish)
            Assert.Equal(VoiceGender.Male, selected.Gender);
    }

    [Fact]
    public async Task SpokenContent_IsPassedOnceToWakeDetectorAndProducesAudio()
    {
        var detector = new SpeechObserver();
        using var runtime = new WindowsTtsVoiceRuntime(detector);
        var stream = RedirectToStream(runtime);
        await runtime.SpeakAsync("**CPU usage** is 12%.\nThe current time is 10:30.", null);

        Assert.True(stream.Length > 32000, $"Expected audible PCM, got {stream.Length} bytes");
        var announcements = detector.Announcements.ToArray();
        Assert.Equal(2, announcements.Length);
        Assert.NotNull(announcements[0]);
        Assert.Contains("CPU usage", announcements[0]);
        Assert.Contains("12 percent", announcements[0]);
        Assert.Contains("10 30", announcements[0]);
        Assert.Null(announcements[1]);
    }

    [Fact]
    public async Task LongResponse_SpeaksInOrderAndReleasesLock()
    {
        if (Environment.GetEnvironmentVariable("JARVIS_ACCEPTANCE_AUDIO_DIR") is not { Length: > 0 } dir)
            return;
        using var tts = new WindowsTtsVoiceRuntime();
        var stream = RedirectToStream(tts);
        const string text = "The first sentence is ready. The second sentence reports memory. " +
                            "The third sentence reports battery. The fourth sentence is the end.";
        await tts.SpeakAsync(text, null);
        Assert.True(await tts.SpeakLockForTests.WaitAsync(TimeSpan.FromSeconds(1)));
        tts.SpeakLockForTests.Release();
        Directory.CreateDirectory(dir);
        WriteWav(Path.Combine(dir, "tts_long_response.wav"), stream.ToArray());
    }

    [Fact]
    public async Task HindiAndHinglishText_DoesNotThrowAndReleasesLock()
    {
        using var tts = new WindowsTtsVoiceRuntime();
        _ = RedirectToStream(tts);
        await tts.SpeakAsync("अभी कितने बजे हैं?", null).WaitAsync(TimeSpan.FromSeconds(30));
        await tts.SpeakAsync("Calculator open karo.", null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(await tts.SpeakLockForTests.WaitAsync(TimeSpan.FromSeconds(1)));
        tts.SpeakLockForTests.Release();
    }

    [Fact]
    public async Task CancellationBeforeSpeech_ThrowsAndNextSpeechWorks()
    {
        using var tts = new WindowsTtsVoiceRuntime();
        _ = RedirectToStream(tts);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tts.SpeakAsync("never mind", null, cts.Token));
        await tts.SpeakAsync("Ready.", null).WaitAsync(TimeSpan.FromSeconds(30));
        await tts.CancelSpeechAsync();
        Assert.True(await tts.SpeakLockForTests.WaitAsync(TimeSpan.FromSeconds(1)));
        tts.SpeakLockForTests.Release();
    }

    [Fact]
    public async Task DisposedRuntime_RejectsSpeech()
    {
        var tts = new WindowsTtsVoiceRuntime();
        _ = RedirectToStream(tts);
        tts.Dispose();
        tts.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => tts.SpeakAsync("hello", null));
    }

    private static SpeechSynthesizer Synthesizer(WindowsTtsVoiceRuntime tts)
    {
        var field = typeof(WindowsTtsVoiceRuntime).GetField("_synthesizer", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_synthesizer field not found");
        return (SpeechSynthesizer)field.GetValue(tts)!;
    }

    private static MemoryStream RedirectToStream(WindowsTtsVoiceRuntime tts)
    {
        var stream = new MemoryStream();
        Synthesizer(tts).SetOutputToAudioStream(stream,
            new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        return stream;
    }

    private static void WriteWav(string path, byte[] pcm)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8); writer.Write(36 + pcm.Length);
        writer.Write("WAVE"u8); writer.Write("fmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(16000); writer.Write(16000 * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(pcm.Length); writer.Write(pcm);
    }

    private sealed class SpeechObserver : IWakeWordDetector
    {
        public List<string?> Announcements { get; } = new();
        public bool IsArmed => true;
        public string? UnavailableReason => null;
        public Task ArmAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisarmAsync(CancellationToken ct = default) => Task.CompletedTask;
        public async Task<SpeechCaptureSession> WaitForWakeAsync(CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
        public string? GetDeviceIdentifier() => null;
        public void SetAssistantSpeech(string? text) => Announcements.Add(text);
    }
}
