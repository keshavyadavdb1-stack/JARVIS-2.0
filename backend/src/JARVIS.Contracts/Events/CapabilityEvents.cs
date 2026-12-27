using JARVIS.Contracts.Capabilities;

namespace JARVIS.Contracts.Events;

/// <summary>
/// EVT-08 — Published atomically with the invocation record.
/// EXACTLY-ONCE EFFECT: unique EventId + subscriber deduplication.
/// Audit-critical — loss is a Critical reliability defect.
/// Arguments are REDACTED per sensitivity classification before publishing.
/// </summary>
public sealed record CapabilityInvoked : JarvisEventBase
{
    public required string CapabilityId { get; init; }
    public required string RedactedArgumentsSummary { get; init; }
    public required string AuthorizationTokenId { get; init; }
    public required string RequestingModuleIdentity { get; init; }
}

/// <summary>
/// EVT-09 — Always follows its corresponding CapabilityInvoked.
/// EXACTLY-ONCE EFFECT: unique EventId + subscriber deduplication.
/// Indeterminate results are FLAGGED for elevated audit visibility.
/// </summary>
public sealed record CapabilityCompleted : JarvisEventBase
{
    public required string CapabilityId { get; init; }
    public required Guid CapabilityInvokedEventId { get; init; }  // Cross-reference to EVT-08
    public required string ResultOutcome { get; init; }            // Success | Failure | PartialSuccess | Indeterminate
    public required TimeSpan ExecutionDuration { get; init; }
    public bool IsIndeterminate { get; init; }   // Flagged for elevated visibility
    public string? FailureCause { get; init; }
}
