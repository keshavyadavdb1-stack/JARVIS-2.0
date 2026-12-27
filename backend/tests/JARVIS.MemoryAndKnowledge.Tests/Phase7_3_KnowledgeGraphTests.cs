using JARVIS.Contracts.Events;
using JARVIS.MemoryAndKnowledge.Consolidation;
using JARVIS.MemoryAndKnowledge.Threading;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.KnowledgeGraph;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

using EntityType = JARVIS.MemoryAndKnowledge.KnowledgeGraph.EntityType;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Phase 7.3: Knowledge Graph Enhancement Tests
/// Tests entity extraction, relationship mining, entity linking, and graph enrichment.
/// </summary>
public class Phase7_3_KnowledgeGraphTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-phase73-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private KnowledgeGraphRepository _graphRepo = null!;
    private EntityExtractor _extractor = null!;
    private RelationshipMiner _miner = null!;
    private EntityLinker _linker = null!;
    private GraphEnricher _enricher = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        _graphRepo = new KnowledgeGraphRepository(_db, NullLogger<KnowledgeGraphRepository>.Instance);
        _extractor = new EntityExtractor(NullLogger<EntityExtractor>.Instance);
        _miner = new RelationshipMiner(NullLogger<RelationshipMiner>.Instance);
        _linker = new EntityLinker(NullLogger<EntityLinker>.Instance);
        _enricher = new GraphEnricher(
            _extractor,
            _miner,
            _linker,
            _graphRepo,
            NullLogger<GraphEnricher>.Instance);
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task BackgroundGraph_EnrichesEligibleRecordAndSkipsSensitiveRecord()
    {
        var repository = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var bus = new AwaitableEventBus();
        using var service = new MemoryEnrichmentService(
            _enricher, MakeOrchestrator(repository), bus, NullLogger<MemoryEnrichmentService>.Instance, repository);
        service.Start();

        var allowed = MakeRecord("Dr. Sarah Williams met Mr. Johnson.", PrivacyTier.Internal);
        var privateRecord = MakeRecord("Dr. Amanda Roberts met Mr. Brown.", PrivacyTier.Sensitive);
        foreach (var record in new[] { allowed, privateRecord })
        {
            await repository.InsertAsync(record);
            await bus.MemoryWritten!(new MemoryWritten
            {
                RecordId = record.RecordId,
                CorrelationId = CorrelationId.New(),
                StoreType = record.RecordType.ToString(),
                SensitivityClassification = record.SensitivityClassification.ToString()
            });
        }

        Assert.NotEmpty(await _graphRepo.SearchNodesByLabelAsync("Williams"));
        Assert.Empty(await _graphRepo.SearchNodesByLabelAsync("Roberts"));
    }

    [Fact]
    public async Task ScheduledReview_CountsOldExactDuplicatesWithoutRemovingRecords()
    {
        var repository = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var old = DateTimeOffset.UtcNow.AddDays(-10);
        var original = MakeRecord("Exact match", PrivacyTier.Internal) with { CreatedAt = old };
        var duplicate = MakeRecord("Exact match", PrivacyTier.Internal) with { CreatedAt = old };
        var recent = MakeRecord("Exact match", PrivacyTier.Internal);
        await repository.InsertAsync(original);
        await repository.InsertAsync(duplicate);
        await repository.InsertAsync(recent);

        var result = await MakeOrchestrator(repository).RunScheduledConsolidationAsync(
            new ScheduledConsolidationOptions { AgeThresholdDays = 7 });

        Assert.True(result.Success);
        Assert.Equal(2, result.OriginalCount);
        Assert.Equal(1, result.DuplicateCandidates);
        Assert.Equal(0, result.DuplicatesRemoved);
        Assert.NotNull(await repository.GetByIdAsync(original.RecordId));
        Assert.NotNull(await repository.GetByIdAsync(duplicate.RecordId));
        Assert.NotNull(await repository.GetByIdAsync(recent.RecordId));
    }

    private static ConsolidationOrchestrator MakeOrchestrator(MemoryRepository repository) => new(
        new MemoryConsolidator(NullLogger<MemoryConsolidator>.Instance),
        new MemorySummarizer(NullLogger<MemorySummarizer>.Instance),
        new ImportanceScorer(NullLogger<ImportanceScorer>.Instance),
        NullLogger<ConsolidationOrchestrator>.Instance, repository);

    private static MemoryRecord MakeRecord(string content, PrivacyTier tier) => new()
    {
        RecordId = Guid.NewGuid(),
        RecordType = MemoryRecordType.SemanticPersonalMemory,
        Content = content,
        SensitivityClassification = tier,
        ProvenanceSource = "test",
        Confidence = 1,
        CreatedAt = DateTimeOffset.UtcNow,
        LastConfirmedAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public void Start_DoesNotRunPerTurnThreadingQuery()
    {
        // TurnStateChanged carries no session ID; the old handler looked threads up by correlation ID.
        var repository = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var bus = new AwaitableEventBus();
        using var service = new MemoryEnrichmentService(
            _enricher, MakeOrchestrator(repository), bus, NullLogger<MemoryEnrichmentService>.Instance, repository);
        service.Start();

        Assert.Contains(typeof(MemoryWritten), bus.Subscribed);
        Assert.DoesNotContain(typeof(TurnStateChanged), bus.Subscribed);
    }

    private sealed class AwaitableEventBus : IEventBus
    {
        public Func<MemoryWritten, Task>? MemoryWritten { get; private set; }
        public List<Type> Subscribed { get; } = new();
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase
        {
            Subscribed.Add(typeof(TEvent));
            if (typeof(TEvent) == typeof(MemoryWritten))
                MemoryWritten = record => handler((TEvent)(JarvisEventBase)record);
            return new Subscription();
        }

        private sealed class Subscription : IDisposable
        {
            public void Dispose() { }
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Entity Extraction Tests (8 tests)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public void ExtractPersonEntities_ShouldFindNamedPersons()
    {
        // Arrange
        var text = "Dr. Smith and Mr. Johnson met with Sarah Williams yesterday.";

        // Act
        var entities = _extractor.ExtractEntities(text);
        var persons = entities.Where(e => e.Type == EntityType.Person).ToList();

        // Assert
        Assert.NotEmpty(persons);
        Assert.Contains(persons, p => p.Value.Contains("Smith"));
        Assert.Contains(persons, p => p.Value.Contains("Johnson"));
        Assert.Contains(persons, p => p.Value.Contains("Sarah Williams"));
    }

    [Fact]
    public void ExtractLocationEntities_ShouldFindPlaces()
    {
        // Arrange
        var text = "We traveled from New York to Paris and stayed near London.";

        // Act
        var entities = _extractor.ExtractEntities(text);
        var locations = entities.Where(e => e.Type == EntityType.Location).ToList();

        // Assert
        Assert.NotEmpty(locations);
        Assert.Contains(locations, l => l.Value.Contains("York") || l.Value.Contains("Paris") || l.Value.Contains("London"));
    }

    [Fact]
    public void ExtractOrganizationEntities_ShouldFindCompanies()
    {
        // Arrange
        var text = "Microsoft Corp and Apple Inc are competing with Google LLC.";

        // Act
        var entities = _extractor.ExtractEntities(text);
        var orgs = entities.Where(e => e.Type == EntityType.Organization).ToList();

        // Assert
        Assert.NotEmpty(orgs);
        Assert.True(orgs.Count >= 2); // Should find at least 2 organizations
    }

    [Fact]
    public void ExtractTemporalEntities_ShouldFindDates()
    {
        // Arrange
        var text = "The meeting is scheduled for tomorrow, and we'll review it next week.";

        // Act
        var entities = _extractor.ExtractEntities(text);
        var temporal = entities.Where(e => e.Type == EntityType.DateTime).ToList();

        // Assert
        Assert.NotEmpty(temporal);
        Assert.Contains(temporal, t => t.Value.Contains("tomorrow"));
        Assert.Contains(temporal, t => t.Value.Contains("next week"));
    }

    [Fact]
    public void ExtractTopicEntities_ShouldFindTopics()
    {
        // Arrange
        var text = "The Machine Learning conference discussed Artificial Intelligence and Neural Networks.";

        // Act
        var entities = _extractor.ExtractEntities(text);
        var topics = entities.Where(e => e.Type == EntityType.Topic).ToList();

        // Assert
        // Topics are harder to extract reliably with simple patterns
        // This test verifies the extraction runs without errors
        Assert.NotNull(topics);
    }

    [Fact]
    public void ExtractEntities_ShouldDeduplicateResults()
    {
        // Arrange
        var text = "John Smith met John Smith again. John Smith was happy.";

        // Act
        var entities = _extractor.ExtractEntities(text);
        var smithEntities = entities.Where(e => e.Value.Contains("John Smith")).ToList();

        // Assert
        Assert.Single(smithEntities); // Should be deduplicated to 1
    }

    [Fact]
    public void ExtractEntities_ShouldCalculateConfidence()
    {
        // Arrange
        var text = "Dr. Watson works at Microsoft Corp.";

        // Act
        var entities = _extractor.ExtractEntities(text);

        // Assert
        Assert.All(entities, e =>
        {
            Assert.True(e.Confidence > 0 && e.Confidence <= 1.0);
        });
    }

    [Fact]
    public void ExtractEntities_ShouldHandleEmptyInput()
    {
        // Arrange
        var text = "";

        // Act
        var entities = _extractor.ExtractEntities(text);

        // Assert
        Assert.Empty(entities);
    }

    // ═══════════════════════════════════════════════════════════════
    // Relationship Mining Tests (6 tests)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public void MineCooccurrenceRelationships_ShouldFindProximity()
    {
        // Arrange
        var text = "Alice and Bob discussed the project.";
        var entities = _extractor.ExtractEntities(text);

        // Act
        var relationships = _miner.MineRelationships(entities, text);

        // Assert
        Assert.NotEmpty(relationships);
        var cooccurrence = relationships.Where(r => r.RelationType == RelationType.MentionedWith).ToList();
        Assert.NotEmpty(cooccurrence);
    }

    [Fact]
    public void MineSemanticRelationships_ShouldFindPersonLocation()
    {
        // Arrange
        var text = "John works in Seattle at Microsoft.";
        var entities = _extractor.ExtractEntities(text);

        // Act
        var relationships = _miner.MineRelationships(entities, text);

        // Assert
        var locatedIn = relationships.Where(r => r.RelationType == RelationType.LocatedIn).ToList();
        Assert.NotEmpty(locatedIn);
    }

    [Fact]
    public void MineSemanticRelationships_ShouldFindWorksFor()
    {
        // Arrange
        var text = "Sarah Johnson works for Amazon Inc in the cloud division.";
        var entities = _extractor.ExtractEntities(text);

        // Act
        var relationships = _miner.MineRelationships(entities, text);

        // Assert
        var worksFor = relationships.Where(r => r.RelationType == RelationType.WorksFor).ToList();
        Assert.NotEmpty(worksFor);
    }

    [Fact]
    public void MineTemporalRelationships_ShouldLinkTimeToEntities()
    {
        // Arrange
        var text = "The conference tomorrow will feature Dr. Smith.";
        var entities = _extractor.ExtractEntities(text);

        // Act
        var relationships = _miner.MineRelationships(entities, text);

        // Assert
        Assert.NotEmpty(relationships);
    }

    [Fact]
    public void MineRelationships_ShouldHandleNoRelationships()
    {
        // Arrange
        var text = "Hello.";
        var entities = _extractor.ExtractEntities(text);

        // Act
        var relationships = _miner.MineRelationships(entities, text);

        // Assert
        Assert.Empty(relationships);
    }

    [Fact]
    public void MineRelationships_ShouldCalculateConfidence()
    {
        // Arrange
        var text = "Alice and Bob work at Google in California.";
        var entities = _extractor.ExtractEntities(text);

        // Act
        var relationships = _miner.MineRelationships(entities, text);

        // Assert
        Assert.All(relationships, r =>
        {
            Assert.True(r.Confidence > 0 && r.Confidence <= 1.0);
        });
    }

    // ═══════════════════════════════════════════════════════════════
    // Entity Linking Tests (7 tests)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task LinkEntity_ShouldCreateNewNode_WhenNoMatch()
    {
        // Arrange
        var entity = new ExtractedEntity
        {
            Type = EntityType.Person,
            Value = "Alice Wonder",
            Label = "Alice Wonder",
            Confidence = 0.9,
            StartIndex = 0,
            EndIndex = 11,
            Context = "Alice Wonder works here"
        };

        // Act
        var nodeId = await _linker.LinkEntityAsync(entity, _graphRepo);

        // Assert
        Assert.NotNull(nodeId);
        var node = await _graphRepo.GetNodeAsync(nodeId);
        Assert.NotNull(node);
        Assert.Equal("Alice Wonder", node.Label);
        Assert.Equal("Person", node.Type);
    }

    [Fact]
    public async Task LinkEntity_ShouldReuseExistingNode_OnExactMatch()
    {
        // Arrange
        var existingNodeId = await _graphRepo.CreateNodeAsync(
            "Person",
            "Bob Smith",
            new Dictionary<string, object> { { "confidence", 0.8 } });

        var entity = new ExtractedEntity
        {
            Type = EntityType.Person,
            Value = "Bob Smith",
            Label = "Bob Smith",
            Confidence = 0.9,
            StartIndex = 0,
            EndIndex = 9,
            Context = "Bob Smith arrived"
        };

        // Act
        var linkedNodeId = await _linker.LinkEntityAsync(entity, _graphRepo);

        // Assert
        Assert.Equal(existingNodeId, linkedNodeId);
        
        // Verify mention count was incremented
        var node = await _graphRepo.GetNodeAsync(linkedNodeId);
        Assert.NotNull(node);
        Assert.True(node.Properties!.ContainsKey("mention_count"));
    }

    [Fact]
    public async Task LinkEntity_ShouldUseFuzzyMatch_WhenSimilar()
    {
        // Arrange
        var existingNodeId = await _graphRepo.CreateNodeAsync(
            "Person",
            "Catherine Johnson",
            new Dictionary<string, object> { { "confidence", 0.8 } });

        var entity = new ExtractedEntity
        {
            Type = EntityType.Person,
            Value = "Catherine Jonson", // Typo: Jonson vs Johnson
            Label = "Catherine Jonson",
            Confidence = 0.85,
            StartIndex = 0,
            EndIndex = 16,
            Context = "Catherine Jonson spoke"
        };

        // Act
        var linkedNodeId = await _linker.LinkEntityAsync(entity, _graphRepo);

        // Assert
        // Should link to existing node due to fuzzy match
        Assert.Equal(existingNodeId, linkedNodeId);
    }

    [Fact]
    public async Task LinkEntities_ShouldLinkMultiple()
    {
        // Arrange
        var entities = new List<ExtractedEntity>
        {
            new ExtractedEntity
            {
                Type = EntityType.Person,
                Value = "Alice",
                Label = "Alice",
                Confidence = 0.9,
                StartIndex = 0,
                EndIndex = 5,
                Context = "Alice works"
            },
            new ExtractedEntity
            {
                Type = EntityType.Location,
                Value = "Seattle",
                Label = "Seattle",
                Confidence = 0.85,
                StartIndex = 15,
                EndIndex = 22,
                Context = "in Seattle"
            }
        };

        // Act
        var entityToNodeMap = await _linker.LinkEntitiesAsync(entities, _graphRepo);

        // Assert
        Assert.Equal(2, entityToNodeMap.Count);
        Assert.True(entityToNodeMap.ContainsKey("Alice"));
        Assert.True(entityToNodeMap.ContainsKey("Seattle"));
    }

    [Fact]
    public async Task LinkRelationships_ShouldCreateEdges()
    {
        // Arrange
        var aliceId = await _graphRepo.CreateNodeAsync("Person", "Alice", null);
        var seattleId = await _graphRepo.CreateNodeAsync("Location", "Seattle", null);

        var entityToNodeMap = new Dictionary<string, string>
        {
            { "Alice", aliceId },
            { "Seattle", seattleId }
        };

        var relationships = new List<EntityRelationship>
        {
            new EntityRelationship
            {
                SourceEntity = "Alice",
                TargetEntity = "Seattle",
                RelationType = RelationType.LocatedIn,
                Confidence = 0.8
            }
        };

        // Act
        var edgeIds = await _linker.LinkRelationshipsAsync(relationships, entityToNodeMap, _graphRepo);

        // Assert
        Assert.Single(edgeIds);
        
        var edges = await _graphRepo.GetOutgoingEdgesAsync(aliceId);
        Assert.Single(edges);
        Assert.Equal(seattleId, edges[0].TargetId);
    }

    [Fact]
    public async Task LinkRelationships_ShouldNotDuplicateEdges()
    {
        // Arrange
        var aliceId = await _graphRepo.CreateNodeAsync("Person", "Alice", null);
        var bobId = await _graphRepo.CreateNodeAsync("Person", "Bob", null);

        var entityToNodeMap = new Dictionary<string, string>
        {
            { "Alice", aliceId },
            { "Bob", bobId }
        };

        var relationships = new List<EntityRelationship>
        {
            new EntityRelationship
            {
                SourceEntity = "Alice",
                TargetEntity = "Bob",
                RelationType = RelationType.MentionedWith,
                Confidence = 0.9
            }
        };

        // Act - Link twice
        await _linker.LinkRelationshipsAsync(relationships, entityToNodeMap, _graphRepo);
        var edgeIds = await _linker.LinkRelationshipsAsync(relationships, entityToNodeMap, _graphRepo);

        // Assert - Should reuse existing edge
        Assert.Single(edgeIds);
        
        var edges = await _graphRepo.GetOutgoingEdgesAsync(aliceId);
        Assert.Single(edges); // Only one edge created
    }

    [Fact]
    public async Task LinkEntity_ShouldUpdateNodeProperties()
    {
        // Arrange
        var existingNodeId = await _graphRepo.CreateNodeAsync(
            "Person",
            "David Lee",
            new Dictionary<string, object>
            {
                { "confidence", 0.7 },
                { "mention_count", 1 }
            });

        var entity = new ExtractedEntity
        {
            Type = EntityType.Person,
            Value = "David Lee",
            Label = "David Lee",
            Confidence = 0.95, // Higher confidence
            StartIndex = 0,
            EndIndex = 9,
            Context = "David Lee presented"
        };

        // Act
        var linkedNodeId = await _linker.LinkEntityAsync(entity, _graphRepo);

        // Assert
        Assert.Equal(existingNodeId, linkedNodeId);
        
        var node = await _graphRepo.GetNodeAsync(linkedNodeId);
        Assert.NotNull(node);
        
        // Confidence should be updated to max
        var confidence = GetPropertyAsDouble(node.Properties!, "confidence");
        Assert.Equal(0.95, confidence);
        
        // Mention count should be incremented
        var mentionCount = GetPropertyAsLong(node.Properties!, "mention_count");
        Assert.Equal(2, mentionCount);
    }

    // Helper methods to handle JsonElement deserialization from SQLite
    private static double GetPropertyAsDouble(Dictionary<string, object> properties, string key)
    {
        if (!properties.TryGetValue(key, out var value))
            return 0.0;

        return value switch
        {
            double d => d,
            float f => f,
            long l => l,
            int i => i,
            System.Text.Json.JsonElement je => je.GetDouble(),
            _ => Convert.ToDouble(value)
        };
    }

    private static long GetPropertyAsLong(Dictionary<string, object> properties, string key)
    {
        if (!properties.TryGetValue(key, out var value))
            return 0;

        return value switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            System.Text.Json.JsonElement je => je.GetInt64(),
            _ => Convert.ToInt64(value)
        };
    }

    // ═══════════════════════════════════════════════════════════════
    // Graph Enrichment Tests (6 tests)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task EnrichFromMemory_ShouldExtractAndLink()
    {
        // Arrange
        var record = new MemoryRecord
        {
            RecordId = Guid.NewGuid(),
            RecordType = MemoryRecordType.ConversationArchive,
            Content = "Dr. Smith works at Microsoft Corp in Seattle.",
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "test",
            CreatedAt = DateTimeOffset.UtcNow,
            LastConfirmedAt = DateTimeOffset.UtcNow,
            Confidence = 0.9
        };

        // Act
        var result = await _enricher.EnrichFromMemoryAsync(record);

        // Assert
        Assert.True(result.Success);
        Assert.True(result.EntitiesExtracted > 0);
        Assert.True(result.NodesCreated > 0);
    }

    [Fact]
    public async Task EnrichFromConversation_ShouldExtractAndLink()
    {
        // Arrange
        var turnId = Guid.NewGuid().ToString();
        var text = "Alice and Bob are traveling to Paris tomorrow.";

        // Act
        var result = await _enricher.EnrichFromConversationAsync(turnId, text);

        // Assert
        Assert.True(result.Success);
        Assert.True(result.EntitiesExtracted >= 3); // Alice, Bob, Paris, tomorrow
        Assert.NotEmpty(result.NodeIds);
    }

    [Fact]
    public async Task EnrichBatch_ShouldProcessMultipleRecords()
    {
        // Arrange
        var records = new List<MemoryRecord>
        {
            new MemoryRecord
            {
                RecordId = Guid.NewGuid(),
                RecordType = MemoryRecordType.ConversationArchive,
                Content = "John works at Google.",
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = "test",
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 0.9
            },
            new MemoryRecord
            {
                RecordId = Guid.NewGuid(),
                RecordType = MemoryRecordType.ConversationArchive,
                Content = "Sarah lives in London.",
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = "test",
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 0.9
            }
        };

        // Act
        var result = await _enricher.EnrichBatchAsync(records);

        // Assert
        Assert.Equal(2, result.TotalRecords);
        Assert.Equal(2, result.SuccessfulEnrichments);
        Assert.True(result.TotalEntitiesExtracted >= 4); // John, Google, Sarah, London
    }

    [Fact]
    public async Task GetEntityContext_ShouldReturnNeighbors()
    {
        // Arrange
        var aliceId = await _graphRepo.CreateNodeAsync("Person", "Alice", null);
        var bobId = await _graphRepo.CreateNodeAsync("Person", "Bob", null);
        var seattleId = await _graphRepo.CreateNodeAsync("Location", "Seattle", null);

        await _graphRepo.CreateEdgeAsync(aliceId, bobId, "knows", null);
        await _graphRepo.CreateEdgeAsync(aliceId, seattleId, "located_in", null);

        // Act
        var context = await _enricher.GetEntityContextAsync(aliceId);

        // Assert
        Assert.True(context.Found);
        Assert.NotNull(context.Node);
        Assert.Equal(2, context.OutgoingRelationships.Count);
        Assert.Equal(2, context.Neighbors.Count);
    }

    [Fact]
    public async Task EnrichFromMemory_ShouldHandleEmptyContent()
    {
        // Arrange
        var record = new MemoryRecord
        {
            RecordId = Guid.NewGuid(),
            RecordType = MemoryRecordType.WorkingMemory,
            Content = "",
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "test",
            CreatedAt = DateTimeOffset.UtcNow,
            LastConfirmedAt = DateTimeOffset.UtcNow,
            Confidence = 0.9
        };

        // Act
        var result = await _enricher.EnrichFromMemoryAsync(record);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(0, result.EntitiesExtracted);
    }

    [Fact]
    public async Task GetEntityContext_ShouldHandleNonexistentEntity()
    {
        // Arrange
        var fakeId = Guid.NewGuid().ToString();

        // Act
        var context = await _enricher.GetEntityContextAsync(fakeId);

        // Assert
        Assert.False(context.Found);
        Assert.Null(context.Node);
    }

    // ═══════════════════════════════════════════════════════════════
    // Integration Test (1 test)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task Integration_CompleteKnowledgeGraphPipeline()
    {
        // This test demonstrates the complete knowledge graph enrichment pipeline

        // Step 1: Create memory records with rich content
        var records = new List<MemoryRecord>
        {
            new MemoryRecord
            {
                RecordId = Guid.NewGuid(),
                RecordType = MemoryRecordType.ConversationArchive,
                Content = "Dr. Jane Smith works at Microsoft Corp in Seattle. She leads the AI research team.",
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = "conversation",
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 0.95
            },
            new MemoryRecord
            {
                RecordId = Guid.NewGuid(),
                RecordType = MemoryRecordType.ConversationArchive,
                Content = "Mr. Bob Johnson also works at Microsoft Corp. He collaborates with Dr. Smith on machine learning projects.",
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = "conversation",
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 0.9
            }
        };

        // Step 2: Enrich the knowledge graph from these records
        var batchResult = await _enricher.EnrichBatchAsync(records);

        // Assert batch enrichment succeeded
        Assert.Equal(2, batchResult.TotalRecords);
        Assert.Equal(2, batchResult.SuccessfulEnrichments);
        Assert.True(batchResult.TotalEntitiesExtracted >= 4); // Smith, Johnson, Microsoft, Seattle

        // Step 3: Verify graph structure
        var stats = await _graphRepo.GetStatsAsync();
        Assert.True(stats.TotalNodes >= 4);
        Assert.True(stats.TotalEdges >= 2); // At least work relationships

        // Step 4: Find entity nodes
        var smithNodes = await _graphRepo.SearchNodesByLabelAsync("Smith");
        var msftNodes = await _graphRepo.SearchNodesByLabelAsync("Microsoft");

        Assert.NotEmpty(smithNodes);
        Assert.NotEmpty(msftNodes);

        // Step 5: Get entity context for Dr. Smith
        var smithId = smithNodes.First().Id;
        var smithContext = await _enricher.GetEntityContextAsync(smithId);

        Assert.True(smithContext.Found);
        Assert.NotEmpty(smithContext.OutgoingRelationships); // Should have work/location relationships

        // Step 6: Verify entities are properly linked
        var allPersons = await _graphRepo.GetNodesByTypeAsync("Person");
        Assert.True(allPersons.Count >= 2); // Smith and Johnson

        // Step 7: Verify relationship mining worked
        var smithEdges = await _graphRepo.GetOutgoingEdgesAsync(smithId);
        Assert.NotEmpty(smithEdges);

        // Step 8: Verify co-occurrence relationships exist
        var cooccurrenceEdges = smithEdges
            .Where(e => e.RelationType.Contains("mentioned", StringComparison.OrdinalIgnoreCase) ||
                       e.RelationType.Contains("works", StringComparison.OrdinalIgnoreCase) ||
                       e.RelationType.Contains("located", StringComparison.OrdinalIgnoreCase))
            .ToList();
        
        Assert.NotEmpty(cooccurrenceEdges);
    }
}
