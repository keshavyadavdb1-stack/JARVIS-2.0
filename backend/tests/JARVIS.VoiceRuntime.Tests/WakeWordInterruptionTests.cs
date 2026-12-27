using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text.Json;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>"Hey Jarvis" must be heard while JARVIS is talking, and a missing model must not stop startup.</summary>
public sealed class WakeWordInterruptionTests
{
    private const string Reply = "Its 6 05 AM on Saturday, December 12, 2026. The weather today is clear and mild.";

    [Fact]
    public async Task MissingModel_TurnsWakeWordOff_InsteadOfThrowing()
    {
        using var detector = new VoskWakeWordDetector(NullLogger<VoskWakeWordDetector>.Instance,
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        Assert.Contains("model is missing", detector.UnavailableReason);
        await detector.ArmAsync();
        Assert.False(detector.IsArmed);
        detector.SetAssistantSpeech("hello");
        Assert.False(detector.HearsWakeWord(new byte[1600], 1600));
        await Assert.ThrowsAsync<InvalidOperationException>(() => detector.WaitForWakeAsync());
    }

    [Theory]
    [InlineData(0.95, true)]
    [InlineData(0.30, false)]
    public void OnlyTheWakeWordsOwnConfidenceCounts(double confidence, bool accepted)
    {
        using var result = JsonDocument.Parse(
            $$"""{"result":[{"word":"it's","conf":0.2},{"word":"jarvis","conf":{{confidence.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]}""");

        Assert.Equal(accepted, VoskWakeWordDetector.MeetsWakeConfidence(result.RootElement, isFinal: true, 0.5));
    }

    [Theory]
    [InlineData("hey jarvis", true)]
    [InlineData("jarvis", true)]
    [InlineData("utho jarvis", true)]
    [InlineData("hey jar", false)]
    [InlineData("hey j", false)]
    [InlineData("jarvison", false)]
    [InlineData("hey", false)]
    public void WakeRequiresCompleteWord(string recognized, bool expected) =>
        Assert.Equal(expected, VoskWakeWordDetector.ContainsWakeWord(recognized));

    // These two need the downloaded model and an English Windows voice; without them they do nothing.
    [Fact]
    public void WakeWordOverJarvisSpeaking_IsHeard_AndJarvisAloneIsNot()
    {
        if (CreateDetector() is not { } detector) return;
        using (detector)
        {
            var reply = Say(Reply);
            detector.SetAssistantSpeech(Reply);
            Assert.False(Hears(detector, Mix(reply, null, 0.2)));

            detector.SetAssistantSpeech(null);
            detector.HearsWakeWord(new byte[1600], 1600);
            detector.SetAssistantSpeech(Reply + " ");
            Assert.True(Hears(detector, Mix(reply, Say("Hey Jarvis"), 0.2)));
        }
    }

    [Fact]
    public void JarvisSayingItsOwnName_DoesNotInterruptItself()
    {
        if (CreateDetector() is not { } detector) return;
        using (detector)
        {
            const string introduction = "Hello sir, I am Jarvis";
            detector.SetAssistantSpeech(introduction);
            Assert.False(Hears(detector, Mix(Say(introduction), null, 0.8)));
            detector.SetAssistantSpeech(null);
            Assert.False(Hears(detector, new byte[32000]));
        }
    }

    private static VoskWakeWordDetector? CreateDetector()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var model = Path.Combine(dir.FullName, "models", "vosk", "vosk-model-small-en-us-0.15");
            if (!Directory.Exists(model)) continue;
            using var synth = new SpeechSynthesizer();
            return synth.GetInstalledVoices().Any(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en")
                ? new VoskWakeWordDetector(NullLogger<VoskWakeWordDetector>.Instance, model) : null;
        }
        return null;
    }

    private static bool Hears(VoskWakeWordDetector detector, byte[] audio)
    {
        for (var i = 0; i + 1600 <= audio.Length; i += 1600)
            if (detector.HearsWakeWord(audio[i..(i + 1600)], 1600)) return true;
        return false;
    }

    private static short[] Say(string text)
    {
        using var synth = new SpeechSynthesizer();
        synth.SelectVoice(synth.GetInstalledVoices()
            .First(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en").VoiceInfo.Name);
        using var stream = new MemoryStream();
        synth.SetOutputToAudioStream(stream, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        synth.Speak(text);
        var bytes = stream.ToArray();
        var samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 2);
        return samples;
    }

    /// <summary>The reply as the microphone hears it, with the wake word two seconds in.</summary>
    private static byte[] Mix(short[] reply, short[]? wake, double replyLevel)
    {
        var mixed = new short[reply.Length + 16000];
        for (var i = 0; i < mixed.Length; i++)
        {
            var sample = i < reply.Length ? reply[i] * replyLevel : 0;
            var w = i - 32000;
            if (wake is not null && w >= 0 && w < wake.Length) sample += wake[w] * 0.6;
            mixed[i] = (short)Math.Clamp(sample, short.MinValue, short.MaxValue);
        }
        var bytes = new byte[mixed.Length * 2];
        Buffer.BlockCopy(mixed, 0, bytes, 0, bytes.Length);
        return bytes;
    }
}
