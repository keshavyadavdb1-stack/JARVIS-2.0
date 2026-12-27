namespace JARVIS.Contracts.Events;

// EVT-14
public sealed record PluginFault : JarvisEventBase
{
    public required string PluginId { get; init; }
    public required string FaultType { get; init; }  // "crash" | "timeout" | "malformed-ipc"
    public required int FaultCount { get; init; }
}

/// <summary>
/// EVT-15 — Quarantine threshold exceeded.
/// EXACTLY-ONCE EFFECT: unique EventId + subscriber deduplication.
/// INVARIANT: Quarantine requires EXPLICIT user/admin action to exit — never auto-clears.
/// </summary>
public sealed record PluginQuarantined : JarvisEventBase
{
    public required string PluginId { get; init; }
    public required string FaultHistorySummary { get; init; }
}

/// <summary>
/// EVT-23 — Signature verification failed during plugin install.
/// EXACTLY-ONCE EFFECT. Security-relevant audit event.
/// </summary>
public sealed record PluginSignatureVerificationFailed : JarvisEventBase
{
    public required string PluginId { get; init; }
    public required string DeclaredTrustTier { get; init; }
    public required string VerificationDetail { get; init; }
    public string? ActualThumbprint { get; init; }
}
