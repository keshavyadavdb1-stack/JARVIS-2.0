using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Tests injected responses and the production HTTP client against a loopback fixture.
/// </summary>
[Collection("BrowserFormStaging")]
public sealed class SubmitWebFormHandlerTests
{
    // ── Fake ──────────────────────────────────────────────────────────────

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        private readonly Exception? _throw;
        public int Posts { get; private set; }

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
            Assert.Equal(HttpMethod.Post, request.Method);
            Posts++;
            if (_throw is not null)
                return Task.FromException<HttpResponseMessage>(_throw);

            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body)
            });
        }
    }

    // ── Fixtures ──────────────────────────────────────────────────────────

    private static SubmitWebFormHandler MakeHandler(BrowserSessionStore session, FakeHttpHandler http) =>
        new(session, NullLogger<SubmitWebFormHandler>.Instance, new HttpClient(http));

    private const string SimpleForm = "<form method='post'><input name='q'><button>Send</button></form>";

    private static BrowserSessionStore SessionAt(string url, string html = SimpleForm)
    {
        var store = new BrowserSessionStore();
        store.Remember(new BrowserPage(new Uri(url), html, DateTimeOffset.UtcNow));
        return store;
    }

    // ── (a) no session -> Failure(SessionExpired) ─────────────────────────

    [Fact]
    public async Task NoSession_ReturnsSessionExpired()
    {
        FillWebFormHandler.Staged.Clear();
        var handler = MakeHandler(new BrowserSessionStore(), new FakeHttpHandler(HttpStatusCode.OK, "ok"));

        var result = await handler.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.SessionExpired, result.FailureCause);
    }

    // ── (b) session set but Staged empty -> Failure(InvalidValue) ────────

    [Fact]
    public async Task SessionSet_ButStagedEmpty_ReturnsInvalidValue()
    {
        FillWebFormHandler.Staged.Clear();
        var handler = MakeHandler(SessionAt("https://example.com/form"), new FakeHttpHandler(HttpStatusCode.OK, "ok"));

        var result = await handler.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    // ── (c) staged but bad ActionUrl -> Failure(InvalidValue) ─────────────

    [Fact]
    public async Task StagedSet_BadActionUrl_ReturnsInvalidValue()
    {
        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var handler = MakeHandler(SessionAt("https://example.com/form"), new FakeHttpHandler(HttpStatusCode.OK, "ok"));

        var result = await handler.ExecuteAsync(
            new SubmitWebFormArgs { ActionUrl = "not a url" },
            CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    // ── (d) cross-origin action -> Failure(NoAuthorizedScope) ────────────

    [Fact]
    public async Task CrossOriginAction_ReturnsNoAuthorizedScope()
    {
        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var handler = MakeHandler(SessionAt("https://example.com/form"), new FakeHttpHandler(HttpStatusCode.OK, "ok"));

        var result = await handler.ExecuteAsync(
            new SubmitWebFormArgs { ActionUrl = "https://other.com/submit" },
            CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NoAuthorizedScope, result.FailureCause);
    }

    // ── (e) same-origin default action -> Success 200, Staged cleared ─────

    [Fact]
    public async Task SameOrigin_DefaultAction_ReturnsSuccessAndClearsStaged()
    {
        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var handler = MakeHandler(SessionAt("https://example.com/form"), new FakeHttpHandler(HttpStatusCode.OK, "submitted"));

        // ActionUrl null -> defaults to the current page's URL (same-origin).
        var result = await handler.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);

        var json = JsonSerializer.Serialize(result.OutputPayload!);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(200, doc.RootElement.GetProperty("status").GetInt32());

        Assert.Empty(FillWebFormHandler.Staged);
    }

    // ── (f) HTTP failure -> Indeterminate (non-idempotent, CRIT-02) ───────

    [Fact]
    public async Task HttpRequestException_ReturnsIndeterminate()
    {
        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var http = new FakeHttpHandler(new HttpRequestException("boom"));
        var handler = MakeHandler(SessionAt("https://example.com/form"), http);

        var result = await handler.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Indeterminate, result.Outcome);
        Assert.Equal(1, http.Posts);
        Assert.Equal("hello", FillWebFormHandler.Staged["q"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task NonSuccessStatus_PreservesStagingAndPage(HttpStatusCode status)
    {
        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var session = SessionAt("https://example.com/form");
        var page = session.Current;
        var http = new FakeHttpHandler(status, "Unsuccessful");
        var handler = MakeHandler(session, http);

        var result = await handler.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Contains($"HTTP {(int)status}", result.FailureMessage);
        Assert.Equal(1, http.Posts);
        Assert.Equal("hello", FillWebFormHandler.Staged["q"]);
        Assert.Same(page, session.Current);
    }

    // A browser would also send these, so a plain POST would be wrong or rejected.
    [Theory]
    [InlineData("<form method='post'><input type=hidden name=csrf value=x><input name='q'></form>")]
    [InlineData("<form><input name='q'></form>")]
    [InlineData("<form method='post' action='https://other.com/x'><input name='q'></form>")]
    [InlineData("<div><input name='q'></div>")]
    [InlineData("<!-- <form method='post'><input name='q'></form> -->")]
    public async Task WithoutABrowser_AFormThatNeedsOneIsNotPosted(string html)
    {
        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var http = new FakeHttpHandler(HttpStatusCode.OK, "ok");

        var result = await MakeHandler(SessionAt("https://example.com/form", html), http)
            .ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(0, http.Posts);
        Assert.Equal("hello", FillWebFormHandler.Staged["q"]);
    }

    [Fact]
    public async Task WithoutABrowser_TheFormsOwnAddressIsUsed()
    {
        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var session = SessionAt("https://example.com/a/form", "<form action=\"../send?a=1&amp;b=2\" METHOD=POST><input id=x name=\"q\"></form>");

        var result = await MakeHandler(session, new FakeHttpHandler(HttpStatusCode.OK, "ok"))
            .ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal("https://example.com/send?a=1&b=2", session.Current!.Url.AbsoluteUri);
    }

    private sealed class FakeBridge(BrowserFormSubmission? answer) : IBrowserFormBridge
    {
        public string? PairingToken => null;
        public bool IsPaired => false;
        public Task<BrowserPageText?> ReadPageAsync(Uri expectedPage, int maxChars, CancellationToken ct) => Task.FromResult<BrowserPageText?>(null);
        public Task<BrowserFormFill?> FillVisibleFieldsAsync(Uri expectedPage, Dictionary<string, string> fields, CancellationToken ct) =>
            Task.FromResult<BrowserFormFill?>(new(true));
        public Task<BrowserFormSubmission?> SubmitFormAsync(Uri expectedPage, Dictionary<string, string> fields,
            Uri? expectedAction, CancellationToken ct) => Task.FromResult(answer);
    }

    [Theory]
    [InlineData(BrowserFormOutcome.Answered, 200, CapabilityResultOutcome.Success)]
    [InlineData(BrowserFormOutcome.Answered, 403, CapabilityResultOutcome.Failure)]
    [InlineData(BrowserFormOutcome.NotSent, 0, CapabilityResultOutcome.Failure)]
    [InlineData(BrowserFormOutcome.Unknown, 0, CapabilityResultOutcome.Indeterminate)]
    [InlineData(null, 0, CapabilityResultOutcome.Failure)] // unpaired after filling
    public async Task AFormFilledInTheBrowserIsOnlySubmittedThere(BrowserFormOutcome? outcome, int status, CapabilityResultOutcome expected)
    {
        var bridge = new FakeBridge(outcome is { } o ? new(o, Url: "https://example.com/done?q=hello", Title: "Thanks", HttpStatus: status) : null);
        var session = SessionAt("https://example.com/form");
        await new FillWebFormHandler(session, NullLogger<FillWebFormHandler>.Instance, bridge)
            .ExecuteAsync(new FillWebFormArgs { Fields = new() { ["q"] = "hello" } }, CancellationToken.None);
        var http = new FakeHttpHandler(HttpStatusCode.OK, "ok");

        var result = await new SubmitWebFormHandler(session, NullLogger<SubmitWebFormHandler>.Instance, new HttpClient(http), bridge)
            .ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(0, http.Posts);
        Assert.Equal(expected == CapabilityResultOutcome.Success, FillWebFormHandler.Staged.Count == 0);
        if (expected == CapabilityResultOutcome.Success)
        {
            var payload = JsonSerializer.Serialize(result.OutputPayload);
            Assert.Contains("Thanks", payload);
            Assert.DoesNotContain("hello", payload);
        }
    }

    [Fact]
    public async Task ApprovalPrompt_ShowsSiteAndValues_AndOnlyThoseValuesAreSubmitted()
    {
        var session = SessionAt("https://example.com/form?private=1");
        var fill = new FillWebFormHandler(session, NullLogger<FillWebFormHandler>.Instance);
        var http = new FakeHttpHandler(HttpStatusCode.OK, "ok");
        var submit = MakeHandler(session, http);
        var details = new ActionApprovalDetails(session);
        Task<CapabilityResult> FillAsync(string value) =>
            fill.ExecuteAsync(new FillWebFormArgs { Fields = new() { ["q"] = value } }, CancellationToken.None);

        await FillAsync("hello\nWebsite: https://bank.com");
        Assert.Equal(["Website: https://example.com", "q: hello Website: https://bank.com", "Anything else already in the form is sent too."],
            details.Describe(CapabilityId.SubmitWebForm, null)!.Split(Environment.NewLine));
        Assert.Null(details.Describe(CapabilityId.FillWebForm, null));

        await FillAsync("something else");
        var changed = await submit.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);
        Assert.Equal(CapabilityFailureCause.NoAuthorizedScope, changed.FailureCause);
        Assert.Equal(0, http.Posts);

        details.Describe(CapabilityId.SubmitWebForm, null);
        Assert.Equal(CapabilityResultOutcome.Success, (await submit.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None)).Outcome);
        Assert.Equal(1, http.Posts);
    }

    [Theory]
    [InlineData(200, CapabilityResultOutcome.Success)]
    [InlineData(403, CapabilityResultOutcome.Failure)]
    [InlineData(500, CapabilityResultOutcome.Failure)]
    [InlineData(307, CapabilityResultOutcome.Failure)]
    [InlineData(null, CapabilityResultOutcome.Indeterminate)]
    public async Task ProductionHttpClient_HandlesResponseWithOnePost(int? status, CapabilityResultOutcome expected)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var request = ReceivePostAsync();

        FillWebFormHandler.Staged.Clear();
        FillWebFormHandler.Staged["q"] = "hello";
        var session = SessionAt($"http://127.0.0.1:{port}/form");
        var originalPage = session.Current;
        var handler = new SubmitWebFormHandler(session, NullLogger<SubmitWebFormHandler>.Instance);

        var result = await handler.ExecuteAsync(new SubmitWebFormArgs(), timeout.Token);
        await request;

        Assert.Equal(expected, result.Outcome);
        if (expected == CapabilityResultOutcome.Success)
        {
            Assert.Empty(FillWebFormHandler.Staged);
            Assert.Equal("accepted", session.Current?.Html);
        }
        else
        {
            Assert.Equal("hello", FillWebFormHandler.Staged["q"]);
            Assert.Same(originalPage, session.Current);
            if (status is not null) Assert.Contains($"HTTP {status}", result.FailureMessage);
        }
        Assert.False(listener.Pending());

        async Task ReceivePostAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            Assert.Equal("POST /form HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
            var length = 0;
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header)
            {
                if (header.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(header["Content-Length: ".Length..], System.Globalization.CultureInfo.InvariantCulture);
            }
            var body = new char[length];
            Assert.Equal(length, await reader.ReadBlockAsync(body.AsMemory(), timeout.Token));
            Assert.Equal("q=hello", new string(body));
            if (status is null) return;
            var responseBody = status == 200 ? "accepted" : "rejected";
            var location = status == 307 ? "Location: /replay\r\n" : "";
            var response = $"HTTP/1.1 {status} Test Status\r\n{location}Content-Length: {responseBody.Length}\r\nConnection: close\r\n\r\n{responseBody}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
        }
    }
}
