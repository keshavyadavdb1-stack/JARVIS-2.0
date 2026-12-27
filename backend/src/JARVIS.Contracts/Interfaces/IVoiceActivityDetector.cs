namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IVoiceActivityDetector - Local voice activity detection (VAD) stage.
/// 
/// ADR-031 Requirement: "VAD gates streaming STT"
/// 
/// Purpose: Confirm actual voice activity locally before invoking cloud STT.
/// This provides privacy (no silent audio sent to cloud) and efficiency (saves bandwidth).
/// 
/// Position in pipeline: Wake Word → VAD → STT → Response
/// </summary>
public interface IVoiceActivityDetector
{
    /// <summary>
    /// Detect if voice activity is present in audio buffer.
    /// </summary>
    /// <param name="audioBuffer">PCM audio data (16-bit, 16kHz recommended)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>VAD result with voice detection status and confidence</returns>
    Task<VadResult> DetectVoiceAsync(byte[] audioBuffer, CancellationToken ct = default);
    
    /// <summary>
    /// Set VAD aggressiveness level.
    /// </summary>
    /// <param name="level">0 = least aggressive (liberal), 3 = most aggressive (strict)</param>
    void SetAggressiveness(int level);
    
    /// <summary>
    /// Check if VAD is available/functional.
    /// </summary>
    bool IsAvailable { get; }
}

/// <summary>
/// Result of voice activity detection.
/// </summary>
/// <param name="VoiceDetected">True if voice activity detected</param>
/// <param name="Confidence">Confidence score 0.0-1.0</param>
/// <param name="DetectionDuration">How long the detection took</param>
public record VadResult(
    bool VoiceDetected, 
    float Confidence, 
    TimeSpan DetectionDuration);
