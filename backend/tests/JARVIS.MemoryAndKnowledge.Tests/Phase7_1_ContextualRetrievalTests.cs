using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using JARVIS.MemoryAndKnowledge.Retrieval;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Phase 7.1: Contextual Retrieval Tests
/// Validates multi-signal ranking, semantic search, and hybrid retrieval.
/// </summary>
public sealed class Phase7_1_ContextualRetrievalTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-phase71-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryRepository _repo = null!;
    private WorkingMemory _workingMemory = null!;
    private IVectorMemoryIndex _vectorIndex = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
        _repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        _workingMemory = new WorkingMemory();
        _vectorIndex = new HashedBagOfWordsVectorIndex();
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    // Helpers
    private MemoryRetriever MakeBaseRetriever()
        => new(_repo, _workingMemory, _vectorIndex, NullLogger<MemoryRetriever>.Instance);

    private RetrievalRanker MakeRanker()
        => new(NullLogger<RetrievalRanker>.Instance);

    private ContextualRetriever MakeContextualRetriever()
        => new(MakeBaseRetriever(), MakeRanker(), NullLogger<ContextualRetriever>.Instance);

    private MemoryWriter MakeWriter()
        => new(_repo, _workingMemory, _vectorIndex, new NoopBus(), NullLogger<MemoryWriter>.Instance);

    [Fact]
    public async Task ContextualRetriever_EmptyQuery_ReturnsEmpty()
    {
        // Arrange
        var retriever = MakeContextualRetriever();

        // Act
        var result = await retriever.RetrieveAsync(new MemoryRetrievalQuery
        {
            Query = "",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 10
        });

        // Assert
        Assert.Empty(result.Candidates);
        Assert.False(result.IsPartialSource);
    }

    [Fact]
    public async Task RetrievalRanker_RecencyStrategy_OrdersByNewest()
    {
        // Arrange
        var ranker = MakeRanker();
        var now = DateTimeOffset.UtcNow;
        var candidates = new List<MemoryRecord>
        {
            CreateMemoryRecord("Old memory", now.AddDays(-30)),
            CreateMemoryRecord("Recent memory", now.AddHours(-1)),
            CreateMemoryRecord("Very old memory", now.AddDays(-90))
        };

        // Act
        var ranked = ranker.Rerank(candidates, RankingStrategy.Recency);

        // Assert
        Assert.Equal(3, ranked.Count);
        Assert.Contains("Recent", ranked[0].Content);
        Assert.Contains("Old", ranked[1].Content);
        Assert.Contains("Very old", ranked[2].Content);
    }

    [Fact]
    public async Task RetrievalRanker_ConfidenceStrategy_OrdersByHighestConfidence()
    {
        // Arrange
        var ranker = MakeRanker();
        var candidates = new List<MemoryRecord>
        {
            CreateMemoryRecord("Low confidence", DateTimeOffset.UtcNow, 0.3),
            CreateMemoryRecord("High confidence", DateTimeOffset.UtcNow, 0.9),
            CreateMemoryRecord("Medium confidence", DateTimeOffset.UtcNow, 0.6)
        };

        // Act
        var ranked = ranker.Rerank(candidates, RankingStrategy.Confidence);

        // Assert
        Assert.Equal(3, ranked.Count);
        Assert.Contains("High", ranked[0].Content);
        Assert.Contains("Medium", ranked[1].Content);
        Assert.Contains("Low", ranked[2].Content);
    }

    [Fact]
    public async Task RetrievalRanker_MultiSignalFusion_CombinesRecencyAndConfidence()
    {
        // Arrange
        var ranker = MakeRanker();
        var now = DateTimeOffset.UtcNow;
        var candidates = new List<MemoryRecord>
        {
            // Old but high confidence
            CreateMemoryRecord("Old reliable", now.AddDays(-60), 0.95),
            // Recent but low confidence
            CreateMemoryRecord("New uncertain", now.AddHours(-1), 0.4),
            // Medium on both
            CreateMemoryRecord("Balanced", now.AddDays(-7), 0.7)
        };

        var signals = new Dictionary<string, object>
        {
            ["now"] = now,
            ["maxResults"] = 10
        };

        // Act
        var ranked = ranker.Rerank(candidates, RankingStrategy.MultiSignalFusion, signals);

        // Assert
        Assert.Equal(3, ranked.Count);
        // Recent uncertain should rank first (recency heavily weighted)
        // Then balanced, then old reliable
        Assert.Contains("New uncertain", ranked[0].Content);
    }

    [Fact]
    public async Task RetrievalRanker_ContextAware_BoostsEntityCooccurrence()
    {
        // Arrange
        var ranker = MakeRanker();
        var now = DateTimeOffset.UtcNow;
        var candidates = new List<MemoryRecord>
        {
            CreateMemoryRecord("Alice met Bob at the park", now.AddDays(-5)),
            CreateMemoryRecord("Charlie went to the store", now.AddDays(-3)),
            CreateMemoryRecord("Alice and Bob had lunch", now.AddDays(-7))
        };

        var signals = new Dictionary<string, object>
        {
            ["now"] = now,
            ["maxResults"] = 10,
            ["recentEntities"] = new List<string> { "Alice", "Bob" }, // Entities from current conversation
            ["currentTopic"] = "park"
        };

        // Act
        var ranked = ranker.Rerank(candidates, RankingStrategy.ContextAware, signals);

        // Assert
        Assert.Equal(3, ranked.Count);
        // "Alice met Bob at the park" should rank first (has both entities + topic)
        Assert.Contains("park", ranked[0].Content);
        Assert.Contains("Alice", ranked[0].Content);
        Assert.Contains("Bob", ranked[0].Content);
    }

    [Fact]
    public async Task RetrievalRanker_EnforceDiversity_RemovesDuplicates()
    {
        // Arrange
        var ranker = MakeRanker();
        var now = DateTimeOffset.UtcNow;
        var candidates = new List<MemoryRecord>
        {
            CreateMemoryRecord("The quick brown fox jumps over the lazy dog", now),
            CreateMemoryRecord("A quick brown fox jumped over a lazy dog", now.AddMinutes(-1)), // Very similar
            CreateMemoryRecord("Something completely different about cats", now.AddMinutes(-2)),
            CreateMemoryRecord("The quick fox jumps over the dog", now.AddMinutes(-3)), // Somewhat similar to first
            CreateMemoryRecord("Another unrelated memory about birds", now.AddMinutes(-4))
        };

        // Act
        var diverse = ranker.EnforceDiversity(
            candidates,
            maxResults: 3,
            similarityThreshold: 0.5); // Remove if >50% similar

        // Assert
        Assert.True(diverse.Count <= 3);
        Assert.True(diverse.Count >= 2); // Should keep at least diverse results
        // First should always be included
        Assert.Contains("lazy dog", diverse[0].Content);
    }

    [Fact]
    public async Task ContextualRetriever_UsesRankingCorrectly()
    {
        // Arrange - Store some test memories
        var writer = MakeWriter();
        await writer.WriteAsync(MakeRequest("Recent important fact", DateTimeOffset.UtcNow.AddHours(-1)));
        await writer.WriteAsync(MakeRequest("Old unimportant note", DateTimeOffset.UtcNow.AddDays(-30)));
        await writer.WriteAsync(MakeRequest("Medium age medium confidence", DateTimeOffset.UtcNow.AddDays(-7)));

        var retriever = MakeContextualRetriever();
        var query = new MemoryRetrievalQuery
        {
            Query = "fact",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 10
        };

        // Act
        var result = await retriever.RetrieveAsync(query);

        // Assert
        Assert.NotEmpty(result.Candidates);
        Assert.False(result.IsPartialSource);
        // Most relevant should contain "fact"
        Assert.Contains(result.Candidates, c => c.Content.Contains("fact", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ContextualRetriever_ContextAware_BoostsRelevantMemories()
    {
        // Arrange - Store memories with different entities
        var writer = MakeWriter();
        await writer.WriteAsync(MakeRequest("Alice and Bob discussed the project deadline"));
        await writer.WriteAsync(MakeRequest("Charlie reviewed the code yesterday"));
        await writer.WriteAsync(MakeRequest("Alice presented the design to Bob"));

        var retriever = MakeContextualRetriever();
        var query = new MemoryRetrievalQuery
        {
            Query = "project",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 10
        };

        var context = new ConversationContext
        {
            SessionId = "test-session",
            CurrentTopic = "project",
            RecentEntities = new List<string> { "Alice", "Bob" }
        };

        // Act
        var result = await retriever.RetrieveContextualAsync(query, context);

        // Assert
        Assert.NotEmpty(result.Candidates);
        // First result should have entity co-occurrence (Alice or Bob)
        var firstResult = result.Candidates[0];
        Assert.True(
            firstResult.Content.Contains("Alice") || firstResult.Content.Contains("Bob"),
            "First result should contain context entities");
    }

    // Helper methods
    private static MemoryWriteRequest MakeRequest(
        string content,
        DateTimeOffset? createdAt = null)
    {
        return new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.SemanticPersonalMemory,
            Content = content,
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "test",
            CorrelationId = CorrelationId.New()
        };
    }
    private static MemoryRecord CreateMemoryRecord(
        string content,
        DateTimeOffset createdAt,
        double confidence = 0.8)
    {
        return new MemoryRecord
        {
            RecordId = Guid.NewGuid(),
            RecordType = MemoryRecordType.SemanticPersonalMemory,
            Content = content,
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "test",
            CreatedAt = createdAt,
            LastConfirmedAt = createdAt,
            Confidence = confidence
        };
    }

    private sealed class NoopBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
