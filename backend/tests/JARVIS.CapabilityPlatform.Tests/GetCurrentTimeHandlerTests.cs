using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class GetCurrentTimeHandlerTests
{
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 13, 2, 30, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData("London", 0, "12/13/2026", "02:30:00")]
    [InlineData("New York", 0, "12/12/2026", "21:30:00")]
    [InlineData("New York", 1, "12/13/2026", "21:30:00")]
    [InlineData("London", -1, "12/12/2026", "02:30:00")]
    public async Task DateOffsetUsesRequestedZonesCalendar(string zone, int offset, string date, string time)
    {
        var handler = new GetCurrentTimeHandler(NullLogger<GetCurrentTimeHandler>.Instance, new FixedClock());
        var result = await handler.ExecuteAsync(new GetCurrentTimeArgs { TimeZone = zone, DayOffset = offset, Component = "date" },
            CancellationToken.None);
        var payload = Assert.IsType<CurrentTimeResult>(result.OutputPayload);
        Assert.Equal(date, payload.ShortDate);
        Assert.Equal(time, payload.LocalTime24h);
    }

    [Fact]
    public async Task UnknownZoneAsksForClarification()
    {
        var handler = new GetCurrentTimeHandler(NullLogger<GetCurrentTimeHandler>.Instance, new FixedClock());
        var result = await handler.ExecuteAsync(new GetCurrentTimeArgs { TimeZone = "Atlantis" }, CancellationToken.None);
        Assert.Equal(CapabilityFailureCause.ClarificationRequired, result.FailureCause);
    }
}
