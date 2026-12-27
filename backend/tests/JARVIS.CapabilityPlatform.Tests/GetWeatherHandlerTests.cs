using System.Net;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Unit tests for GetWeatherHandler. A hand-rolled FakeHttpHandler injects canned
/// wttr.in responses (or throws) so no real network call is ever made, and records
/// the request URI so the default-location routing can be verified. Tests the
/// internal HttpClient testability seam and ADR-007 graceful degradation (FEAT-001).
/// </summary>
public sealed class GetWeatherHandlerTests
{
    // ── Fake ──────────────────────────────────────────────────────────────

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        private readonly Exception? _throw;

        public Uri? LastRequestUri { get; private set; }

        public FakeHttpHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        public FakeHttpHandler(Exception ex)
        {
            _throw = ex;
            _status = HttpStatusCode.OK;
            _body = string.Empty;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            if (_throw is not null)
                return Task.FromException<HttpResponseMessage>(_throw);

            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body)
            });
        }
    }

    private sealed class ForecastHttpHandler(bool failForecast) : HttpMessageHandler
    {
        public Uri? ForecastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "geocoding-api.open-meteo.com")
            {
                Assert.Contains("name=London", uri.Query);
                return Reply("""{"results":[{"name":"London","latitude":51.51,"longitude":-0.13}]}""");
            }
            if (uri.Host == "api.open-meteo.com")
            {
                ForecastUri = uri;
                return failForecast ? Reply("unavailable", HttpStatusCode.ServiceUnavailable) : Reply(
                    """{"daily":{"time":["2026-12-12","2026-12-13"],"rain_sum":[9.0,1.5],"snowfall_sum":[0,2.1],"precipitation_probability_max":[95,43],"temperature_2m_min":[5,8],"temperature_2m_max":[13,17]}}""");
            }
            Assert.Equal("wttr.in", uri.Host);
            Assert.Equal("/London", uri.AbsolutePath);
            return Reply("London: clear 11°C");
        }

        private static Task<HttpResponseMessage> Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    [Theory]
    [InlineData("snow", "2.1 cm")]
    [InlineData("rain", "1.5 mm")]
    [InlineData("temperature", "8 to 17")]
    public async Task TomorrowUsesTheRequestedLocalDayAndMetric(string metric, string expected)
    {
        var http = new ForecastHttpHandler(false);
        var weather = new GetWeatherHandler(NullLogger<GetWeatherHandler>.Instance, new HttpClient(http));
        var result = await weather.ExecuteAsync(new GetWeatherArgs { Location = "London", DayOffset = 1, Metric = metric },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Contains("London tomorrow", GetSummary(result));
        Assert.Contains(expected, GetSummary(result));
        Assert.Contains("forecast_days=2", http.ForecastUri!.Query);
    }

    [Fact]
    public async Task ForecastFailureLabelsFallbackAsCurrentAndPartial()
    {
        var weather = new GetWeatherHandler(NullLogger<GetWeatherHandler>.Instance, new HttpClient(new ForecastHttpHandler(true)));
        var result = await weather.ExecuteAsync(new GetWeatherArgs { Location = "London", DayOffset = 1 }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.PartialSuccess, result.Outcome);
        Assert.Contains("forecast for London is unavailable", result.CompensationRequired);
        Assert.Contains("Current conditions: London: clear 11°C", result.CompensationRequired);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static GetWeatherHandler MakeHandler(FakeHttpHandler fake, string? defaultLocation = null) =>
        new(NullLogger<GetWeatherHandler>.Instance, new HttpClient(fake), defaultLocation);

    // Extracts the `summary` field from the handler's anonymous success payload.
    private static string GetSummary(CapabilityResult result)
    {
        var json = JsonSerializer.Serialize(result.OutputPayload!);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("summary").GetString() ?? string.Empty;
    }

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ValidWttrText_ReturnsSuccessWithSummary()
    {
        var handler = MakeHandler(new FakeHttpHandler(HttpStatusCode.OK, "Sonipat: clear +30C\n"));
        var result = await handler.ExecuteAsync(new GetWeatherArgs { Location = "Sonipat" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Contains("clear", GetSummary(result));
    }

    [Fact]
    public async Task NullLocation_RequestUriContainsSonipat()
    {
        var fake = new FakeHttpHandler(HttpStatusCode.OK, "Sonipat: clear +30C");
        var handler = MakeHandler(fake, "Sonipat");
        var result = await handler.ExecuteAsync(new GetWeatherArgs { Location = null }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Contains("Sonipat", fake.LastRequestUri!.ToString());
    }

    [Fact]
    public async Task LondonLocation_RequestUriContainsLondon()
    {
        var fake = new FakeHttpHandler(HttpStatusCode.OK, "London: rain +12C");
        var handler = MakeHandler(fake);
        var result = await handler.ExecuteAsync(new GetWeatherArgs { Location = "London" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Contains("London", fake.LastRequestUri!.ToString());
    }

    [Fact]
    public async Task HttpRequestException_ReportsWeatherUnavailable()
    {
        var handler = MakeHandler(new FakeHttpHandler(new HttpRequestException("offline")));
        var result = await handler.ExecuteAsync(new GetWeatherArgs { Location = "London" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.ClientUnavailable, result.FailureCause);
        Assert.Contains("London", result.FailureMessage);
    }

    [Fact]
    public async Task Http500_ReturnsClientUnavailable()
    {
        var handler = MakeHandler(new FakeHttpHandler(HttpStatusCode.InternalServerError, "error"));
        var result = await handler.ExecuteAsync(new GetWeatherArgs { Location = "London" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.ClientUnavailable, result.FailureCause);
    }
}
