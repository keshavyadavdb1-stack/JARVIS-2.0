using System.Reflection;
using System.Text.Json;
using JARVIS.VoiceRuntime;
using Xunit;

namespace JARVIS.VoiceRuntime.Tests;

public sealed class VoicePreferenceApplicationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStricterWakeThresholdRejectsTheSameRecognition(bool final)
    {
        using var result = JsonDocument.Parse(final
            ? "{\"result\":[{\"conf\":0.62}]}"
            : "{\"partial_result\":[{\"conf\":0.62}]}");
        var method = typeof(VoskWakeWordDetector).GetMethod("MeetsWakeConfidence",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(true, method.Invoke(null, [result.RootElement, final, 0.4]));
        Assert.Equal(false, method.Invoke(null, [result.RootElement, final, 0.8]));
    }

    [Fact]
    public void RuntimePreferenceUpdatesDoNotOverwriteTheOtherSetting()
    {
        var directory = Directory.CreateTempSubdirectory("jarvis-voice-preferences-").FullName;
        try
        {
            var path = Path.Combine(directory, "voice-settings.json");
            var store = new VoiceSettingsStore(path);
            store.Update(settings => settings with { Persona = "Microsoft Zira Desktop" });
            store.Update(settings => settings with { WakeWordSensitivity = 0.75 });

            Assert.Equal(0.75, store.Current.WakeWordSensitivity);
            Assert.Equal("Microsoft Zira Desktop", store.Current.Persona);
            store.Update(settings => settings with { SpeechLanguage = "hi-IN" });
            var reloaded = new VoiceSettingsStore(path).Load();
            Assert.Equal(store.Current, reloaded);
            Assert.Equal("hi-IN", reloaded.SpeechLanguage);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
