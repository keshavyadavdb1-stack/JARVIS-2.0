namespace JARVIS.Contracts.Events;

/// <summary>
/// The in-process event bus for all JARVIS architectural events.
/// ADR-009 — events represent completed facts; never authorization decisions.
///
/// Delivery: at-least-once.
/// Audit-critical events achieve exactly-once EFFECT via EventId + subscriber deduplication.
///
/// All subscribers must be idempotent with respect to duplicate delivery.
/// High-frequency streaming data (tokens, audio) is NOT on the bus — those use interface-level streams.
/// Interface Spec §3, Event Rule 6.
/// </summary>
public interface IEventBus
{
    /// <summary>
    /// Publish a completed-fact event to all registered subscribers.
    /// Non-blocking from the publisher's perspective — subscribers run asynchronously.
    /// </summary>
    void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase;

    /// <summary>
    /// Subscribe to events of type TEvent.
    /// Returns an IDisposable that removes the subscription on disposal.
    /// </summary>
    IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase;
}
