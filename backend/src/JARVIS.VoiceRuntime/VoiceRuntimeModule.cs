using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.VoiceRuntime;

public static class VoiceRuntimeModule
{
    public static IServiceCollection AddVoiceRuntime(
        this IServiceCollection services,
        VoiceRuntimeConfiguration? config = null)
    {
        config ??= VoiceRuntimeConfiguration.Default;

        // Wake word detector (always registered for voice activation)
        // Pass the VoskModelPath from config so it uses the same path as STT
        services.AddSingleton<VoskWakeWordDetector>(sp =>
            new VoskWakeWordDetector(
                sp.GetRequiredService<ILogger<VoskWakeWordDetector>>(),
                config.VoskModelPath,
                () => sp.GetService<VoiceSettingsStore>()?.Current.WakeWordSensitivity ?? 0.5));
        services.AddSingleton<IWakeWordDetector>(sp => sp.GetRequiredService<VoskWakeWordDetector>());

        // Choose STT implementation based on configuration
        if (config.UsePythonWorkers)
        {
            // Offline Vosk recognition, in process like the wake word (ADR-031)
            services.AddSingleton<VoskSttVoiceRuntime>(sp =>
                new VoskSttVoiceRuntime(
                    sp.GetRequiredService<ILogger<VoskSttVoiceRuntime>>(),
                    config.VoskModelPath));
            services.AddSingleton<ISpeechToText>(sp => sp.GetRequiredService<VoskSttVoiceRuntime>());
        }
        else
        {
            // Online Google speech through the existing Python worker
            services.AddSingleton<WindowsSttVoiceRuntime>(sp =>
                new WindowsSttVoiceRuntime(
                    sp.GetRequiredService<ILogger<WindowsSttVoiceRuntime>>(),
                    sp.GetService<IEventBus>(),
                    GetEnabledWakeDetector(sp),
                    () => sp.GetService<VoiceSettingsStore>()?.Current.SpeechLanguage,
                    () =>
                    {
                        sp.GetService<SttServiceLifecycleManager>()?.EnsureStarted();
                    }));
            services.AddSingleton<ISpeechToText>(sp => sp.GetRequiredService<WindowsSttVoiceRuntime>());
        }

        // Speech output is Windows TTS. The Piper worker never played its audio and the
        // design is online-first, so it was removed.
        services.AddSingleton<WindowsTtsVoiceRuntime>(sp =>
            new WindowsTtsVoiceRuntime(GetEnabledWakeDetector(sp),
                () => sp.GetService<VoiceSettingsStore>()?.Current.Persona));
        services.AddSingleton<ITextToSpeech>(sp => sp.GetRequiredService<WindowsTtsVoiceRuntime>());

        return services;
    }

    private static IWakeWordDetector? GetEnabledWakeDetector(IServiceProvider services) =>
        services.GetService<VoiceSettings>()?.UseWakeWord == false ? null : services.GetService<IWakeWordDetector>();
}

/// <summary>
/// Configuration for Voice Runtime module.
/// ADR-004: Allows switching between online and offline speech recognition.
/// </summary>
public sealed class VoiceRuntimeConfiguration
{
    /// <summary>
    /// Recognize speech offline with Vosk instead of online with Google. The name dates from
    /// when Vosk ran in a Python worker; it is kept because it is stored in voice-settings.json.
    /// </summary>
    public bool UsePythonWorkers { get; init; } = false;

    /// <summary>
    /// Path to Vosk model directory for STT.
    /// </summary>
    public string? VoskModelPath { get; init; }

    public static VoiceRuntimeConfiguration Default => new()
    {
        UsePythonWorkers = false,
        VoskModelPath = null
    };
}
