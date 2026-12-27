using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Hand-rolled fake for IEntityContextTracker.
/// Returns a scripted list of entities for Query calls.
/// </summary>
internal sealed class FakeEntityContextTracker : IEntityContextTracker
{
    private readonly List<EntityReference> _entities = [];

    public void AddEntity(Guid sessionId, string identifier, EntityType type)
    {
        _entities.Add(new EntityReference
        {
            SessionId     = sessionId,
            Type          = type,
            Identifier    = identifier,
            CapabilityId  = CapabilityId.LaunchApplication,
            PrivacyTier   = PrivacyTier.Internal,
            TrackedAt     = DateTimeOffset.UtcNow,
            CorrelationId = CorrelationId.New()
        });
    }

    public Task TrackEntityAsync(
        Guid sessionId, CapabilityId capabilityId,
        object? outputPayload, CorrelationId correlationId,
        CancellationToken ct = default) => Task.CompletedTask;

    public IReadOnlyList<EntityReference> Query(
        Guid sessionId, EntityType? typeFilter = null, int limit = 5)
    {
        return _entities
            .Where(e => e.SessionId == sessionId)
            .Where(e => typeFilter is null || e.Type == typeFilter)
            .Take(limit)
            .ToList();
    }

    public void ClearSession(Guid sessionId) => _entities.RemoveAll(e => e.SessionId == sessionId);
}

/// <summary>
/// Unit tests for PronounResolver — pronoun detection and entity resolution.
/// </summary>
public sealed class PronounResolverTests
{
    private static readonly PronounResolver Resolver =
        new(NullLogger<PronounResolver>.Instance);

    private static FakeEntityContextTracker MakeTracker(
        Guid sessionId, string identifier, EntityType type)
    {
        var tracker = new FakeEntityContextTracker();
        tracker.AddEntity(sessionId, identifier, type);
        return tracker;
    }

    // ── Singular pronoun resolution ───────────────────────────────────────────

    [Fact]
    public void TryResolve_SingularPronoun_ReplacesWithEntity()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("close it", sid, tracker);

        Assert.Equal("close notepad.exe", result);
    }

    [Fact]
    public void TryResolve_SingularPronoun_This_ReplacesWithEntity()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("close this", sid, tracker);

        Assert.Equal("close notepad.exe", result);
    }

    [Fact]
    public void TryResolve_SingularPronoun_That_ReplacesWithEntity()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("minimize that", sid, tracker);

        Assert.Equal("minimize notepad.exe", result);
    }

    // ── Plural pronoun resolution ─────────────────────────────────────────────

    [Fact]
    public void TryResolve_PluralPronoun_ExpandsToCompound()
    {
        var sid = Guid.NewGuid();
        var tracker = new FakeEntityContextTracker();
        tracker.AddEntity(sid, "notepad.exe", EntityType.Window);
        tracker.AddEntity(sid, "chrome.exe", EntityType.Window);

        // Query returns most-recently-added first in this fake
        // The plural expansion joins all: "close notepad.exe and close chrome.exe"
        var result = Resolver.TryResolve("close them", sid, tracker);

        Assert.Contains("notepad.exe", result);
        Assert.Contains("chrome.exe", result);
        Assert.Contains(" and ", result);
    }

    // ── No entity in context ──────────────────────────────────────────────────

    [Fact]
    public void TryResolve_NoEntityInContext_ReturnsOriginal()
    {
        var sid = Guid.NewGuid();
        var tracker = new FakeEntityContextTracker(); // empty

        var result = Resolver.TryResolve("close it", sid, tracker);

        Assert.Equal("close it", result);
    }

    // ── Word-boundary safety ──────────────────────────────────────────────────

    [Fact]
    public void TryResolve_WordBoundarySafety_CloseDoesNotMatchDisclose()
    {
        // "disclose it" should still have "it" resolved (the word 'it' is standalone),
        // but "close" verb detection uses word-boundary matching.
        // The pronoun "it" is still standalone, so type inference fires — "disclose" 
        // does not contain the standalone word "close".
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        // "disclose it" — "close" is NOT a standalone word here (it's "dis-close")
        // So type inference returns null (no verb match), and tracker queries all types.
        // Tracker has Window entity, so it resolves "it" → "notepad.exe".
        var result = Resolver.TryResolve("disclose it", sid, tracker);

        // Should still resolve "it" because it's a standalone word, 
        // but with null type filter (no verb match), query returns the Window entity
        Assert.Equal("disclose notepad.exe", result);
    }

    [Fact]
    public void TryResolve_CloseVerb_InfersWindowType()
    {
        var sid = Guid.NewGuid();
        var tracker = new FakeEntityContextTracker();
        tracker.AddEntity(sid, @"C:\test.txt", EntityType.File); // file entity
        tracker.AddEntity(sid, "notepad.exe", EntityType.Window); // window entity

        // "close it" → infers Window type → resolves to window entity, not file
        var result = Resolver.TryResolve("close it", sid, tracker);

        Assert.Equal("close notepad.exe", result);
    }

    // ── Pronoun as first word ─────────────────────────────────────────────────

    [Fact]
    public void TryResolve_PronounAsFirstWord_ReturnsOriginal()
    {
        // "it is on the desktop" — "it" is first word, no verb before it for plural expansion.
        // For singular, it still tries to resolve "it" (it appears as standalone word).
        // But with no window entity (null type from ambiguous context), it should still
        // query the tracker. If tracker has something it resolves; if not, returns original.
        var sid = Guid.NewGuid();
        var tracker = new FakeEntityContextTracker(); // empty

        var result = Resolver.TryResolve("it is on the desktop", sid, tracker);

        // No entity in context → original returned unchanged
        Assert.Equal("it is on the desktop", result);
    }

    // ── Ambiguous type (no verb match) ────────────────────────────────────────

    [Fact]
    public void TryResolve_AmbiguousType_QueriesAllTypes()
    {
        // "show it" has no verb that maps to a specific entity type
        // → null type filter → queries all types → takes most recent
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Application);

        var result = Resolver.TryResolve("show it", sid, tracker);

        // "show" doesn't map to Window/File/Folder → null type → returns Application entity
        Assert.Equal("show notepad.exe", result);
    }

    // ── Entity type inference ─────────────────────────────────────────────────

    [Fact]
    public void InferEntityTypeFromCommand_CloseVerb_InfersWindow()
    {
        var sid = Guid.NewGuid();
        var tracker = new FakeEntityContextTracker();
        tracker.AddEntity(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("close it", sid, tracker);

        // "close" → Window type inferred → resolves to Window entity
        Assert.Equal("close notepad.exe", result);
    }

    [Fact]
    public void InferEntityTypeFromCommand_MinimizeVerb_InfersWindow()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "calc.exe", EntityType.Window);

        var result = Resolver.TryResolve("minimize it", sid, tracker);

        Assert.Equal("minimize calc.exe", result);
    }

    [Fact]
    public void InferEntityTypeFromCommand_DeleteVerb_InfersFile()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, @"C:\temp\test.txt", EntityType.File);

        var result = Resolver.TryResolve("delete it", sid, tracker);

        Assert.Equal(@"delete C:\temp\test.txt", result);
    }

    [Fact]
    public void InferEntityTypeFromCommand_DeleteFolderVerb_InfersFolder()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, @"C:\temp\myfolder", EntityType.Folder);

        var result = Resolver.TryResolve("delete this folder", sid, tracker);

        Assert.Equal(@"delete C:\temp\myfolder folder", result);
    }

    [Fact]
    public void InferEntityTypeFromCommand_KillVerb_InfersProcess()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Process);

        var result = Resolver.TryResolve("kill it", sid, tracker);

        Assert.Equal("kill notepad.exe", result);
    }

    // ── Empty / null input ────────────────────────────────────────────────────

    [Fact]
    public void TryResolve_EmptyInput_ReturnsEmpty()
    {
        var sid = Guid.NewGuid();
        var tracker = new FakeEntityContextTracker();

        var result = Resolver.TryResolve(string.Empty, sid, tracker);

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void TryResolve_WhitespaceInput_ReturnsWhitespace()
    {
        var sid = Guid.NewGuid();
        var tracker = new FakeEntityContextTracker();

        var result = Resolver.TryResolve("   ", sid, tracker);

        Assert.Equal("   ", result);
    }

    // ── No pronoun in input ───────────────────────────────────────────────────

    [Fact]
    public void TryResolve_NoPronoun_ReturnsOriginal()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("close notepad", sid, tracker);

        Assert.Equal("close notepad", result);
    }

    // ── Copula guard tests (FEAT-CTX-001 follow-up) ───────────────────────────

    [Fact]
    public void TryResolve_CopulaConstruction_ItIsOpen_SkipsResolution()
    {
        // "it is already open" — pronoun is subject + copula verb: skip resolution
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("it is already open", sid, tracker);

        Assert.Equal("it is already open", result);
    }

    [Fact]
    public void TryResolve_CopulaConstruction_ThatIsFine_SkipsResolution()
    {
        // "that is fine" — pronoun is subject + copula verb: skip resolution
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("that is fine", sid, tracker);

        Assert.Equal("that is fine", result);
    }

    [Fact]
    public void TryResolve_ActionVerb_CloseIt_StillResolves()
    {
        // "close it" — pronoun is object (not subject+copula): resolution should proceed
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);

        var result = Resolver.TryResolve("close it", sid, tracker);

        Assert.Equal("close notepad.exe", result);
    }

    // "this window" is the window on screen now, not the last window JARVIS touched.
    [Theory]
    [InlineData("snap this window to the right")]
    [InlineData("minimize this window")]
    [InlineData("close this tab")]
    public void TryResolve_ThisWindow_IsTheCurrentOne_NotResolved(string input)
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "Untitled - Paint", EntityType.Window);
        Assert.Equal(input, Resolver.TryResolve(input, sid, tracker));
    }

    [Fact]
    public void TryResolve_ThatWindow_StillRefersBack()
    {
        var sid = Guid.NewGuid();
        var tracker = MakeTracker(sid, "notepad.exe", EntityType.Window);
        Assert.NotEqual("minimize that window", Resolver.TryResolve("minimize that window", sid, tracker));
    }
}
