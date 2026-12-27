using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Unit tests for FillWebFormHandler (CAP-BROW-003). The handler stages field
/// values into the internal static Staged dictionary against the current page
/// in a BrowserSessionStore (FEAT-002).
/// </summary>
[Collection("BrowserFormStaging")]
public sealed class FillWebFormHandlerTests
{
    private static FillWebFormHandler MakeHandler(BrowserSessionStore session) =>
        new(session, NullLogger<FillWebFormHandler>.Instance);

    private static BrowserSessionStore SessionWithPage()
    {
        var store = new BrowserSessionStore();
        store.Remember(new BrowserPage(new Uri("https://example.com/form"), "<html></html>", DateTimeOffset.UtcNow));
        return store;
    }

    // ── (a) no session -> Failure(SessionExpired) ─────────────────────────

    [Fact]
    public async Task NoSession_ReturnsSessionExpired()
    {
        FillWebFormHandler.Staged.Clear();
        var handler = MakeHandler(new BrowserSessionStore());

        var result = await handler.ExecuteAsync(
            new FillWebFormArgs { Fields = new() { { "q", "hello" } } },
            CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.SessionExpired, result.FailureCause);
    }

    // ── (b) session set but Fields null/empty -> Failure(InvalidValue) ────

    [Fact]
    public async Task SessionSet_NullFields_ReturnsInvalidValue()
    {
        FillWebFormHandler.Staged.Clear();
        var handler = MakeHandler(SessionWithPage());

        var result = await handler.ExecuteAsync(new FillWebFormArgs { Fields = null! }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task SessionSet_EmptyFields_ReturnsInvalidValue()
    {
        FillWebFormHandler.Staged.Clear();
        var handler = MakeHandler(SessionWithPage());

        var result = await handler.ExecuteAsync(new FillWebFormArgs { Fields = new() }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    // ── (c) fields staged -> Success and Staged holds the value ───────────

    [Fact]
    public async Task Fields_StagedSuccessfully()
    {
        FillWebFormHandler.Staged.Clear();
        var handler = MakeHandler(SessionWithPage());

        var result = await handler.ExecuteAsync(
            new FillWebFormArgs { Fields = new() { { "q", "hello" } } },
            CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal("hello", FillWebFormHandler.Staged["q"]);
    }
}

/// <summary>
/// Groups test classes that mutate the shared static FillWebFormHandler.Staged
/// so they run sequentially instead of in parallel — prevents cross-class races
/// on the staging dictionary.
/// </summary>
[CollectionDefinition("BrowserFormStaging")]
public sealed class BrowserFormStagingCollection { }
