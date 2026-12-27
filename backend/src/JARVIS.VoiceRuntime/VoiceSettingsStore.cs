using System.Text.Json;

namespace JARVIS.VoiceRuntime;

public sealed record VoiceSettings
{
    public const string DefaultSpeechLanguage = "en-US";
    public static bool IsSpeechLanguageSupported(string? language) => language is "en-US" or "en-IN" or "hi-IN";

    public string? Persona { get; init; }
    public string SpeechLanguage { get; init; } = DefaultSpeechLanguage;
    public bool UsePythonWorkers { get; init; }
    public bool UseWakeWord { get; init; } = true;
    public double WakeWordSensitivity { get; init; } = 0.5;
    public string? VoskModelPath { get; init; }
}

/// <summary>Local Shell preferences, separate from the capability-writable configuration overlay.</summary>
public sealed class VoiceSettingsStore(string path)
{
    private readonly Lock _gate = new();
    private VoiceSettings _current = new();
    public VoiceSettings Current => Volatile.Read(ref _current);

    public VoiceSettings Load()
    {
        lock (_gate)
        {
            var settings = ReadFile();
            Volatile.Write(ref _current, settings);
            return settings;
        }
    }

    private VoiceSettings ReadFile()
    {
        try
        {
            return JsonSerializer.Deserialize<VoiceSettings>(File.ReadAllText(path))
                ?? throw new JsonException("Voice settings were empty.");
        }
        catch (FileNotFoundException)
        {
            return new VoiceSettings();
        }
        catch (DirectoryNotFoundException)
        {
            return new VoiceSettings();
        }
    }

    public void Save(VoiceSettings settings) => Update(_ => settings);

    public void Update(Func<VoiceSettings, VoiceSettings> update)
    {
        lock (_gate)
        {
            var settings = update(_current);
            SaveFile(settings);
            Volatile.Write(ref _current, settings);
        }
    }

    private void SaveFile(VoiceSettings settings)
    {
        if (settings.WakeWordSensitivity is < 0.1 or > 1.0 || !double.IsFinite(settings.WakeWordSensitivity))
            throw new ArgumentOutOfRangeException(nameof(settings), "Wake word sensitivity must be between 0.1 and 1.");

        if (!VoiceSettings.IsSpeechLanguageSupported(settings.SpeechLanguage))
            throw new ArgumentException("Unsupported Google speech language.", nameof(settings));

        var tempPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }
}
