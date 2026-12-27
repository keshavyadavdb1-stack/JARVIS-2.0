using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.VoiceRuntime.Tests;

public sealed class OfflineSpeechRecognitionTests
{
    // Needs the downloaded model and an English Windows voice; without them it does nothing.
    [Fact]
    public async Task SpokenCommand_IsRecognizedOnThisPc_AndSilenceIsNot()
    {
        if (FindModel() is not { } model) return;
        using var synth = new SpeechSynthesizer();
        var voice = synth.GetInstalledVoices().FirstOrDefault(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en");
        if (voice is null) return;
        synth.SelectVoice(voice.VoiceInfo.Name);
        using var stream = new MemoryStream();
        synth.SetOutputToAudioStream(stream, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        synth.Speak("what time is it");

        using var stt = new VoskSttVoiceRuntime(NullLogger<VoskSttVoiceRuntime>.Instance, model);
        var heard = await stt.RecognizeAsync(Buffers([.. new byte[32000], .. stream.ToArray(), .. new byte[64000]]));
        var silence = await stt.RecognizeAsync(Buffers(new byte[16000 * 2 * 12]));

        Assert.False(stt.RequiresInternet);
        Assert.Equal("what time is it", heard.Text);
        Assert.True(heard.Confidence > 0.5);
        Assert.Equal("", silence.Text);
    }

    [Fact]
    public void ModelFolder_MustLookLikeAModel()
    {
        Assert.False(VoskModelFolder.IsValid(null));
        Assert.False(VoskModelFolder.IsValid(Path.GetTempPath()));
    }

    private static async IAsyncEnumerable<byte[]> Buffers(byte[] audio)
    {
        for (var i = 0; i + 1600 <= audio.Length; i += 1600) yield return audio[i..(i + 1600)];
        await Task.CompletedTask;
    }

    private static string? FindModel()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Path.Combine(dir.FullName, "models", "vosk", "vosk-model-small-en-us-0.15") is var path && VoskModelFolder.IsValid(path))
                return path;
        return null;
    }
}
