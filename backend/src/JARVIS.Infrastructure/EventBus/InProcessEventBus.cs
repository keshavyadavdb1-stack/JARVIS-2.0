using System.Collections.Concurrent;
using JARVIS.Contracts.Events;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.EventBus;

/// <summary>
/// In-process event bus implementation.
/// ADR-009: events represent completed facts — never authorization decisions.
/// Interface Spec §3: at-least-once delivery.
///
/// Audit-critical events achieve exactly-once EFFECT through subscriber-side deduplication
/// on EventId (not this bus's responsibility — see AuditSink's DeduplicationLedger).
///
/// High-frequency streaming data (tokens, audio) is NOT published here — those use
/// interface-level streams per Interface Spec Event Rule 6.
/// </summary>
public sealed class InProcessEventBus : IEventBus, IDisposable
{
    private readonly ConcurrentDictionary<Type, ConcurrentDictionary<Guid, Func<JarvisEventBase, Task>>>
        _subscriptions = new();

    private readonly ILogger<InProcessEventBus> _logger;

    public InProcessEventBus(ILogger<InProcessEventBus> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Publish a fact event to all registered subscribers.
    /// Non-blocking from the publisher's perspective.
    /// One subscriber failure never blocks others or the publisher.
    /// </summary>
    public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase
    {
        if (!_subscriptions.TryGetValue(typeof(TEvent), out var handlers))
            return;

        foreach (var (subscriptionId, handler) in handlers)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await handler(evt).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "EventBus subscriber {SubscriptionId} threw on {EventType} (EventId={EventId})",
                        subscriptionId, typeof(TEvent).Name, evt.EventId);
                }
            });
        }
    }

    public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase
    {
        var id = Guid.NewGuid();
        var handlers = _subscriptions.GetOrAdd(
            typeof(TEvent), _ => new ConcurrentDictionary<Guid, Func<JarvisEventBase, Task>>());

        handlers[id] = evt => handler((TEvent)evt);

        return new Subscription(() =>
        {
            if (_subscriptions.TryGetValue(typeof(TEvent), out var h))
                h.TryRemove(id, out _);
        });
    }

    public void Dispose() => _subscriptions.Clear();

    private sealed class Subscription(Action onDispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose();
        }
    }
}
