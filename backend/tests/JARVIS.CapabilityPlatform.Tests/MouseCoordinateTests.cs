using JARVIS.CapabilityPlatform.Handlers;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class MouseCoordinateTests
{
    [Theory]
    [InlineData(500, 1366)]
    [InlineData(350, 768)]
    [InlineData(0, 1366)]
    [InlineData(1365, 1366)]
    public void NormalizedCoordinateLandsInTheRequestedPixel(int pixel, int extent)
    {
        var normalized = InputSimulation.NormalizeScreenCoordinate(pixel, extent);

        Assert.InRange(normalized, 0, 65535);
        Assert.Equal(pixel, normalized * (long)extent / 65536);
    }
}
