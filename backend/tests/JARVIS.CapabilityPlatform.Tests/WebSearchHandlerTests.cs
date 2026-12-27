using System.Net;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Unit tests for WebSearchHandler. A hand-rolled FakeHttpHandler injects canned
/// DuckDuckGo HTML responses (or throws) so no real network call is ever made.
/// Tests the internal HttpClient testability seam (FEAT-001).
/// </summary>
public sealed class WebSearchHandlerTests
{
    // ── Fake ──────────────────────────────────────────────────────────────

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        private readonly Exception? _throw;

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
            if (_throw is not null)
                return Task.FromException<HttpResponseMessage>(_throw);

            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body)
            });
        }
    }

    // ── Fixtures ──────────────────────────────────────────────────────────

    // Canned DuckDuckGo HTML: two result__a links with uddg redirects + two snippets.
    private const string SampleHtml = """
        <html><body>
        <a rel="nofollow" class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fopenai.com&amp;rut=abc">OpenAI</a>
        <a class="result__snippet" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fopenai.com&amp;rut=def">AI research lab</a>
        <a rel="nofollow" class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fpage&amp;rut=ghi">Example Page</a>
        <a class="result__snippet" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fpage&amp;rut=jkl">An example snippet</a>
        </body></html>
        """;

    private static WebSearchHandler MakeHandler(FakeHttpHandler fake) =>
        new(NullLogger<WebSearchHandler>.Instance, new HttpClient(fake));

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task CannedHtml_ReturnsSuccessWithResults()
    {
        var handler = MakeHandler(new FakeHttpHandler(HttpStatusCode.OK, SampleHtml));
        var result = await handler.ExecuteAsync(new WebSearchArgs { Query = "OpenAI" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);

        // The success payload is an anonymous { query, resultCount, results, message }.
        var json = JsonSerializer.Serialize(result.OutputPayload!);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("resultCount").GetInt32() > 0);
        Assert.True(doc.RootElement.GetProperty("results").GetArrayLength() > 0);
    }

    [Fact]
    public async Task EmptyQuery_ReturnsInvalidValue()
    {
        var handler = MakeHandler(new FakeHttpHandler(HttpStatusCode.OK, SampleHtml));
        var result = await handler.ExecuteAsync(new WebSearchArgs { Query = "" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task HttpRequestException_ReturnsClientUnavailable()
    {
        var handler = MakeHandler(new FakeHttpHandler(new HttpRequestException("boom")));
        var result = await handler.ExecuteAsync(new WebSearchArgs { Query = "test" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.ClientUnavailable, result.FailureCause);
    }

    [Fact]
    public async Task Http500_ReturnsClientUnavailable()
    {
        var handler = MakeHandler(new FakeHttpHandler(HttpStatusCode.InternalServerError, "error"));
        var result = await handler.ExecuteAsync(new WebSearchArgs { Query = "test" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.ClientUnavailable, result.FailureCause);
    }

    [Fact]
    public void ParseResults_EmptyHtml_ReturnsEmptyList()
    {
        // Calls the internal ParseResults seam directly — no HTTP involved.
        var handler = MakeHandler(new FakeHttpHandler(HttpStatusCode.OK, string.Empty));
        var results = handler.ParseResults(string.Empty);

        Assert.Empty(results);
    }
}
