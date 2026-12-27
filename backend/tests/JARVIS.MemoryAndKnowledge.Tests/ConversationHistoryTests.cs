using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Tests for Phase 4 conversational memory: IConversationHistory, IEntityMemory,
/// and IConversationContextBuilder.
/// All tests use an in-memory SQLite database.
/// </summary>
public sealed class ConversationHistoryTests : IAsyncLifetime
{
    private JarvisDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase($"file:test_{Guid.NewGuid():N}?mode=memory&cache=shared", NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        return Task.CompletedTask;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private SqliteConversationHistory MakeHistory() =>
        new(_db, NullLogger<SqliteConversationHistory>.Instance);

    private SqliteEntityMemory MakeEntityMemory() =>
        new(_db, NullLogger<SqliteEntityMemory>.Instance);

    private ConversationContextBuilder MakeBuilder(IConversationHistory? history = null) =>
        new(history ?? MakeHistory(), NullLogger<ConversationContextBuilder>.Instance);

    // ── Tests ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Add 3 turns; GetRecent(10) returns all 3 oldest-first with correct Role and Content.
    /// </summary>
    [Fact]
    public async Task AddTurn_GetRecent_ReturnsCorrectOrderedHistory()
    {
        var history   = MakeHistory();
        var sessionId = Guid.NewGuid().ToString();

        await history.AddTurnAsync(sessionId, "user",      "turn one");
        await history.AddTurnAsync(sessionId, "assistant", "turn two");
        await history.AddTurnAsync(sessionId, "user",      "turn three");

        var turns = await history.GetRecentAsync(sessionId, limit: 10);

        Assert.Equal(3, turns.Count);
        // Oldest-first order
        Assert.Equal("turn one",   turns[0].Content);
        Assert.Equal("user",       turns[0].Role);
        Assert.Equal("turn two",   turns[1].Content);
        Assert.Equal("assistant",  turns[1].Role);
        Assert.Equal("turn three", turns[2].Content);
        Assert.Equal("user",       turns[2].Role);
        // Turn indices must be ascending
        Assert.True(turns[0].TurnIndex < turns[1].TurnIndex);
        Assert.True(turns[1].TurnIndex < turns[2].TurnIndex);
    }

    /// <summary>
    /// Remember "user_name"="Alice" in sessionA; Recall returns "Alice";
    /// Recall from sessionB returns null.
    /// </summary>
    [Fact]
    public async Task EntityMemory_StoreRecall_Roundtrip()
    {
        var entityMemory = MakeEntityMemory();
        var sessionA     = Guid.NewGuid().ToString();
        var sessionB     = Guid.NewGuid().ToString();

        await entityMemory.RememberAsync("user_name", "Alice", sessionA);

        var recalledInA = await entityMemory.RecallAsync("user_name", sessionA);
        var recalledInB = await entityMemory.RecallAsync("user_name", sessionB);

        Assert.Equal("Alice", recalledInA);
        Assert.Null(recalledInB);
    }

    /// <summary>
    /// Add 5 turns with 100-char content each; BuildContextAsync(maxChars:100) returns
    /// a string of length <= 100.
    /// </summary>
    [Fact]
    public async Task ConversationContextBuilder_TrimsAtCharBudget()
    {
        var history   = MakeHistory();
        var sessionId = Guid.NewGuid().ToString();
        var longContent = new string('a', 90); // 90 chars per turn

        for (int i = 0; i < 5; i++)
            await history.AddTurnAsync(sessionId, "user", longContent);

        var builder = MakeBuilder(history);
        var result  = await builder.BuildContextAsync(sessionId, maxTurns: 10, maxChars: 100);

        Assert.True(result.Length <= 100,
            $"Expected length <= 100 but got {result.Length}: '{result}'");
    }

    /// <summary>
    /// Turn added to sessionA; GetRecent for sessionB returns empty list.
    /// </summary>
    [Fact]
    public async Task ConversationHistory_CrossSessionIsolation()
    {
        var history  = MakeHistory();
        var sessionA = Guid.NewGuid().ToString();
        var sessionB = Guid.NewGuid().ToString();

        await history.AddTurnAsync(sessionA, "user", "hello from A");

        var turnsInB = await history.GetRecentAsync(sessionB, limit: 10);

        Assert.Empty(turnsInB);
    }

    /// <summary>
    /// Add user turn "hello" and assistant turn "hi";
    /// built string contains "[User]: hello" and "[JARVIS]: hi".
    /// </summary>
    [Fact]
    public async Task ConversationContextBuilder_FormatIsCorrect()
    {
        var history   = MakeHistory();
        var sessionId = Guid.NewGuid().ToString();

        await history.AddTurnAsync(sessionId, "user",      "hello");
        await history.AddTurnAsync(sessionId, "assistant", "hi");

        var builder = MakeBuilder(history);
        var result  = await builder.BuildContextAsync(sessionId, maxTurns: 10, maxChars: 2000);

        Assert.Contains("[User]: hello",   result);
        Assert.Contains("[JARVIS]: hi",    result);
    }
}
