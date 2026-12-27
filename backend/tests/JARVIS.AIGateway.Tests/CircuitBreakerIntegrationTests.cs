using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.AIGateway.Tests;

/// <summary>
/// Integration tests for CircuitBreaker conformance to ADR-037.
/// Verifies:
/// - 5 consecutive failures trigger circuit open
/// - 30s cooldown before HalfOpen probe
/// - Success/failure rate tracking in rolling window
/// - EVT-06 emission on state transitions
/// </summary>
public sealed class CircuitBreakerIntegrationTests
{
    private sealed class TestEventBus : IEventBus
    {
        public List<JarvisEventBase> PublishedEvents { get; } = [];

        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase
        {
            PublishedEvents.Add(evt);
        }

        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase
        {
            return new NoOpDisposable();
        }

        private sealed class NoOpDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    [Fact]
    public void CircuitBreaker_DefaultThresholds_Match_ADR037()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        var breaker = new CircuitBreaker("test-provider", eventBus);

        // ASSERT - ADR-037 specifies 5 failures / 30s
        Assert.Equal(5, breaker.FailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), breaker.CooldownDuration);
    }

    [Fact]
    public void CircuitBreaker_FiveConsecutiveFailures_OpensCircuit()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        var breaker = new CircuitBreaker("test-provider", eventBus);

        // ACT - 4 failures should keep circuit closed
        for (int i = 0; i < 4; i++)
        {
            breaker.RecordFailure($"failure-{i}");
        }

        // ASSERT
        Assert.Equal(CircuitBreakerState.Closed, breaker.State);
        Assert.True(breaker.IsAllowed());

        // ACT - 5th failure should open circuit
        breaker.RecordFailure("failure-5");

        // ASSERT
        Assert.Equal(CircuitBreakerState.Open, breaker.State);
        Assert.False(breaker.IsAllowed());
        Assert.Equal("failure-5", breaker.LastFailureReason);
        Assert.NotNull(breaker.LastFailureTime);

        // Verify EVT-06 emitted for Closed → Open transition
        var stateChangeEvents = eventBus.PublishedEvents
            .OfType<ProviderCircuitStateChanged>()
            .Where(e => e.ProviderId == "test-provider")
            .ToList();

        Assert.Single(stateChangeEvents);
        Assert.Equal("Closed", stateChangeEvents[0].PriorState);
        Assert.Equal("Open", stateChangeEvents[0].NewState);
        Assert.Equal("failure-5", stateChangeEvents[0].FailureReason);
    }

    [Fact]
    public void CircuitBreaker_OpenState_TransitionsToHalfOpenAfter30Seconds()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        // Use 1 second cooldown for test speed
        var breaker = new CircuitBreaker("test-provider", eventBus, 
            failureThreshold: 5, cooldown: TimeSpan.FromSeconds(1));

        // Open the circuit
        for (int i = 0; i < 5; i++)
        {
            breaker.RecordFailure($"failure-{i}");
        }

        Assert.Equal(CircuitBreakerState.Open, breaker.State);
        Assert.False(breaker.IsAllowed());

        // ACT - immediately after opening, should remain closed
        Assert.False(breaker.IsAllowed());
        Assert.Equal(CircuitBreakerState.Open, breaker.State);

        // Wait for cooldown period
        Thread.Sleep(1100); // 1.1 seconds to ensure cooldown passed

        // ACT - after cooldown, IsAllowed should transition to HalfOpen
        Assert.True(breaker.IsAllowed());
        Assert.Equal(CircuitBreakerState.HalfOpen, breaker.State);

        // Verify EVT-06 emitted for Open → HalfOpen transition
        var stateChangeEvents = eventBus.PublishedEvents
            .OfType<ProviderCircuitStateChanged>()
            .Where(e => e.NewState == "HalfOpen")
            .ToList();

        Assert.Single(stateChangeEvents);
        Assert.Equal("Open", stateChangeEvents[0].PriorState);
        Assert.Equal("HalfOpen", stateChangeEvents[0].NewState);
    }

    [Fact]
    public void CircuitBreaker_HalfOpenProbeSuccess_ClosesCircuit()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        var breaker = new CircuitBreaker("test-provider", eventBus,
            failureThreshold: 5, cooldown: TimeSpan.FromSeconds(1));

        // Open the circuit
        for (int i = 0; i < 5; i++)
        {
            breaker.RecordFailure($"failure-{i}");
        }

        // Wait for cooldown
        Thread.Sleep(1100);

        // Transition to HalfOpen
        Assert.True(breaker.IsAllowed());
        Assert.Equal(CircuitBreakerState.HalfOpen, breaker.State);

        // ACT - successful probe should close circuit
        breaker.RecordSuccess();

        // ASSERT
        Assert.Equal(CircuitBreakerState.Closed, breaker.State);
        Assert.True(breaker.IsAllowed());

        // Verify EVT-06 emitted for HalfOpen → Closed transition
        var stateChangeEvents = eventBus.PublishedEvents
            .OfType<ProviderCircuitStateChanged>()
            .Where(e => e.NewState == "Closed" && e.PriorState == "HalfOpen")
            .ToList();

        Assert.Single(stateChangeEvents);
    }

    [Fact]
    public void CircuitBreaker_HalfOpenProbeFailure_ReopensCircuit()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        var breaker = new CircuitBreaker("test-provider", eventBus,
            failureThreshold: 5, cooldown: TimeSpan.FromSeconds(1));

        // Open the circuit
        for (int i = 0; i < 5; i++)
        {
            breaker.RecordFailure($"failure-{i}");
        }

        // Wait for cooldown
        Thread.Sleep(1100);

        // Transition to HalfOpen
        Assert.True(breaker.IsAllowed());
        Assert.Equal(CircuitBreakerState.HalfOpen, breaker.State);

        // Clear events to focus on this transition
        eventBus.PublishedEvents.Clear();

        // ACT - failed probe should reopen circuit
        breaker.RecordFailure("probe-failed");

        // ASSERT
        Assert.Equal(CircuitBreakerState.Open, breaker.State);
        Assert.False(breaker.IsAllowed());
        Assert.Equal("probe-failed", breaker.LastFailureReason);

        // Verify EVT-06 emitted for HalfOpen → Open transition
        var stateChangeEvents = eventBus.PublishedEvents
            .OfType<ProviderCircuitStateChanged>()
            .Where(e => e.NewState == "Open")
            .ToList();

        Assert.Single(stateChangeEvents);
        Assert.Equal("HalfOpen", stateChangeEvents[0].PriorState);
        Assert.Equal("Open", stateChangeEvents[0].NewState);
    }

    [Fact]
    public void CircuitBreaker_TracksSuccessRateInRollingWindow()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        var breaker = new CircuitBreaker("test-provider", eventBus);

        // ACT - Initial state should be 100% success rate (no requests)
        Assert.Equal(1.0, breaker.SuccessRate, precision: 2);
        Assert.Equal(0.0, breaker.FailureRate, precision: 2);

        // Record 7 successes and 3 failures (70% success rate)
        for (int i = 0; i < 7; i++)
        {
            breaker.RecordSuccess();
        }
        for (int i = 0; i < 3; i++)
        {
            breaker.RecordFailure($"failure-{i}");
        }

        // ASSERT
        Assert.Equal(0.70, breaker.SuccessRate, precision: 2);
        Assert.Equal(0.30, breaker.FailureRate, precision: 2);

        // ACT - Add more successes to change rate
        for (int i = 0; i < 10; i++)
        {
            breaker.RecordSuccess();
        }

        // ASSERT - now 17 successes, 3 failures out of 20 requests = 85% success
        Assert.Equal(0.85, breaker.SuccessRate, precision: 2);
        Assert.Equal(0.15, breaker.FailureRate, precision: 2);
    }

    [Fact]
    public void CircuitBreaker_RollingWindowCappedAt100Requests()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        var breaker = new CircuitBreaker("test-provider", eventBus);

        // ACT - Record 150 requests (should only track last 100)
        for (int i = 0; i < 100; i++)
        {
            breaker.RecordSuccess();
        }
        for (int i = 0; i < 50; i++)
        {
            breaker.RecordFailure($"failure-{i}");
        }

        // ASSERT - Rolling window should only have last 100 requests
        // That's 50 successes (from first 100) + 50 failures = 50% success rate
        // Wait, rolling window dequeues oldest, so it's:
        // First 100 successes, then 50 failures
        // Window keeps last 100: 50 successes + 50 failures = 50% success rate
        Assert.Equal(0.50, breaker.SuccessRate, precision: 2);
        Assert.Equal(0.50, breaker.FailureRate, precision: 2);
    }

    [Fact]
    public void CircuitBreaker_LastFailureTime_UpdatedOnEachFailure()
    {
        // ARRANGE
        var eventBus = new TestEventBus();
        var breaker = new CircuitBreaker("test-provider", eventBus);

        // ACT
        Assert.Null(breaker.LastFailureTime);

        var before = DateTimeOffset.UtcNow;
        breaker.RecordFailure("first-failure");
        var after = DateTimeOffset.UtcNow;

        // ASSERT
        Assert.NotNull(breaker.LastFailureTime);
        Assert.True(breaker.LastFailureTime >= before);
        Assert.True(breaker.LastFailureTime <= after);

        var firstFailureTime = breaker.LastFailureTime;

        // Wait a bit and record another failure
        Thread.Sleep(100);
        breaker.RecordFailure("second-failure");

        // ASSERT - LastFailureTime should be updated
        Assert.NotNull(breaker.LastFailureTime);
        Assert.True(breaker.LastFailureTime > firstFailureTime);
        Assert.Equal("second-failure", breaker.LastFailureReason);
    }
}
