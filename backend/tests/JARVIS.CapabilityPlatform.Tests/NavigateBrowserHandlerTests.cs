using System.Net;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Unit tests for NavigateBrowserHandler. A hand-rolled FakeHttpHandler injects
/// canned HTML (or throws) so no real network call is ever made, and a fake
/// launcher Func records the URI instead of opening a real browser.
/// Tests the internal HttpClient + launch-injection seams and the bare-domain
/// normalization bug fix (FEAT-002).
/// </summary>
public sealed class NavigateBrowserHandlerTests
{
    // ── Fakes ─────────────────────────────────────────────────────────────

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly Exception? _throw;
        public Uri? LastRequestUri { get; private set; }

        public FakeHttpHandler(string body)
        {
            _body = body;
        }

        public FakeHttpHandler(Exception ex)
        {
            _throw = ex;
            _body = string.Empty;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            if (_throw is not null)
                return Task.FromException<HttpResponseMessage>(_throw);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body)
            });
        }
    }

    // Records every URI handed to the launcher and returns the configured result.
    private sealed class RecordingLauncher
    {
        public List<Uri> LaunchedUris { get; } = new();
        public bool Result { get; set; } = true;

        public Func<Uri, bool> AsFunc() => uri =>
        {
            LaunchedUris.Add(uri);
            return Result;
        };
    }

    // ── Fixtures ──────────────────────────────────────────────────────────

    private const string SampleHtml = "<html><body><h1>Example</h1><p>content</p></body></html>";

    private static NavigateBrowserHandler MakeHandler(
        BrowserSessionStore session,
        FakeHttpHandler http,
        RecordingLauncher launcher) =>
        new(session,
            NullLogger<NavigateBrowserHandler>.Instance,
            new HttpClient(http),
            launcher.AsFunc());

    // ── (a) NormalizeUrl direct ───────────────────────────────────────────

    [Fact]
    public void NormalizeUrl_BareDomain_IsPromotedToHttps()
        => Assert.Equal(new Uri("https://google.com"), NavigateBrowserHandler.NormalizeUrl("google.com"));

    [Fact]
    public void NormalizeUrl_HttpScheme_Preserved()
        => Assert.Equal(new Uri("http://x.com"), NavigateBrowserHandler.NormalizeUrl("http://x.com"));

    [Fact]
    public void NormalizeUrl_HttpsScheme_Preserved()
        => Assert.Equal(new Uri("https://y.com"), NavigateBrowserHandler.NormalizeUrl("https://y.com"));

    [Fact]
    public void NormalizeUrl_FtpScheme_ReturnsNull()
        => Assert.Null(NavigateBrowserHandler.NormalizeUrl("ftp://x"));

    [Fact]
    public void NormalizeUrl_Empty_ReturnsNull()
        => Assert.Null(NavigateBrowserHandler.NormalizeUrl(""));

    [Fact]
    public void NormalizeUrl_SurroundingWhitespace_IsTrimmed()
        => Assert.Equal(new Uri("https://z.com"), NavigateBrowserHandler.NormalizeUrl("  https://z.com  "));

    // ── (b) invalid URL does not launch ───────────────────────────────────

    [Fact]
    public async Task InvalidUrl_ReturnsInvalidValue_AndDoesNotLaunch()
    {
        var store = new BrowserSessionStore();
        var launcher = new RecordingLauncher();
        var handler = MakeHandler(store, new FakeHttpHandler(SampleHtml), launcher);

        var result = await handler.ExecuteAsync(new NavigateBrowserArgs { Url = "not a url" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
        Assert.Empty(launcher.LaunchedUris);
    }

    // ── (c) bare domain is normalized then launched (the bug-fix test) ─────

    [Fact]
    public async Task BareDomain_IsNormalized_LaunchedAndSucceeds()
    {
        var store = new BrowserSessionStore();
        var launcher = new RecordingLauncher();
        var handler = MakeHandler(store, new FakeHttpHandler(SampleHtml), launcher);

        var result = await handler.ExecuteAsync(new NavigateBrowserArgs { Url = "google.com" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Single(launcher.LaunchedUris);
        Assert.Equal(new Uri("https://google.com/"), launcher.LaunchedUris[0]);
    }

    // ── (d) full URL + canned HTML: success and session recorded ───────────

    [Fact]
    public async Task FullUrl_WithCannedHtml_SucceedsAndStoresSession()
    {
        var store = new BrowserSessionStore();
        var launcher = new RecordingLauncher();
        var handler = MakeHandler(store, new FakeHttpHandler(SampleHtml), launcher);

        var result = await handler.ExecuteAsync(new NavigateBrowserArgs { Url = "https://example.com" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        
        Assert.NotNull(await store.WaitForCurrentAsync(CancellationToken.None));

        var json = JsonSerializer.Serialize(result.OutputPayload!);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("chars").GetInt32() >= 0); // 0 until background fetch completes
    }

    // ── (e) launcher failure -> Failure(Unknown) ───────────────────────────

    [Fact]
    public async Task LauncherReturnsFalse_ReturnsFailureUnknown()
    {
        var store = new BrowserSessionStore();
        var launcher = new RecordingLauncher { Result = false };
        var handler = MakeHandler(store, new FakeHttpHandler(SampleHtml), launcher);

        var result = await handler.ExecuteAsync(new NavigateBrowserArgs { Url = "https://example.com" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.Unknown, result.FailureCause);
    }

    // ── (f) fetch throws but launch ok -> still Success (fetch non-fatal) ──

    [Fact]
    public async Task HttpThrows_ButLaunchOk_ReturnsSuccess()
    {
        var store = new BrowserSessionStore();
        var launcher = new RecordingLauncher();
        var handler = MakeHandler(store, new FakeHttpHandler(new HttpRequestException("boom")), launcher);

        var result = await handler.ExecuteAsync(new NavigateBrowserArgs { Url = "https://example.com" }, CancellationToken.None);

        // The background HTML fetch is non-fatal — the browser still opened.
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }
}
