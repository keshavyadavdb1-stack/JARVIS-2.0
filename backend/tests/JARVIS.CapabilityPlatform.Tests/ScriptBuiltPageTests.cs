using System.Text.Json;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>Reading a page that only its scripts write (Batch 7E, dynamic page extraction).</summary>
public sealed class ScriptBuiltPageTests
{
    private const string ScriptPage =
        "<html><head><title>Fixture app</title><style>p{}</style></head><body><noscript>Enable scripts</noscript><div id=app></div><script>render()</script></body></html>";

    private sealed class Bridge(BrowserPageText? answer, bool paired = true, Exception? error = null) : IBrowserFormBridge
    {
        public Uri? Asked { get; private set; }
        public string? PairingToken => null;
        public bool IsPaired => paired;
        public Task<BrowserPageText?> ReadPageAsync(Uri expectedPage, int maxChars, CancellationToken ct)
        {
            Asked = expectedPage;
            return error is null ? Task.FromResult(answer) : Task.FromException<BrowserPageText?>(error);
        }
        public Task<BrowserFormFill?> FillVisibleFieldsAsync(Uri expectedPage, Dictionary<string, string> fields, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<BrowserFormSubmission?> SubmitFormAsync(Uri expectedPage, Dictionary<string, string> fields, Uri? expectedAction, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static BrowserSessionStore At(string html)
    {
        var session = new BrowserSessionStore();
        session.Remember(new(new Uri("https://example.test/app"), html, DateTimeOffset.UtcNow));
        return session;
    }

    /// <summary>Assesses the risk the way the policy does, then runs the handler.</summary>
    private static async Task<(RiskTier Risk, string Text, string? Note)> ReadAsync(BrowserSessionStore session, Bridge bridge)
    {
        var risk = ExtractPageContentHandler.MetadataFor(session, bridge).RiskAssessment!(new ExtractPageContentArgs());
        return await RunAsync(session, bridge, risk);
    }

    private static async Task<(RiskTier Risk, string Text, string? Note)> RunAsync(BrowserSessionStore session, Bridge bridge, RiskTier risk)
    {
        var result = await new ExtractPageContentHandler(session, NullLogger<ExtractPageContentHandler>.Instance, bridge)
            .ExecuteAsync(new ExtractPageContentArgs(), CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(result.OutputPayload));
        return (risk, payload.RootElement.GetProperty("text").GetString()!, payload.RootElement.GetProperty("note").GetString());
    }

    [Fact]
    public async Task ScriptBuiltPage_IsReadFromThePairedBrowser_WithApproval()
    {
        var bridge = new Bridge(new("Rendered 9931"));
        var read = await ReadAsync(At(ScriptPage), bridge);

        Assert.Equal((RiskTier.Medium, "Rendered 9931", null), read);
        Assert.Equal("https://example.test/app", bridge.Asked!.AbsoluteUri);
    }

    [Theory]
    [InlineData("<html><body><p>Short static page</p></body></html>")]
    [InlineData(null)]
    public async Task PageWithItsOwnText_NeverTouchesTheBrowser_AndStaysLowRisk(string? html)
    {
        html ??= $"<html><body><article>{string.Concat(Enumerable.Repeat("orchard ", 40))}</article><script>x()</script></body></html>";
        var bridge = new Bridge(new("signed-in text"));
        var read = await ReadAsync(At(html), bridge);

        Assert.Equal(RiskTier.Low, read.Risk);
        Assert.Null(read.Note);
        Assert.DoesNotContain("signed-in", read.Text);
        Assert.Null(bridge.Asked);
    }

    [Fact]
    public async Task WithoutAPairedBrowser_TheReplySaysWhatIsMissing()
    {
        var bridge = new Bridge(null, paired: false);
        var read = await ReadAsync(At(ScriptPage), bridge);

        Assert.Equal(RiskTier.Low, read.Risk);
        Assert.Contains("Fixture app", read.Text);
        Assert.Contains("Pair your browser", read.Note);
        Assert.Null(bridge.Asked);
    }

    [Fact]
    public async Task AReadThatWasNotAuthorizedForTheBrowser_DoesNotUseIt()
    {
        // A page with its own text was assessed, then a script-built page replaced it.
        var session = At("<html><body>Static</body></html>");
        var bridge = new Bridge(new("signed-in text"));
        Assert.Equal(RiskTier.Low, ExtractPageContentHandler.MetadataFor(session, bridge).RiskAssessment!(new ExtractPageContentArgs()));
        session.Remember(new(new Uri("https://example.test/app"), ScriptPage, DateTimeOffset.UtcNow));

        var read = await RunAsync(session, bridge, RiskTier.Low);

        Assert.Null(bridge.Asked);
        Assert.DoesNotContain("signed-in", read.Text);
    }

    [Fact]
    public async Task APageStillLoading_AsksBeforeTheBrowserCouldBeRead()
    {
        var session = new BrowserSessionStore();
        var page = new TaskCompletionSource<BrowserPage?>();
        Assert.True(session.TryStartNavigation(() => true, () => page.Task));
        var bridge = new Bridge(new("Rendered"));

        Assert.Equal(RiskTier.Medium, ExtractPageContentHandler.MetadataFor(session, bridge).RiskAssessment!(new ExtractPageContentArgs()));
        page.SetResult(new(new Uri("https://example.test/app"), ScriptPage, DateTimeOffset.UtcNow));
        Assert.Equal("Rendered", (await RunAsync(session, bridge, RiskTier.Medium)).Text);
    }

    [Fact]
    public async Task AFailedRead_KeepsTheDownloadAndSaysSo()
    {
        Assert.Contains("didn't answer", (await ReadAsync(At(ScriptPage), new Bridge(null, error: new TimeoutException()))).Note);
        Assert.Contains("Keep that page in front", (await ReadAsync(At(ScriptPage), new Bridge(new(null, Error: "Keep that page in front.")))).Note);
        Assert.Contains("shows no text", (await ReadAsync(At(ScriptPage), new Bridge(new("")))).Note);
        Assert.Contains("first part", (await ReadAsync(At(ScriptPage), new Bridge(new("Long", Truncated: true)))).Note);
    }

    [Fact]
    public void TheApprovalNamesTheSiteAndWhatIsRead()
    {
        var details = new ActionApprovalDetails(At(ScriptPage)).Describe(CapabilityId.ExtractPageContent, null);
        Assert.Contains("https://example.test", details);
        Assert.Contains("signed in", details);
    }
}
