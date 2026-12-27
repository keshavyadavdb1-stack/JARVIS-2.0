using NAudio.CoreAudioApi;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace JARVIS.Host;

/// <summary>
/// Initializes Windows audio session volume for JARVIS process on startup.
/// Permanent fix for volume control issue: Sets both SpeechSynthesizer volume (done in WindowsTtsVoiceRuntime)
/// and Windows application volume mixer level so they stay in sync.
/// </summary>
public sealed class AudioSessionInitializer
{
    private readonly ILogger<AudioSessionInitializer> _logger;
    private readonly IConfiguration _configuration;
    
    public AudioSessionInitializer(
        ILogger<AudioSessionInitializer> logger,
        IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }
    
    /// <summary>
    /// Call this on application startup to set Windows audio session volume.
    /// Ensures JARVIS appears at correct volume in Windows Volume Mixer.
    /// </summary>
    public void InitializeOnStartup()
    {
        try
        {
            var enabled = _configuration.GetValue<bool>("VoiceRuntime:InitializeWindowsVolumeOnStartup", true);
            if (!enabled)
            {
                _logger.LogInformation("Windows audio volume initialization disabled in config");
                return;
            }
            
            var volumeLevel = _configuration.GetValue<int>("VoiceRuntime:TTS:Volume", 100);
            var normalizedLevel = Math.Clamp(volumeLevel / 100f, 0f, 1f);  // Convert 0-100 to 0.0-1.0
            
            SetApplicationVolume(normalizedLevel);
            _logger.LogInformation("Application audio volume initialized to {Volume}%", volumeLevel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to initialize application volume - will use Windows default");
        }
    }
    
    /// <summary>
    /// Sets Windows audio session volume for current JARVIS process.
    /// This controls what appears in Windows Volume Mixer under "JARVIS.Host.exe".
    /// </summary>
    /// <param name="level">Volume level from 0.0 (mute) to 1.0 (max)</param>
    private void SetApplicationVolume(float level)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        
        if (device == null)
        {
            _logger.LogWarning("No default audio output device found");
            return;
        }
        
        var processId = System.Diagnostics.Process.GetCurrentProcess().Id;
        var sessions = device.AudioSessionManager.Sessions;
        
        // Find our process's audio session
        for (int i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            try
            {
                if (session.GetProcessID == processId)
                {
                    session.SimpleAudioVolume.Volume = level;
                    _logger.LogDebug("Set Windows audio session volume to {Level}%", (int)(level * 100));
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to set volume for audio session {Index}", i);
            }
        }
        
        _logger.LogDebug("Audio session for process {ProcessId} not found yet (will be created when audio plays)", processId);
    }
}
