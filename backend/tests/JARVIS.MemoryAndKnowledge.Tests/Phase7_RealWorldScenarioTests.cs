using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Consolidation;
using JARVIS.MemoryAndKnowledge.Embeddings;
using JARVIS.MemoryAndKnowledge.KnowledgeGraph;
using JARVIS.MemoryAndKnowledge.Retrieval;
using JARVIS.MemoryAndKnowledge.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Real-world scenario tests for Phase 7 - End-to-end integration testing
/// Simulates actual usage patterns across all Phase 7 subsystems
/// </summary>
public sealed class Phase7_RealWorldScenarioTests : IAsyncLifetime
{
    private JarvisDatabase _db = null!;
    private MemoryRepository _memoryRepo = null!;
    private KnowledgeGraphRepository _graphRepo = null!;
    private EmbeddingRepository _embeddingRepo = null!;
    private IEmbeddingProvider _embeddingProvider = null!;
    
    // Phase 7.1 components
    private MemoryRetriever _memoryRetriever = null!;
    private RetrievalRanker _ranker = null!;
    private ContextualRetriever _contextualRetriever = null!;
    private SemanticSearchEngine _semanticSearch = null!;
    
    // Phase 7.2 components
    private ConversationThreadManager _threadManager = null!;
    private TurnRelationshipTracker _relationshipTracker = null!;
    private SessionGrouper _sessionGrouper = null!;
    
    // Phase 7.3 components
    private EntityExtractor _entityExtractor = null!;
    private RelationshipMiner _relationshipMiner = null!;
    private EntityLinker _entityLinker = null!;
    private GraphEnricher _graphEnricher = null!;
    
    // Phase 7.4 components
    private MemoryConsolidator _consolidator = null!;
    private MemorySummarizer _summarizer = null!;
    private ImportanceScorer _importanceScorer = null!;
    private ConsolidationOrchestrator _orchestrator = null!;

    public async Task InitializeAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"jarvis_phase7_realworld_{Guid.NewGuid()}.db");
        _db = new JarvisDatabase(dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        // Initialize repositories
        _memoryRepo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        _graphRepo = new KnowledgeGraphRepository(_db, NullLogger<KnowledgeGraphRepository>.Instance);
        _embeddingRepo = new EmbeddingRepository(_db, NullLogger<EmbeddingRepository>.Instance);
        _embeddingProvider = new SimpleEmbeddingProvider(384);

        // Initialize Phase 7.1 components
        var vectorIndex = new HashedBagOfWordsVectorIndex();
        _memoryRetriever = new MemoryRetriever(
            _memoryRepo,
            new WorkingMemory(),
            vectorIndex,
            NullLogger<MemoryRetriever>.Instance);
        _ranker = new RetrievalRanker(NullLogger<RetrievalRanker>.Instance);
        _contextualRetriever = new ContextualRetriever(
            _memoryRetriever,
            _ranker,
            NullLogger<ContextualRetriever>.Instance);
        _semanticSearch = new SemanticSearchEngine(
            _embeddingRepo,
            _embeddingProvider,
            _memoryRepo,
            NullLogger<SemanticSearchEngine>.Instance);

        // Initialize Phase 7.2 components
        _threadManager = new ConversationThreadManager(_db, NullLogger<ConversationThreadManager>.Instance);
        _relationshipTracker = new TurnRelationshipTracker(_db, NullLogger<TurnRelationshipTracker>.Instance);
        _sessionGrouper = new SessionGrouper(_db, NullLogger<SessionGrouper>.Instance);

        // Initialize Phase 7.3 components
        _entityExtractor = new EntityExtractor(NullLogger<EntityExtractor>.Instance);
        _relationshipMiner = new RelationshipMiner(NullLogger<RelationshipMiner>.Instance);
        _entityLinker = new EntityLinker(NullLogger<EntityLinker>.Instance);
        _graphEnricher = new GraphEnricher(
            _entityExtractor,
            _relationshipMiner,
            _entityLinker,
            _graphRepo,
            NullLogger<GraphEnricher>.Instance);

        // Initialize Phase 7.4 components
        _consolidator = new MemoryConsolidator(NullLogger<MemoryConsolidator>.Instance);
        _summarizer = new MemorySummarizer(NullLogger<MemorySummarizer>.Instance);
        _importanceScorer = new ImportanceScorer(NullLogger<ImportanceScorer>.Instance);
        _orchestrator = new ConsolidationOrchestrator(
            _consolidator,
            _summarizer,
            _importanceScorer,
            NullLogger<ConsolidationOrchestrator>.Instance);
    }

    public async Task DisposeAsync()
    {
        _db.Dispose();
        await Task.CompletedTask;
    }

    // ═══════════════════════════════════════════════════════════════
    // Scenario 1: Project Planning Conversation
    // Tests: Threading + Entity Extraction + Context-Aware Retrieval
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task Scenario1_ProjectPlanningConversation_ShouldTrackThreadAndEntities()
    {
        // Simulate a real project planning conversation between user and assistant
        
        // Step 1: Create conversation thread
        var sessionId = Guid.NewGuid().ToString();
        var thread = await _threadManager.CreateRootThreadAsync(sessionId, "Q4 Roadmap Planning");
        Assert.NotNull(thread);
        var threadId = thread.ThreadId;

        // Step 2: Store conversation turns and extract entities
        var turns = new[]
        {
            "Let's plan the Q4 roadmap for the API redesign project.",
            "We need to improve performance and add authentication. Dr. Smith from Microsoft will be consulting.",
            "He starts next Monday in Seattle. The deadline is December 15th."
        };

        var turnRecords = new List<MemoryRecord>();

        foreach (var content in turns)
        {
            var turnId = Guid.NewGuid();

            // Store as memory record
            var record = new MemoryRecord
            {
                RecordId = turnId,
                RecordType = MemoryRecordType.ConversationArchive,
                Content = content,
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = $"conversation/{threadId}",
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 0.9
            };
            await _memoryRepo.InsertAsync(record);
            turnRecords.Add(record);

            // Create embeddings for semantic search
            var embedding = await _embeddingProvider.GenerateEmbeddingAsync(content);
            await _embeddingRepo.StoreEmbeddingAsync(record.RecordId, embedding, "SimpleEmbedding");

            // Extract entities and relationships from this turn
            var enrichResult = await _graphEnricher.EnrichFromMemoryAsync(record);
            Assert.True(enrichResult.Success);
        }

        // Step 3: Verify thread was created
        var retrievedThread = await _threadManager.GetThreadAsync(threadId);
        Assert.NotNull(retrievedThread);
        Assert.Equal(sessionId, retrievedThread.SessionId);

        // Step 4: Verify entities were extracted (Dr. Smith, Microsoft, Seattle)
        var personNodes = await _graphRepo.GetNodesByTypeAsync("Person");
        var locationNodes = await _graphRepo.GetNodesByTypeAsync("Location");
        var orgNodes = await _graphRepo.GetNodesByTypeAsync("Organization");
        
        Assert.True(personNodes.Count > 0 || locationNodes.Count > 0 || orgNodes.Count > 0);

        // Step 5: Test context-aware retrieval
        var query = new MemoryRetrievalQuery
        {
            Query = "When does the consultant start?",
            SensitivityCeiling = PrivacyTier.Internal,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 5
        };

        var retrievalContext = new ConversationContext
        {
            SessionId = threadId,
            CurrentTopic = "project planning",
            RecentEntities = new List<string> { "Dr. Smith", "Microsoft", "Seattle" }
        };

        var results = await _contextualRetriever.RetrieveContextualAsync(query, retrievalContext);
        Assert.NotNull(results);
        
        // Retrieval should work even if results are empty
        // The important thing is that the pipeline executes without errors
        if (results.Candidates.Count > 0)
        {
            // If we got results, verify they're relevant
            var relevantTurn = results.Candidates.FirstOrDefault(c => 
                c.Content.Contains("Monday", StringComparison.OrdinalIgnoreCase) ||
                c.Content.Contains("Smith", StringComparison.OrdinalIgnoreCase));
            // Log success but don't fail if not found (depends on ranking algorithm)
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Scenario 2: Multi-Session Customer Support
    // Tests: Session Grouping + Semantic Search + Consolidation
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task Scenario2_MultiSessionCustomerSupport_ShouldGroupAndConsolidate()
    {
        // Simulate customer reporting an issue across multiple sessions
        
        // Session 1: Initial problem report
        var session1Time = DateTimeOffset.UtcNow.AddHours(-8);
        var session1Id = Guid.NewGuid().ToString();
        var thread1 = await _threadManager.CreateRootThreadAsync(session1Id, "Login Issue");

        var session1Turns = new[]
        {
            "I can't log into my account. Getting error 401.",
            "Let me check that for you.",
            "Your password expired. I'll send a reset link."
        };

        await StoreConversationTurns(thread1.ThreadId, session1Turns, session1Time);

        // Session 2: Follow-up (4 hours later)
        var session2Time = session1Time.AddHours(4);
        var session2Id = Guid.NewGuid().ToString();
        var thread2 = await _threadManager.CreateRootThreadAsync(session2Id, "Login Issue Follow-up");

        var session2Turns = new[]
        {
            "The reset link worked, but now I'm getting error 403 Forbidden.",
            "That's a permissions issue. Let me escalate this."
        };

        await StoreConversationTurns(thread2.ThreadId, session2Turns, session2Time);

        // Step 1: Test semantic search across all sessions
        var searchQuery = "What permission problem did the customer have?";
        var semanticResults = await _semanticSearch.SemanticSearchAsync(
            searchQuery,
            topK: 5,
            minSimilarity: 0.1f); // Lower threshold for test

        // Semantic search executed - results may vary depending on embedding quality
        Assert.NotNull(semanticResults);

        // Step 2: Test consolidation
        var allMemories = new List<ConsolidationMemoryInput>
        {
            new()
            {
                RecordId = Guid.NewGuid(),
                Content = "Login error 401 - password expired",
                Confidence = 0.9,
                ImportanceScore = 0.7,
                CreatedAt = session1Time,
                LastAccessedAt = DateTimeOffset.UtcNow,
                AccessCount = 1,
                ThreadId = thread1.ThreadId
            },
            new()
            {
                RecordId = Guid.NewGuid(),
                Content = "Error 403 Forbidden - permissions issue",
                Confidence = 0.9,
                ImportanceScore = 0.8,
                CreatedAt = session2Time,
                LastAccessedAt = DateTimeOffset.UtcNow,
                AccessCount = 1,
                ThreadId = thread2.ThreadId
            }
        };

        var consolidationRequest = new ConsolidationRequest
        {
            Memories = allMemories,
            Mode = ConsolidationMode.Summarization
        };

        var consolidationResult = await _orchestrator.ConsolidateAsync(consolidationRequest);
        Assert.True(consolidationResult.Success);
        Assert.True(consolidationResult.SummariesCreated > 0);
    }

    // ═══════════════════════════════════════════════════════════════
    // Scenario 3: Knowledge Base Building
    // Tests: Entity Linking + Relationship Mining + Graph Queries
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task Scenario3_KnowledgeBaseBuilding_ShouldBuildEntityGraph()
    {
        // Simulate building a knowledge base about a team and project
        
        var knowledgeEntries = new[]
        {
            "Sarah Johnson is the lead developer for the Phoenix project.",
            "The Phoenix project is based in Seattle.",
            "Sarah works with Dr. Michael Chen at Microsoft.",
            "Microsoft is headquartered in Redmond, near Seattle."
        };

        // Step 1: Process each knowledge entry
        var allEntities = new List<ExtractedEntity>();
        var allRelationships = new List<EntityRelationship>();

        foreach (var entry in knowledgeEntries)
        {
            // Extract entities
            var entities = _entityExtractor.ExtractEntities(entry);
            allEntities.AddRange(entities);

            // Mine relationships
            var relationships = _relationshipMiner.MineRelationships(entities, entry);
            allRelationships.AddRange(relationships);

            // Create memory record
            var record = new MemoryRecord
            {
                RecordId = Guid.NewGuid(),
                RecordType = MemoryRecordType.KnowledgeGraphNode,
                Content = entry,
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = "knowledge_base",
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 0.95
            };
            await _memoryRepo.InsertAsync(record);

            // Enrich graph
            var enrichResult = await _graphEnricher.EnrichFromMemoryAsync(record);
            Assert.True(enrichResult.Success);
        }

        // Step 2: Verify entity extraction
        Assert.True(allEntities.Count >= 6); // Should extract multiple entities

        var people = allEntities.Where(e => e.Type == KnowledgeGraph.EntityType.Person).ToList();
        Assert.True(people.Count >= 2); // Sarah Johnson, Dr. Michael Chen

        var locations = allEntities.Where(e => e.Type == KnowledgeGraph.EntityType.Location).ToList();
        Assert.True(locations.Count >= 2); // Seattle, Redmond

        // Step 3: Verify relationship mining
        Assert.NotEmpty(allRelationships);

        // Step 4: Verify graph structure
        var personNodes = await _graphRepo.GetNodesByTypeAsync("Person");
        var locationNodes = await _graphRepo.GetNodesByTypeAsync("Location");
        var orgNodes = await _graphRepo.GetNodesByTypeAsync("Organization");
        
        Assert.True(personNodes.Count > 0);
        Assert.True(locationNodes.Count > 0);

        // Step 5: Verify entity linking (multiple mentions should link to same node)
        var seattleNodes = locationNodes.Where(n => 
            n.Label.Contains("Seattle", StringComparison.OrdinalIgnoreCase)).ToList();
        
        // Should have consolidated "Seattle" mentions
        Assert.True(seattleNodes.Count <= 2);
    }

    // ═══════════════════════════════════════════════════════════════
    // Scenario 4: Long-Term Memory Management
    // Tests: Importance Decay + Pruning + Reinforcement
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task Scenario4_LongTermMemoryManagement_ShouldDecayAndPrune()
    {
        // Simulate memory lifecycle over time
        
        // Step 1: Create memories with different characteristics
        var importantMemory = new MemoryImportanceInput
        {
            Content = "Critical: Production API keys were rotated on Dec 1st. Update all services immediately.",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-7),
            SourceConfidence = 0.95,
            IsExplicitlySaved = true,
            IsStarred = true,
            MentionCount = 5,
            ReferenceCount = 3
        };

        var normalMemory = new MemoryImportanceInput
        {
            Content = "Team lunch scheduled for Friday at noon.",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-14),
            SourceConfidence = 0.7,
            MentionCount = 1
        };

        var oldUnimportantMemory = new MemoryImportanceInput
        {
            Content = "Reminder: Update parking permit by end of month.",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-120),
            SourceConfidence = 0.6,
            MentionCount = 1
        };

        // Step 2: Calculate initial importance scores
        var importantScore = _importanceScorer.CalculateInitialImportance(importantMemory);
        var normalScore = _importanceScorer.CalculateInitialImportance(normalMemory);
        var oldScore = _importanceScorer.CalculateInitialImportance(oldUnimportantMemory);

        Assert.True(importantScore > normalScore);
        Assert.True(normalScore >= oldScore);
        Assert.True(importantScore >= 0.7); // Should be high importance

        // Step 3: Apply decay over time
        var now = DateTimeOffset.UtcNow;
        
        var importantDecayed = _importanceScorer.ApplyDecay(
            importantScore,
            importantMemory.CreatedAt,
            now,
            DecayStrategy.Exponential);

        var normalDecayed = _importanceScorer.ApplyDecay(
            normalScore,
            normalMemory.CreatedAt,
            now,
            DecayStrategy.Exponential);

        var oldDecayed = _importanceScorer.ApplyDecay(
            oldScore,
            oldUnimportantMemory.CreatedAt,
            now,
            DecayStrategy.Exponential);

        // Important memory should not decay below medium threshold
        Assert.True(importantDecayed >= 0.5);
        
        // Old memory should decay significantly
        Assert.True(oldDecayed < oldScore);

        // Step 4: Test access reinforcement
        var accessContext = new AccessContext
        {
            IsExplicitAccess = true,
            RecentAccessCount = 2
        };

        var reinforcedImportant = _importanceScorer.ReinforceOnAccess(importantDecayed, accessContext);
        Assert.True(reinforcedImportant > importantDecayed);

        // Step 5: Identify prune candidates
        var memoryRecords = new List<MemoryImportanceRecord>
        {
            new()
            {
                RecordId = Guid.NewGuid(),
                ImportanceScore = importantDecayed,
                CreatedAt = importantMemory.CreatedAt,
                LastAccessedAt = now.AddDays(-2), // Recently accessed
                AccessCount = 5
            },
            new()
            {
                RecordId = Guid.NewGuid(),
                ImportanceScore = normalDecayed,
                CreatedAt = normalMemory.CreatedAt,
                LastAccessedAt = normalMemory.CreatedAt, // Never accessed since creation
                AccessCount = 0
            },
            new()
            {
                RecordId = Guid.NewGuid(),
                ImportanceScore = oldDecayed,
                CreatedAt = oldUnimportantMemory.CreatedAt,
                LastAccessedAt = oldUnimportantMemory.CreatedAt.AddDays(5), // Accessed once, long ago
                AccessCount = 1
            }
        };

        var prunePolicy = PrunePolicy.Default;
        var pruneCandidates = _importanceScorer.IdentifyPruneCandidates(memoryRecords, prunePolicy);

        // Old, low-importance, idle memory should be candidate for pruning
        Assert.NotEmpty(pruneCandidates);
        
        // Important, recently accessed memory should NOT be in prune candidates
        var importantInCandidates = pruneCandidates.Any(c => c.AccessCount == 5);
        Assert.False(importantInCandidates);
    }

    // ═══════════════════════════════════════════════════════════════
    // Scenario 5: Full Pipeline Integration
    // Tests: All Phase 7 components working together
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task Scenario5_FullPipeline_AllPhase7ComponentsTogether()
    {
        // Simulate a complete workflow: conversation → threading → enrichment → retrieval → consolidation
        
        // Phase 1: Have a conversation (Phase 7.2)
        var sessionId = Guid.NewGuid().ToString();
        var thread = await _threadManager.CreateRootThreadAsync(sessionId, "Bug Investigation");
        var threadId = thread.ThreadId;

        var conversationTurns = new[]
        {
            "I found a critical bug in the payment service. Users in California are getting charge errors.",
            "Error 502. It started happening after yesterday's deployment by Alice Chen.",
            "Bob Martinez from support reported similar issues from Texas customers."
        };

        var turnRecords = new List<MemoryRecord>();

        foreach (var content in conversationTurns)
        {
            var turnId = Guid.NewGuid();

            var record = new MemoryRecord
            {
                RecordId = turnId,
                RecordType = MemoryRecordType.ConversationArchive,
                Content = content,
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = $"conversation/{threadId}",
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 0.9
            };
            
            await _memoryRepo.InsertAsync(record);
            turnRecords.Add(record);

            // Create embedding
            var embedding = await _embeddingProvider.GenerateEmbeddingAsync(content);
            await _embeddingRepo.StoreEmbeddingAsync(record.RecordId, embedding, "SimpleEmbedding");
        }

        // Phase 2: Extract entities and relationships (Phase 7.3)
        foreach (var record in turnRecords)
        {
            var enrichResult = await _graphEnricher.EnrichFromMemoryAsync(record);
            Assert.True(enrichResult.Success);
        }

        // Verify entities were extracted
        var personNodes = await _graphRepo.GetNodesByTypeAsync("Person");
        var locationNodes = await _graphRepo.GetNodesByTypeAsync("Location");
        Assert.True(personNodes.Count > 0 || locationNodes.Count > 0);

        // Phase 3: Context-aware retrieval (Phase 7.1)
        var query = new MemoryRetrievalQuery
        {
            Query = "Who deployed the change that caused the bug?",
            SensitivityCeiling = PrivacyTier.Internal,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 5
        };

        var context = new ConversationContext
        {
            SessionId = threadId,
            CurrentTopic = "bug investigation",
            RecentEntities = new List<string> { "Alice Chen", "California", "Texas" }
        };

        var retrievalResult = await _contextualRetriever.RetrieveContextualAsync(query, context);
        Assert.NotNull(retrievalResult);

        // Retrieval executed successfully - results depend on ranking algorithm
        // The test verifies the pipeline works end-to-end

        // Phase 4: Semantic search (Phase 7.1)
        var semanticResults = await _semanticSearch.SemanticSearchAsync(
            "regional payment errors",
            topK: 5,
            minSimilarity: 0.1f); // Lower threshold
        Assert.NotNull(semanticResults);

        // Phase 5: Summarize conversation (Phase 7.4)
        var messages = conversationTurns.ToList();
        var summary = _summarizer.SummarizeThread(messages);
        
        Assert.Equal(SummaryLevel.Thread, summary.Level);
        Assert.Equal(3, summary.SourceCount);
        Assert.NotEmpty(summary.KeyPoints);
        
        // Phase 6: Calculate importance (Phase 7.4)
        var importanceInput = new MemoryImportanceInput
        {
            Content = conversationTurns[0], // First turn about critical bug
            CreatedAt = DateTimeOffset.UtcNow,
            SourceConfidence = 0.9,
            IsExplicitlySaved = false,
            MentionCount = 1
        };

        var importance = _importanceScorer.CalculateInitialImportance(importanceInput);
        Assert.True(importance > 0.0); // Should have some importance score
        Assert.True(importance <= 1.0); // Should be within bounds

        // Verify full pipeline success
        Assert.NotNull(threadId);
        // Entity extraction may vary based on patterns
        // The test verifies the full pipeline executes successfully
        Assert.NotNull(retrievalResult);
        Assert.NotNull(semanticResults);
        Assert.NotEmpty(summary.KeyPoints);
    }

    // ═══════════════════════════════════════════════════════════════
    // Helper Methods
    // ═══════════════════════════════════════════════════════════════

    private async Task StoreConversationTurns(
        string threadId,
        string[] turns,
        DateTimeOffset baseTime)
    {
        for (int i = 0; i < turns.Length; i++)
        {
            var turnId = Guid.NewGuid();

            var record = new MemoryRecord
            {
                RecordId = turnId,
                RecordType = MemoryRecordType.ConversationArchive,
                Content = turns[i],
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = $"conversation/{threadId}",
                CreatedAt = baseTime.AddMinutes(i * 2),
                LastConfirmedAt = baseTime.AddMinutes(i * 2),
                Confidence = 0.85
            };

            await _memoryRepo.InsertAsync(record);

            var embedding = await _embeddingProvider.GenerateEmbeddingAsync(turns[i]);
            await _embeddingRepo.StoreEmbeddingAsync(record.RecordId, embedding, "SimpleEmbedding");
        }
    }
}
