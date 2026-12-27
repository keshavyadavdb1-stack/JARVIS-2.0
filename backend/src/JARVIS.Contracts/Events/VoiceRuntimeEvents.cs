namespace JARVIS.Contracts.Events;

/// <summary>
/// IFC-VR-02: Partial transcript during voice recognition.
/// Emitted as speech recognition progresses (streaming mode).
/// </summary>
public sealed record VoiceRecognitionProgressEvent : JarvisEventBase
{
    public required Guid SessionId { get; init; }
    public required string PartialTranscript { get; init; }
    public required float Confidence { get; init; }
    public required bool IsFinal { get; init; }
}

/// <summary>
/// IFC-VR-02: Final transcript with confidence score.
/// Emitted once per utterance after voice recognition completes.
/// </summary>
public sealed record VoiceRecognitionCompletedEvent : JarvisEventBase
{
    public required Guid SessionId { get; init; }
    public required string FinalTranscript { get; init; }
    public required float Confidence { get; init; }
    public required string Language { get; init; }
    public required bool Success { get; init; }
}

/// <summary>
/// Voice recognition failed or was cancelled.
/// </summary>
public sealed record VoiceRecognitionFailedEvent : JarvisEventBase
{
    public required Guid SessionId { get; init; }
    public required string ErrorMessage { get; init; }
}
