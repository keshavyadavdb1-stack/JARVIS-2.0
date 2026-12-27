using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using JARVIS.MemoryAndKnowledge.Retrieval;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// End-to-end integration tests for the memory subsystem.
/// Tests the full flow: Write → Store → Retrieve → Governance
/// Validates that all components work together correctly.
/// </summary>
public sealed class EndToEnd_MemoryIntegrationTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-e2e-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryWriter _writer = null!;
    private MemoryRetriever _retriever = null!;
    private ContextualRetriever _contextualRetriever = null!;
    private MemoryGovernance _governance = null!;
    private WorkingMemory _workingMemory = null!;
    private IVectorMemoryIndex _vectorIndex = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        _workingMemory = new WorkingMemory();
        
        // Phase 9: Use SemanticVectorIndex with real ONNX embeddings (if available)
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "..", "..", "..", "..", "..", // Navigate from bin/Debug/net10.0-windows/
            "models",
            "bge-small-en-v1.5");
        modelPath = Path.GetFullPath(modelPath);

        Embeddings.IEmbeddingProvider embeddingProvider;
        if (Directory.Exists(modelPath) &&
            (File.Exists(Path.Combine(modelPath, "model_quantized.onnx")) ||
             File.Exists(Path.Combine(modelPath, "model.onnx"))))
        {
            embeddingProvider = new Embeddings.OnnxEmbeddingProvider(
                modelPath,
                NullLogger<Embeddings.OnnxEmbeddingProvider>.Instance,
                384);
        }
        else
        {
            // Fallback to SimpleEmbeddingProvider
            embeddingProvider = new Embeddings.SimpleEmbeddingProvider(384);
        }

        _vectorIndex = new SemanticVectorIndex(
            embeddingProvider,
            NullLogger<SemanticVectorIndex>.Instance);

        var eventBus = new NoopBus();

        _writer = new MemoryWriter(
            repo,
            _workingMemory,
            _vectorIndex,
            eventBus,
            NullLogger<MemoryWriter>.Instance,
            encryption: null,  // Phase 8: No encryption in tests
            accessControl: null,
            auditLog: null);

        _retriever = new MemoryRetriever(
            repo,
            _workingMemory,
            _vectorIndex,
            NullLogger<MemoryRetriever>.Instance);

        var ranker = new RetrievalRanker(NullLogger<RetrievalRanker>.Instance);
        _contextualRetriever = new ContextualRetriever(
            _retriever,
            ranker,
            NullLogger<ContextualRetriever>.Instance);

        _governance = new MemoryGovernance(
            repo,
            _workingMemory,
            _vectorIndex,
            eventBus,
            NullLogger<MemoryGovernance>.Instance);
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static MemoryWriteRequest MakeWriteRequest(
        string content,
        MemoryRecordType type = MemoryRecordType.SemanticPersonalMemory,
        PrivacyTier sensitivity = PrivacyTier.Internal)
    => new()
    {
        RecordType                = type,
        Content                   = content,
        SensitivityClassification = sensitivity,
        ProvenanceSource          = "e2e-test",
        CorrelationId             = CorrelationId.New()
    };

    private static MemoryRetrievalQuery MakeRetrievalQuery(
        string query,
        PrivacyTier ceiling = PrivacyTier.PrivacyCritical,
        int maxResults = 5)
    => new()
    {
        Query              = query,
        SensitivityCeiling = ceiling,
        MaxResults         = maxResults,
        Deadline           = TimeSpan.FromSeconds(5),
        CorrelationId      = CorrelationId.New()
    };

    // ── End-to-End Flow Tests ─────────────────────────────────────────────

    [Fact]
    public async Task E2E_WriteAndRetrieve_BasicFlow()
    {
        // User says: "remember my birthday is June 15"
        var writeResult = await _writer.WriteAsync(MakeWriteRequest(
            "User's birthday is June 15",
            MemoryRecordType.SemanticPersonalMemory,
            PrivacyTier.Sensitive));

        Assert.True(writeResult.Committed);

        // User asks: "when is my birthday?"
        var retrievalResult = await _retriever.RetrieveAsync(
            MakeRetrievalQuery("when is my birthday", PrivacyTier.Sensitive));

        Assert.NotEmpty(retrievalResult.Candidates);
        Assert.Contains(retrievalResult.Candidates, r => r.Content.Contains("June 15"));
    }

    [Fact]
    public async Task E2E_ConversationArchive_RoundTrip()
    {
        // Simulate TurnLifecycle storing a conversation turn
        var userMsg = await _writer.WriteAsync(MakeWriteRequest(
            "User: What's the weather like?",
            MemoryRecordType.ConversationArchive,
            PrivacyTier.Sensitive));

        var assistantMsg = await _writer.WriteAsync(MakeWriteRequest(
            "Assistant: I'll check the weather for you.",
            MemoryRecordType.ConversationArchive,
            PrivacyTier.Sensitive));

        Assert.True(userMsg.Committed);
        Assert.True(assistantMsg.Committed);

        // Simulate ContextAssembler retrieving recent conversation
        var query = new MemoryRetrievalQuery
        {
            Query              = string.Empty,  // Empty = "get recent"
            SensitivityCeiling = PrivacyTier.Sensitive,
            SourceFilter       = new[] { MemoryRecordType.ConversationArchive },
            MaxResults         = 10,
            Deadline           = TimeSpan.FromSeconds(2),
            CorrelationId      = CorrelationId.New()
        };

        var result = await _retriever.RetrieveAsync(query);

        Assert.NotEmpty(result.Candidates);
        Assert.Contains(result.Candidates, r => r.Content.Contains("What's the weather"));
        Assert.Contains(result.Candidates, r => r.Content.Contains("I'll check the weather"));
    }

    [Fact]
    public async Task E2E_PrivacyFiltering_CloudExcludedBlocked()
    {
        // Store a CloudExcluded memory (e.g., password)
        var sensitiveWrite = await _writer.WriteAsync(MakeWriteRequest(
            "My password is secret123",
            MemoryRecordType.SemanticPersonalMemory,
            PrivacyTier.CloudExcluded));

        Assert.True(sensitiveWrite.Committed);

        // Try to retrieve with Internal ceiling (cloud provider scenario)
        var cloudQuery = MakeRetrievalQuery("password", PrivacyTier.Internal);
        var cloudResult = await _retriever.RetrieveAsync(cloudQuery);

        // CloudExcluded content should NOT be returned to cloud providers
        Assert.DoesNotContain(cloudResult.Candidates, r => r.Content.Contains("secret123"));

        // But should be retrievable with PrivacyCritical ceiling (local processing)
        var localQuery = MakeRetrievalQuery("password", PrivacyTier.PrivacyCritical);
        var localResult = await _retriever.RetrieveAsync(localQuery);

        Assert.Contains(localResult.Candidates, r => r.Content.Contains("secret123"));
    }

    [Fact]
    public async Task E2E_ContextualRetriever_EnhancedRanking()
    {
        // Write multiple memories with different relevance
        await _writer.WriteAsync(MakeWriteRequest("I love coffee in the morning"));
        await _writer.WriteAsync(MakeWriteRequest("Coffee is a hot beverage"));
        await _writer.WriteAsync(MakeWriteRequest("I prefer tea over coffee"));
        await _writer.WriteAsync(MakeWriteRequest("Unrelated content about cars"));

        // Use ContextualRetriever (Phase 7.1) with multi-signal ranking
        var query = new MemoryRetrievalQuery
        {
            Query              = "tell me about coffee preferences",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            MaxResults         = 3,
            Deadline           = TimeSpan.FromSeconds(2),
            CorrelationId      = CorrelationId.New()
        };

        var result = await _contextualRetriever.RetrieveAsync(query);

        // Should return coffee-related memories with high relevance
        // At least 2 of the top 3 should be coffee/tea related (semantic search quality check)
        Assert.NotEmpty(result.Candidates);
        var coffeeRelatedCount = result.Candidates.Count(c =>
            c.Content.Contains("coffee", StringComparison.OrdinalIgnoreCase) ||
            c.Content.Contains("tea", StringComparison.OrdinalIgnoreCase));
        
        Assert.True(coffeeRelatedCount >= 2, 
            $"Expected at least 2 coffee/tea related results, got {coffeeRelatedCount}. " +
            $"Results: {string.Join(", ", result.Candidates.Select(c => c.Content))}");
    }

    [Fact]
    public async Task E2E_Governance_CorrectMemory()
    {
        // Write an incorrect memory
        var writeResult = await _writer.WriteAsync(MakeWriteRequest(
            "User's favorite color is blue",
            MemoryRecordType.SemanticPersonalMemory,
            PrivacyTier.Internal));

        Assert.True(writeResult.Committed);

        // Retrieve to get the record ID
        var beforeCorrection = await _retriever.RetrieveAsync(
            MakeRetrievalQuery("favorite color"));
        
        var recordToCorrect = beforeCorrection.Candidates.First(r => r.Content.Contains("blue"));
        var recordId = recordToCorrect.RecordId;

        // User corrects it: "actually, my favorite color is green"
        var correctionResult = await _governance.CorrectAsync(
            recordId,
            "User's favorite color is green");

        Assert.True(correctionResult.Complete);

        // Verify the correction was applied
        var retrievalResult = await _retriever.RetrieveAsync(
            MakeRetrievalQuery("favorite color"));

        Assert.Contains(retrievalResult.Candidates, r => r.Content.Contains("green"));
        Assert.DoesNotContain(retrievalResult.Candidates, r => r.Content.Contains("blue"));
    }

    [Fact]
    public async Task E2E_Governance_DeleteMemory()
    {
        // Write a memory
        var writeResult = await _writer.WriteAsync(MakeWriteRequest(
            "Temporary test data",
            MemoryRecordType.SemanticPersonalMemory,
            PrivacyTier.Internal));

        Assert.True(writeResult.Committed);

        // Retrieve to get the record ID
        var beforeDelete = await _retriever.RetrieveAsync(
            MakeRetrievalQuery("temporary test"));
        
        Assert.NotEmpty(beforeDelete.Candidates);
        var recordId = beforeDelete.Candidates.First().RecordId;

        // Delete it using MemorySelector
        var selector = new MemorySelector
        {
            RecordId = recordId
        };

        var deleteResult = await _governance.DeleteAsync(selector);

        Assert.True(deleteResult.Complete);

        // Verify it's gone
        var afterDelete = await _retriever.RetrieveAsync(
            MakeRetrievalQuery("temporary test"));
        Assert.DoesNotContain(afterDelete.Candidates, r => r.RecordId == recordId);
    }

    [Fact]
    public async Task E2E_MultipleMemoryTypes_CoexistCorrectly()
    {
        // Write different types of memories
        await _writer.WriteAsync(MakeWriteRequest(
            "I work at Acme Corp",
            MemoryRecordType.SemanticPersonalMemory,
            PrivacyTier.Sensitive));

        await _writer.WriteAsync(MakeWriteRequest(
            "User prefers dark mode",
            MemoryRecordType.ExplicitPreference,
            PrivacyTier.Internal));

        await _writer.WriteAsync(MakeWriteRequest(
            "User: Tell me about my job",
            MemoryRecordType.ConversationArchive,
            PrivacyTier.Sensitive));

        // Query with no source filter (all types)
        var allTypesResult = await _retriever.RetrieveAsync(
            MakeRetrievalQuery("user preferences and work"));

        Assert.NotEmpty(allTypesResult.Candidates);
        Assert.True(allTypesResult.Candidates.Count >= 2);

        // Query with specific source filter (preferences only)
        var prefsOnlyQuery = new MemoryRetrievalQuery
        {
            Query              = "preferences",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            SourceFilter       = new[] { MemoryRecordType.ExplicitPreference },
            MaxResults         = 5,
            Deadline           = TimeSpan.FromSeconds(2),
            CorrelationId      = CorrelationId.New()
        };

        var prefsResult = await _retriever.RetrieveAsync(prefsOnlyQuery);

        Assert.NotEmpty(prefsResult.Candidates);
        Assert.All(prefsResult.Candidates, r => 
            Assert.Equal(MemoryRecordType.ExplicitPreference, r.RecordType));
    }

    [Fact]
    public async Task E2E_WorkingMemory_ShortTermRetention()
    {
        // WorkingMemory is a ring buffer for very recent context
        // It's included in retrieval results alongside SQLite records

        var content = "Just said this a moment ago";
        await _writer.WriteAsync(MakeWriteRequest(
            content,
            MemoryRecordType.WorkingMemory,
            PrivacyTier.Internal));

        // Retrieve immediately (should be in working memory)
        var query = new MemoryRetrievalQuery
        {
            Query              = "moment ago",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            SourceFilter       = new[] { MemoryRecordType.WorkingMemory },
            MaxResults         = 5,
            Deadline           = TimeSpan.FromSeconds(1),
            CorrelationId      = CorrelationId.New()
        };

        var result = await _retriever.RetrieveAsync(query);

        Assert.NotEmpty(result.Candidates);
        Assert.Contains(result.Candidates, r => r.Content == content);
    }

    [Fact]
    public async Task E2E_VectorSearch_FindsSimilarContent()
    {
        // Write memories with semantic similarity
        await _writer.WriteAsync(MakeWriteRequest("I enjoy playing guitar"));
        await _writer.WriteAsync(MakeWriteRequest("Music is my passion"));
        await _writer.WriteAsync(MakeWriteRequest("I'm learning to play piano"));

        // Search for music-related content using vector similarity
        var query = MakeRetrievalQuery("musical instruments and hobbies");
        var result = await _retriever.RetrieveAsync(query);

        // Should find all music-related memories
        Assert.NotEmpty(result.Candidates);
        Assert.True(result.Candidates.Count >= 2);
        foreach (var candidate in result.Candidates)
        {
            Assert.True(
                candidate.Content.Contains("guitar") ||
                candidate.Content.Contains("Music") ||
                candidate.Content.Contains("piano"));
        }
    }

    [Fact]
    public async Task E2E_GracefulDegradation_PartialFailure()
    {
        // Even if one source fails, retrieval should succeed with degraded flag
        await _writer.WriteAsync(MakeWriteRequest("Available memory"));

        var query = MakeRetrievalQuery("available", PrivacyTier.PrivacyCritical);
        var result = await _retriever.RetrieveAsync(query);

        // Should complete successfully
        Assert.NotNull(result);
        Assert.NotEmpty(result.Candidates);

        // IsPartialSource flag indicates if some sources failed
        // In this simple test, all sources should succeed
        Assert.False(result.IsPartialSource);
    }
}

/// <summary>
/// No-op event bus for testing (doesn't publish to real message infrastructure).
/// </summary>
internal sealed class NoopBus : IEventBus
{
    public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { /* no-op */ }
    public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => 
        new NoopDisposable();

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { /* no-op */ }
    }
}
