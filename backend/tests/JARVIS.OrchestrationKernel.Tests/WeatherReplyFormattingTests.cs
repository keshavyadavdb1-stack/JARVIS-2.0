namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>F9: the weather reply's emoji mapping was garbled and never matched wttr.in output.</summary>
public sealed class WeatherReplyFormattingTests
{
    [Theory]
    [InlineData("London: ⛅️  +11°C", "The weather in London is partly cloudy 11 degrees celsius.")]
    [InlineData("Pune: ☀️   +31°C", "The weather in Pune is sunny 31 degrees celsius.")]
    [InlineData("Oslo: ❄️  -4°C", "The weather in Oslo is cold -4 degrees celsius.")]
    [InlineData("Austin: 🌧  +60°F", "The weather in Austin is rainy 60 degrees fahrenheit.")]
    public void WttrSummary_IsReadableAloud(string summary, string expected)
    {
        var place = summary[..summary.IndexOf(':')];
        Assert.Equal(expected, TurnOrchestrator.FormatWeatherResult(new { location = place, summary }));
    }
}
