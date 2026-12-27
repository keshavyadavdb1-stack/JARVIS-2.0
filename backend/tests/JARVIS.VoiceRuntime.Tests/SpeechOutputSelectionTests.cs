using JARVIS.Contracts.Interfaces;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>Choosing offline (Vosk) recognition must not silence speech output.</summary>
public sealed class SpeechOutputSelectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpeechOutput_IsWindowsTts_WhicheverRecognizerIsChosen(bool usePythonWorkers)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddVoiceRuntime(new VoiceRuntimeConfiguration { UsePythonWorkers = usePythonWorkers });
        // No Vosk model on the test machine: stand in for the detector the TTS mutes around.
        services.AddSingleton(new Moq.Mock<IWakeWordDetector>().Object);

        using var provider = services.BuildServiceProvider();

        Assert.IsType<WindowsTtsVoiceRuntime>(provider.GetRequiredService<ITextToSpeech>());
    }
}
