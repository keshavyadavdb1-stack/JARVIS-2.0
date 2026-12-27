using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging;

namespace JARVIS.Shell.ViewModels;

/// <summary>
/// ViewModel for Voice Settings UI (Phase 4 Step 5)
/// </summary>
public sealed class VoiceSettingsViewModel : INotifyPropertyChanged
{
    private readonly VoiceSettingsStore _settings;
    private readonly ILogger<VoiceSettingsViewModel> _logger;

    private bool _usePythonWorkers;
    private bool _useWakeWord;
    private bool _usePushToTalk;
    private double _wakeWordSensitivity = 0.5;
    private const string Google = "Google (online, more accurate)";
    private const string Vosk = "Vosk (offline, stays on this PC)";

    public IReadOnlyDictionary<string, string> SpeechLanguages { get; } = new Dictionary<string, string>
    {
        ["en-US"] = "English (United States)",
        ["en-IN"] = "English (India)",
        ["hi-IN"] = "Hindi (India)"
    };

    private string _speechLanguage = VoiceSettings.DefaultSpeechLanguage;
    public string SpeechLanguage
    {
        get => _speechLanguage;
        set
        {
            if (!VoiceSettings.IsSpeechLanguageSupported(value) || _speechLanguage == value) return;
            _speechLanguage = value;
            OnPropertyChanged();
        }
    }

    private string _selectedVoiceProvider = Google;
    private string _voskModelPath = string.Empty;
    private string _saveStatus = string.Empty;

    public VoiceSettingsViewModel(
        VoiceSettingsStore settings,
        ILogger<VoiceSettingsViewModel> logger)
    {
        _settings = settings;
        _logger = logger;

        LoadSettings();

        SaveCommand = new RelayCommand(SaveSettings);
        ResetCommand = new RelayCommand(ResetToDefaults);
        BrowseVoskModelCommand = new RelayCommand(BrowseVoskModel);
        ClearVoskModelCommand = new RelayCommand(() => VoskModelPath = string.Empty);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ── Voice Provider Selection ──────────────────────────────────────────

    public ObservableCollection<string> VoiceProviders { get; } = new()
    {
        Google,
        Vosk
    };

    public string SelectedVoiceProvider
    {
        get => _selectedVoiceProvider;
        set
        {
            if (_selectedVoiceProvider != value)
            {
                _selectedVoiceProvider = value;
                _usePythonWorkers = value == Vosk;
                OnPropertyChanged();
            }
        }
    }

    public bool UsePythonWorkers => _usePythonWorkers;

    // ── Activation Mode ───────────────────────────────────────────────────

    public bool UseWakeWord
    {
        get => _useWakeWord;
        set
        {
            if (_useWakeWord != value)
            {
                _useWakeWord = value;
                if (value) _usePushToTalk = false;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UsePushToTalk));
                OnPropertyChanged(nameof(ShowWakeWordSettings));
            }
        }
    }

    public bool UsePushToTalk
    {
        get => _usePushToTalk;
        set
        {
            if (_usePushToTalk != value)
            {
                _usePushToTalk = value;
                if (value) _useWakeWord = false;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UseWakeWord));
                OnPropertyChanged(nameof(ShowWakeWordSettings));
            }
        }
    }

    public bool ShowWakeWordSettings => _useWakeWord;

    // ── Wake Word Settings ────────────────────────────────────────────────

    public double WakeWordSensitivity
    {
        get => _wakeWordSensitivity;
        set
        {
            if (Math.Abs(_wakeWordSensitivity - value) > 0.01)
            {
                _wakeWordSensitivity = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WakeWordSensitivityLabel));
            }
        }
    }

    public string WakeWordSensitivityLabel =>
        _wakeWordSensitivity switch
        {
            <= 0.25 => $"Very Sensitive ({_wakeWordSensitivity:F2})",
            <= 0.5 => $"Balanced ({_wakeWordSensitivity:F2})",
            <= 0.75 => $"Conservative ({_wakeWordSensitivity:F2})",
            _ => $"Very Conservative ({_wakeWordSensitivity:F2})"
        };

    // ── Vosk Model ───────────────────────────────────────────────

    public string VoskModelPath
    {
        get => _voskModelPath;
        set
        {
            if (_voskModelPath != value)
            {
                _voskModelPath = value;
                OnPropertyChanged();
            }
        }
    }

    public string SaveStatus
    {
        get => _saveStatus;
        private set
        {
            _saveStatus = value;
            OnPropertyChanged();
        }
    }

    // ── Commands ──────────────────────────────────────────────────────────

    public ICommand SaveCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand BrowseVoskModelCommand { get; }
    public ICommand ClearVoskModelCommand { get; }

    // ── Implementation ────────────────────────────────────────────────────

    private void LoadSettings()
    {
        ResetToDefaults();
        try
        {
            var settings = _settings.Load();
            SpeechLanguage = settings.SpeechLanguage;
            _usePythonWorkers = settings.UsePythonWorkers;
            _selectedVoiceProvider = _usePythonWorkers ? VoiceProviders[1] : VoiceProviders[0];
            _useWakeWord = settings.UseWakeWord;
            _usePushToTalk = !_useWakeWord;
            _wakeWordSensitivity = Math.Clamp(settings.WakeWordSensitivity, 0.1, 1.0);
            _voskModelPath = settings.VoskModelPath ?? string.Empty;
            OnPropertyChanged(string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read voice settings");
            SaveStatus = "I couldn't load the saved voice settings. Showing defaults.";
        }
    }

    private void SaveSettings()
    {
        // The wake word uses this model too, so a wrong folder would switch it off.
        var model = _voskModelPath.Trim();
        if (model.Length > 0 && !VoskModelFolder.IsValid(model))
        {
            SaveStatus = "Not saved: that folder isn't a Vosk model. Choose the folder that contains \"am\" and \"conf\", or clear it to use the built-in model.";
            return;
        }

        try
        {
            _settings.Update(current => current with
            {
                SpeechLanguage = SpeechLanguage,
                UsePythonWorkers = _usePythonWorkers,
                UseWakeWord = _useWakeWord,
                WakeWordSensitivity = _wakeWordSensitivity,
                VoskModelPath = model
            });
            SaveStatus = "Voice settings saved. Speech language and wake-word sensitivity apply now. Restart JARVIS for other changes.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save voice settings");
            SaveStatus = "I couldn't save the voice settings.";
        }
    }

    private void ResetToDefaults()
    {
        _selectedVoiceProvider = Google;
        _speechLanguage = VoiceSettings.DefaultSpeechLanguage;
        _usePythonWorkers = false;
        _useWakeWord = true;
        _usePushToTalk = false;
        _wakeWordSensitivity = 0.5;
        _voskModelPath = string.Empty;
        SaveStatus = string.Empty;

        OnPropertyChanged(string.Empty); // Refresh all
    }

    private void BrowseVoskModel()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Select the Vosk model folder" };
        if (JARVIS.Shell.Services.WindowOwnership.ShowDialog(dialog) == true) VoskModelPath = dialog.FolderName;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        // Any edit makes the last save message out of date.
        if (propertyName != nameof(SaveStatus) && _saveStatus.Length > 0) SaveStatus = string.Empty;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
