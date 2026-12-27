using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Events;

/// <summary>
/// Base for all JARVIS bus events.
/// Per ADR-009: events represent COMPLETED FACTS. They never authorize actions.
/// Per Interface Spec §3: every event carries a unique EventId for exactly-once-effect deduplication.
///
/// Delivery: at-least-once. Audit-critical events achieve exactly-once EFFECT via
/// EventId + subscriber-side deduplication (Interface Spec §3, HIGH-01 correction).
/// </summary>
public abstract record JarvisEventBase
{
    /// <summary>
    /// Globally unique per event publication. Used by audit-critical subscribers for
    /// deduplication before applying effect (prevents double-counting on redelivery).
    /// </summary>
    public Guid EventId { get; init; } = Guid.NewGuid();

    public DateTimeOffset PublishedAt { get; init; } = DateTimeOffset.UtcNow;

    public CorrelationId CorrelationId { get; init; }
}
