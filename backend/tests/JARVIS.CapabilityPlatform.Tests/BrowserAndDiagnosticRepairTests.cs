using System.Text.Json;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

[Collection("BrowserFormStaging")]
public sealed class BrowserAndDiagnosticRepairTests
{
    [Theory]
    [InlineData(true, CapabilityResultOutcome.Success)]
    [InlineData(false, CapabilityResultOutcome.Failure)]
    public async Task BrowserResultControlsWhetherVisibleFillCanBeClaimed(bool verified, CapabilityResultOutcome expected)
    {
        var session = new BrowserSessionStore();
        var url = new Uri("https://example.test/form");
        session.Remember(new BrowserPage(url, "<form></form>", DateTimeOffset.UtcNow));
        var bridge = new BrowserBridge(verified);
        var handler = new FillWebFormHandler(session, NullLogger<FillWebFormHandler>.Instance, bridge);
        FillWebFormHandler.Staged.Clear();
        var result = await handler.ExecuteAsync(new FillWebFormArgs { Fields = new() { ["label"] = "fixture" } }, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(url, bridge.Page);
        if (verified)
        {
            Assert.True(JsonSerializer.SerializeToElement(result.OutputPayload).GetProperty("visibleFieldsFilled").GetBoolean());
            Assert.Equal("fixture", FillWebFormHandler.Staged["label"]);
        }
        else
        {
            Assert.Contains("No such field.", result.FailureMessage);
            Assert.Empty(FillWebFormHandler.Staged);
        }
    }

    [Fact]
    public async Task ExtractionWaitsForTheNewPageInsteadOfReadingThePreviousOne()
    {
        var session = new BrowserSessionStore();
        session.Remember(new BrowserPage(new Uri("https://example.test/old"), "old page", DateTimeOffset.UtcNow));
        var transport = new GatedPage();
        using var http = new HttpClient(transport);
        var navigate = new NavigateBrowserHandler(session, NullLogger<NavigateBrowserHandler>.Instance, http, _ => true);
        var extract = new ExtractPageContentHandler(session, NullLogger<ExtractPageContentHandler>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await navigate.ExecuteAsync(new NavigateBrowserArgs { Url = "https://example.test/new" }, deadline.Token);
        await transport.Entered.Task.WaitAsync(deadline.Token);

        var pending = extract.ExecuteAsync(new ExtractPageContentArgs(), deadline.Token);
        try { Assert.False(pending.IsCompleted); }
        finally { transport.Release.TrySetResult(); }
        var result = await pending;
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal("new page", JsonSerializer.SerializeToElement(result.OutputPayload).GetProperty("text").GetString());
    }

    private sealed class GatedPage : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("new page"), RequestMessage = request };
        }
    }

    [Fact]
    public void FillArguments_AcceptTicksAndSeveralChoicesAsTheAiSendsThem()
    {
        var args = JsonSerializer.Deserialize<FillWebFormArgs>(
            """{"fields":{"agree":true,"topping":["bacon","cheese"],"count":2,"size":"medium"}}""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(new Dictionary<string, string> { ["agree"] = "yes", ["topping"] = "bacon, cheese", ["count"] = "2", ["size"] = "medium" }, args.Fields);
    }

    [Fact]
    public async Task NavigationInvalidatesPreviouslyStagedFormValues()
    {
        var session = new BrowserSessionStore();
        session.Remember(new BrowserPage(new Uri("https://example.test/old"), "", DateTimeOffset.UtcNow));
        var fill = new FillWebFormHandler(session, NullLogger<FillWebFormHandler>.Instance);
        await fill.ExecuteAsync(new FillWebFormArgs { Fields = new() { ["label"] = "fixture" } }, CancellationToken.None);
        session.Remember(new BrowserPage(new Uri("https://example.test/new"), "", DateTimeOffset.UtcNow));

        var submit = new SubmitWebFormHandler(session, NullLogger<SubmitWebFormHandler>.Instance);
        var result = await submit.ExecuteAsync(new SubmitWebFormArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NoAuthorizedScope, result.FailureCause);
    }

    [Fact]
    public async Task DiagnosticExportReadsRealFilteredLogMetadataAndOmitsPrivateDetails()
    {
        var directory = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", $"jarvis-diag-test-{Guid.NewGuid():N}")).FullName;
        try
        {
            var day = new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Local);
            File.WriteAllLines(Path.Combine(directory, "jarvis-20260502.log"),
            [
                "10:15:34.125 ERR ProbeModule: [QA-AUDIT] password=synthetic-secret",
                "stack synthetic-secret",
                "10:15:34.126 INF OtherModule: [IGNORE-MODULE] other text",
                "10:17:34.125 INF ProbeModule: [IGNORE-TIME] other text"
            ]);
            var path = Path.Combine(directory, "output.json");
            var handler = new ExportDiagnosticLogsHandler(directory, NullLogger<ExportDiagnosticLogsHandler>.Instance);
            var result = await handler.ExecuteAsync(new ExportDiagnosticLogsArgs
            {
                OutputPath = path, ModuleFilter = ["ProbeModule"],
                StartTime = new DateTimeOffset(day.AddHours(10)),
                EndTime = new DateTimeOffset(day.AddHours(10).AddMinutes(16))
            }, CancellationToken.None);

            Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("synthetic-secret", text);
            using var doc = JsonDocument.Parse(text);
            var entry = Assert.Single(doc.RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal("ProbeModule", entry.GetProperty("module").GetString());
            Assert.Equal("[QA-AUDIT] [details redacted]", entry.GetProperty("message").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class BrowserBridge(bool verified) : IBrowserFormBridge
    {
        public string? PairingToken => null;
        public bool IsPaired => false;
        public Task<BrowserPageText?> ReadPageAsync(Uri expectedPage, int maxChars, CancellationToken ct) => Task.FromResult<BrowserPageText?>(null);
        public Uri? Page { get; private set; }

        public Task<BrowserFormFill?> FillVisibleFieldsAsync(Uri expectedPage, Dictionary<string, string> fields, CancellationToken ct)
        {
            Page = expectedPage;
            return Task.FromResult<BrowserFormFill?>(new(verified, verified ? null : "No such field."));
        }

        public Task<BrowserFormSubmission?> SubmitFormAsync(Uri expectedPage, Dictionary<string, string> fields,
            Uri? expectedAction, CancellationToken ct) => Task.FromResult<BrowserFormSubmission?>(null);
    }
}
