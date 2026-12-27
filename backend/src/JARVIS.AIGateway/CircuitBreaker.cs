using System.Text.Json;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.AIGateway;

/// <summary>
/// Per-provider circuit breaker with three states: Closed → Open → HalfOpen.
///
/// Closed:   Normal operation. Failures increment a counter.
/// Open:     Provider blocked for CooldownDuration after FailureThreshold consecutive failures.
/// HalfOpen: One probe request allowed; success → Closed, failure → Open again.
///
/// Publishes EVT-06 ProviderCircuitStateChanged on every state transition.
/// ADR-037: 5 consecutive failures trigger Open, 30s cooldown before HalfOpen.
/// Tracks success rate (rolling window of last 100 requests), failure rate, last failure time.
/// Interface Spec §2.8, IFC-AG-02.
/// 
/// MED-6: State persistence - saves state to disk on transitions, restores on startup (ADR-021).
/// </summary>
public sealed class CircuitBreaker
{
    private CircuitBreakerState _state = CircuitBreakerState.Closed;
    private int     _consecutiveFailures;
    private DateTimeOffset _openedAt;
    private readonly Lock _lock = new();

    // Rolling window tracking for success/failure rates (last 100 requests)
    private readonly Queue<bool> _recentRequests = new();
    private const int RollingWindowSize = 100;

    public string ProviderId          { get; }
    public int    FailureThreshold    { get; }       // default: 5 per ADR-037
    public TimeSpan CooldownDuration  { get; }       // default: 30s per ADR-037
    public CircuitBreakerState State  => _state;
    public string? LastFailureReason  { get; private set; }
    public DateTimeOffset? LastFailureTime { get; private set; }

    // Success rate = successful requests / total requests in rolling window
    public double SuccessRate
    {
        get
        {
            lock (_lock)
            {
                if (_recentRequests.Count == 0) return 1.0;
                return (double)_recentRequests.Count(success => success) / _recentRequests.Count;
            }
        }
    }

    // Failure rate = 1 - success rate
    public double FailureRate => 1.0 - SuccessRate;

    private readonly IEventBus _eventBus;
    private readonly string? _persistencePath; // MED-6: Path to persisted state file

    public CircuitBreaker(string providerId, IEventBus eventBus,
        int failureThreshold = 5, TimeSpan? cooldown = null, string? persistencePath = null)
    {
        ProviderId       = providerId;
        FailureThreshold = failureThreshold;
        CooldownDuration = cooldown ?? TimeSpan.FromSeconds(30);
        _eventBus        = eventBus;
        _persistencePath = persistencePath;

        // MED-6: Restore persisted state on startup
        RestorePersistedState();
    }

    /// <summary>True if a request is allowed through right now.</summary>
    public bool IsAllowed()
    {
        lock (_lock)
        {
            return _state switch
            {
                CircuitBreakerState.Closed   => true,
                CircuitBreakerState.HalfOpen => true,
                CircuitBreakerState.Open     => TryTransitionToHalfOpen(),
                _ => false
            };
        }
    }

    public void RecordSuccess()
    {
        lock (_lock)
        {
            // Track in rolling window
            _recentRequests.Enqueue(true);
            if (_recentRequests.Count > RollingWindowSize)
                _recentRequests.Dequeue();

            var prior = _state;
            _consecutiveFailures = 0;
            _state = CircuitBreakerState.Closed;
            if (prior != CircuitBreakerState.Closed)
            {
                PublishTransition(prior, CircuitBreakerState.Closed, null);
                PersistState(); // MED-6: Save state after transition
            }
        }
    }

    public void RecordFailure(string reason)
    {
        lock (_lock)
        {
            // Track in rolling window
            _recentRequests.Enqueue(false);
            if (_recentRequests.Count > RollingWindowSize)
                _recentRequests.Dequeue();

            LastFailureReason = reason;
            LastFailureTime = DateTimeOffset.UtcNow;
            _consecutiveFailures++;
            var prior = _state;

            if (_state == CircuitBreakerState.HalfOpen ||
                _consecutiveFailures >= FailureThreshold)
            {
                _state    = CircuitBreakerState.Open;
                _openedAt = DateTimeOffset.UtcNow;
                if (prior != CircuitBreakerState.Open)
                {
                    PublishTransition(prior, CircuitBreakerState.Open, reason);
                    PersistState(); // MED-6: Save state after transition
                }
            }
            else
            {
                PersistState(); // MED-6: Save even intermediate failures
            }
        }
    }

    private bool TryTransitionToHalfOpen()
    {
        if (DateTimeOffset.UtcNow - _openedAt >= CooldownDuration)
        {
            var prior = _state;
            _state    = CircuitBreakerState.HalfOpen;
            PublishTransition(prior, CircuitBreakerState.HalfOpen, null);
            PersistState(); // MED-6: Save state after transition
            return true;
        }
        return false;
    }

    private void PublishTransition(CircuitBreakerState from, CircuitBreakerState to, string? reason)
    {
        _eventBus.Publish(new ProviderCircuitStateChanged
        {
            CorrelationId = JARVIS.Contracts.Common.CorrelationId.Empty,
            ProviderId    = ProviderId,
            PriorState    = from.ToString(),
            NewState      = to.ToString(),
            FailureReason = reason
        });
    }

    // ── MED-6: Circuit Breaker State Persistence (ADR-021) ───────────────────

    /// <summary>
    /// Persists circuit breaker state to disk for recovery after restart.
    /// Saves: state, consecutive failures, opened time, last failure info.
    /// </summary>
    private void PersistState()
    {
        if (string.IsNullOrEmpty(_persistencePath))
            return; // Persistence disabled

        try
        {
            var state = new CircuitBreakerPersistedState
            {
                ProviderId = ProviderId,
                State = _state.ToString(),
                ConsecutiveFailures = _consecutiveFailures,
                OpenedAt = _openedAt,
                LastFailureReason = LastFailureReason,
                LastFailureTime = LastFailureTime,
                PersistedAt = DateTimeOffset.UtcNow
            };

            var directory = Path.GetDirectoryName(_persistencePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_persistencePath, json);
        }
        catch (Exception ex)
        {
            // Don't throw - persistence failure shouldn't break circuit breaker
            Console.WriteLine($"[CircuitBreaker] Failed to persist state for {ProviderId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Restores circuit breaker state from disk on startup.
    /// Only restores if persisted state is recent (<5 minutes old).
    /// </summary>
    private void RestorePersistedState()
    {
        if (string.IsNullOrEmpty(_persistencePath) || !File.Exists(_persistencePath))
            return;

        try
        {
            var json = File.ReadAllText(_persistencePath);
            var state = JsonSerializer.Deserialize<CircuitBreakerPersistedState>(json);

            if (state == null || state.ProviderId != ProviderId)
                return;

            // Only restore if persisted state is recent (< 5 minutes)
            // Older state may be stale and not representative of current provider health
            var age = DateTimeOffset.UtcNow - state.PersistedAt;
            if (age > TimeSpan.FromMinutes(5))
            {
                Console.WriteLine($"[CircuitBreaker] Ignoring stale persisted state for {ProviderId} (age: {age.TotalMinutes:F1}m)");
                return;
            }

            // Restore state
            if (Enum.TryParse<CircuitBreakerState>(state.State, out var parsedState))
            {
                _state = parsedState;
                _consecutiveFailures = state.ConsecutiveFailures;
                _openedAt = state.OpenedAt;
                LastFailureReason = state.LastFailureReason;
                LastFailureTime = state.LastFailureTime;

                Console.WriteLine($"[CircuitBreaker] Restored state for {ProviderId}: {_state}, failures: {_consecutiveFailures}");
            }
        }
        catch (Exception ex)
        {
            // Don't throw - restoration failure shouldn't prevent startup
            Console.WriteLine($"[CircuitBreaker] Failed to restore state for {ProviderId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Persisted circuit breaker state for recovery after restart.
    /// </summary>
    private sealed class CircuitBreakerPersistedState
    {
        public string ProviderId { get; set; } = string.Empty;
        public string State { get; set; } = "Closed";
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset OpenedAt { get; set; }
        public string? LastFailureReason { get; set; }
        public DateTimeOffset? LastFailureTime { get; set; }
        public DateTimeOffset PersistedAt { get; set; }
    }
}
