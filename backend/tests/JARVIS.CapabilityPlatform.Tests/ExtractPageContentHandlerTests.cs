using System.Text.Json;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Unit tests for ExtractPageContentHandler (CAP-BROW-002). The handler reads
/// from a BrowserSessionStore, so tests drive the store directly — no HTTP or
/// browser is involved (FEAT-002).
/// </summary>
public sealed class ExtractPageContentHandlerTests
{
    private static ExtractPageContentHandler MakeHandler(BrowserSessionStore session) =>
        new(session, NullLogger<ExtractPageContentHandler>.Instance);

    // ── (a) no session -> Failure(SessionExpired) ─────────────────────────

    [Fact]
    public async Task NoSession_ReturnsSessionExpired()
    {
        var handler = MakeHandler(new BrowserSessionStore());

        var result = await handler.ExecuteAsync(new ExtractPageContentArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.SessionExpired, result.FailureCause);
    }

    // ── (b) page set -> Success with text/url/formFields ──────────────────

    [Fact]
    public async Task SessionSet_ReturnsTextUrlAndFormFields()
    {
        var store = new BrowserSessionStore();
        store.Remember(new BrowserPage(
            new Uri("https://x"),
            "<html><body>Hello world</body></html>",
            DateTimeOffset.UtcNow));
        var handler = MakeHandler(store);

        var result = await handler.ExecuteAsync(new ExtractPageContentArgs(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);

        var json = JsonSerializer.Serialize(result.OutputPayload!);
        using var doc = JsonDocument.Parse(json);
        Assert.Contains("Hello world", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal("https://x/", doc.RootElement.GetProperty("url").GetString());
        Assert.True(doc.RootElement.TryGetProperty("formFields", out _));
    }

    // ── (c) long content truncated to MaxChars ─────────────────────────────

    [Fact]
    public async Task LongContent_TruncatedToMaxChars()
    {
        var store = new BrowserSessionStore();
        var longBody = new string('a', 250);
        store.Remember(new BrowserPage(
            new Uri("https://x"),
            $"<html><body>{longBody}</body></html>",
            DateTimeOffset.UtcNow));
        var handler = MakeHandler(store);

        var result = await handler.ExecuteAsync(new ExtractPageContentArgs { MaxChars = 200 }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);

        var json = JsonSerializer.Serialize(result.OutputPayload!);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(200, doc.RootElement.GetProperty("text").GetString()!.Length);
    }
}
