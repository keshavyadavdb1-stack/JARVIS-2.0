namespace JARVIS.Contracts.Events;

// EVT-05 — Network health tier transition
public sealed record InternetStatusChanged : JarvisEventBase
{
    public required string PriorTier { get; init; }   // "healthy" | "degraded" | "offline"
    public required string NewTier { get; init; }
    public required string DetectionBasis { get; init; }
}

// EVT-06
public sealed record ProviderCircuitStateChanged : JarvisEventBase
{
    public required string ProviderId { get; init; }
    public required string PriorState { get; init; }  // "closed" | "open" | "half-open"
    public required string NewState { get; init; }
    public string? FailureReason { get; init; }
}

// EVT-07 — Delivered before the corresponding GenerationResult
public sealed record AIFallbackOccurred : JarvisEventBase
{
    public required string PreferredProvider { get; init; }
    public required string FallbackProvider { get; init; }
    public required string Reason { get; init; }
}
