using System.Net;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// SearchYouTubeHandler with a canned results page and a recording "browser" — no network,
/// no browser is started.
/// </summary>
public sealed class SearchYouTubeHandlerTests
{
    private sealed class FakeHttp(HttpStatusCode status, string body, Exception? fail = null) : HttpMessageHandler
    {
        public string? RequestedUrl;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestedUrl = request.RequestUri!.AbsoluteUri;
            if (fail is not null) return Task.FromException<HttpResponseMessage>(fail);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    // Shape of ytInitialData in a results page: an advert first, then ordinary videos.
    private const string ResultsPage = """
        <script>var ytInitialData = {"contents":{"itemSectionRenderer":{"contents":[
        {"adSlotRenderer":{"videoId":"AAAAAAAAAAA"}},
        {"videoRenderer":{"videoId":"abc_DEF-123","thumbnail":{},"title":{"runs":[{"text":"Latest Bollywood Songs 2026 & Hits \"Live\""}]}}},
        {"videoRenderer":{"videoId":"zzzzzzzzzzz","title":{"runs":[{"text":"Second"}]}}}
        ]}}};</script>
        """;

    private static (SearchYouTubeHandler Handler, List<(string? Exe, string Url)> Opened, FakeHttp Http) Make(
        FakeHttp http, Exception? openFails = null)
    {
        var opened = new List<(string?, string)>();
        var handler = new SearchYouTubeHandler(NullLogger<SearchYouTubeHandler>.Instance, new HttpClient(http),
            (exe, url) => { if (openFails is not null) throw openFails; opened.Add((exe, url)); });
        return (handler, opened, http);
    }

    private static string Message(CapabilityResult r) =>
        JsonDocument.Parse(JsonSerializer.Serialize(r.OutputPayload!)).RootElement.GetProperty("message").GetString()!;

    [Fact]
    public async Task Play_OpensFirstRealVideoInBrave()
    {
        var (handler, opened, http) = Make(new FakeHttp(HttpStatusCode.OK, ResultsPage));
        var result = await handler.ExecuteAsync(
            new SearchYouTubeArgs { Query = "latest bollywood music", Play = true, Browser = "brave" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal("https://www.youtube.com/results?search_query=latest%20bollywood%20music", http.RequestedUrl);
        Assert.Single(opened);
        Assert.Equal("brave.exe", opened[0].Exe);
        Assert.Equal("https://www.youtube.com/watch?v=abc_DEF-123", opened[0].Url);
        Assert.Equal("Opened \"Latest Bollywood Songs 2026 & Hits \"Live\"\" on YouTube in Brave.", Message(result));
    }

    [Fact]
    public async Task Search_OpensResultsPage_WithoutFetching()
    {
        var (handler, opened, http) = Make(new FakeHttp(HttpStatusCode.OK, ResultsPage));
        var result = await handler.ExecuteAsync(new SearchYouTubeArgs { Query = "lofi beats" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Null(http.RequestedUrl);
        Assert.Equal((null, "https://www.youtube.com/results?search_query=lofi%20beats"), opened.Single());
        Assert.Equal("Searched YouTube for \"lofi beats\".", Message(result));
    }

    [Fact]
    public async Task Play_WhenResultsUnreadable_OpensResultsAndSaysSo()
    {
        var (handler, opened, _) = Make(new FakeHttp(HttpStatusCode.OK, "", new HttpRequestException("offline")));
        var result = await handler.ExecuteAsync(
            new SearchYouTubeArgs { Query = "lofi", Play = true, Browser = "chrome" }, CancellationToken.None);

        // F26d: asked to play, nothing plays: not a full success.
        Assert.Equal(CapabilityResultOutcome.PartialSuccess, result.Outcome);
        Assert.Equal(("chrome.exe", "https://www.youtube.com/results?search_query=lofi"), opened.Single());
        Assert.Contains("couldn't pick a video", result.CompensationRequired);
    }

    [Fact]
    public async Task NoQuery_OpensYouTubeHome()
    {
        var (handler, opened, _) = Make(new FakeHttp(HttpStatusCode.OK, ""));
        var result = await handler.ExecuteAsync(new SearchYouTubeArgs { Browser = "brave" }, CancellationToken.None);

        Assert.Equal(("brave.exe", "https://www.youtube.com/"), opened.Single());
        Assert.Equal("Opened YouTube in Brave.", Message(result));
    }

    [Fact]
    public async Task BrowserNotInstalled_Fails()
    {
        var (handler, _, _) = Make(new FakeHttp(HttpStatusCode.OK, ""), new System.ComponentModel.Win32Exception(2));
        var result = await handler.ExecuteAsync(new SearchYouTubeArgs { Query = "x", Browser = "opera" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal("Opera doesn't seem to be installed.", result.FailureMessage);
    }

    [Fact]
    public async Task UnknownBrowser_IsInvalid()
    {
        var (handler, opened, _) = Make(new FakeHttp(HttpStatusCode.OK, ""));
        var result = await handler.ExecuteAsync(new SearchYouTubeArgs { Query = "x", Browser = "netscape" }, CancellationToken.None);

        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task DictionaryArgsFromMatcher_AreAccepted()
    {
        var (handler, opened, _) = Make(new FakeHttp(HttpStatusCode.OK, ResultsPage));
        var result = await handler.ExecuteAsync(
            new Dictionary<string, object> { ["Query"] = "q", ["Play"] = true, ["Browser"] = "brave", ["url"] = "ignored" },
            CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal("https://www.youtube.com/watch?v=abc_DEF-123", opened.Single().Url);
    }

    [Fact]
    public void ExtractFirstVideo_NoVideos_ReturnsNull()
    {
        Assert.Null(SearchYouTubeHandler.ExtractFirstVideo("<html>consent page</html>"));
    }

    [Theory]
    [InlineData("https://www.google.com/search?q=best%20laptops", "brave", "Searched Google for \"best laptops\" in Brave.")]
    [InlineData("https://github.com/", "chrome", "Opened github.com in Chrome.")]
    [InlineData("https://www.bbc.co.uk/news", null, "Opened bbc.co.uk.")]
    [InlineData("https://example.com", "edge", "Opened example.com in Edge.")]
    public void OpenUrlReply_SaysWhatWasOpened(string url, string? browser, string expected)
    {
        Assert.Equal(expected, OpenUrlHandler.Describe(new Uri(url), browser));
    }
}
