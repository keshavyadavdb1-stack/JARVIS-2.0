using JARVIS.Contracts.Events;
using JARVIS.Infrastructure.Network;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Infrastructure.Tests;

public sealed class NetworkHealthMonitorTests
{
    [Theory]
    [InlineData(false, null, NetworkHealthMonitor.TierOffline)]
    [InlineData(true, false, NetworkHealthMonitor.TierOffline)]
    public void Classify_RespectsOverrides(bool available, bool? nic, string expected)
    {
        Assert.Equal(expected, NetworkHealthMonitor.Classify(available, nic));
    }

    [Fact]
    public void PublishIfChanged_EmitsEvt05OnlyOnTransition()
    {
        var bus = new RecordingBus();
        using var mon = new NetworkHealthMonitor(bus, NullLogger<NetworkHealthMonitor>.Instance);

        mon.PublishIfChanged(NetworkHealthMonitor.TierHealthy, "test");
        mon.PublishIfChanged(NetworkHealthMonitor.TierHealthy, "test");
        mon.PublishIfChanged(NetworkHealthMonitor.TierOffline, "lost");

        Assert.Equal(2, bus.Published.Count);
        var first = Assert.IsType<InternetStatusChanged>(bus.Published[0]);
        var second = Assert.IsType<InternetStatusChanged>(bus.Published[1]);
        Assert.Equal(NetworkHealthMonitor.TierHealthy, first.NewTier);
        Assert.Equal(NetworkHealthMonitor.TierOffline, second.NewTier);
        Assert.Equal(NetworkHealthMonitor.TierHealthy, second.PriorTier);
    }

    private sealed class RecordingBus : IEventBus
    {
        public List<JarvisEventBase> Published { get; } = [];
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase => Published.Add(evt);
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
