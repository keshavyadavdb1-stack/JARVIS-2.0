using Microsoft.Extensions.Configuration;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Embeddings;
using JARVIS.MemoryAndKnowledge.KnowledgeGraph;
using JARVIS.MemoryAndKnowledge.Retrieval;
using JARVIS.MemoryAndKnowledge.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Public DI registration for the Memory and Knowledge module.
/// ADR-012: composition root calls this.
/// ADR-025: single IMemoryRetrieve facade — callers never know the backing store.
/// </summary>
public static class MemoryAndKnowledgeModule
{
    public static IServiceCollection AddMemoryAndKnowledge(this IServiceCollection services)
    {
        // Working memory — singleton ring buffer
        services.AddSingleton(sp => new WorkingMemory(events: sp.GetRequiredService<IEventBus>()));
        services.AddSingleton<ISessionFactTopics>(sp => sp.GetRequiredService<WorkingMemory>());

        // Phase 9: Real semantic embeddings
        // Uses SimpleEmbeddingProvider by default (deterministic hash-based)
        // To use ONNX: configure model path and register OnnxEmbeddingProvider instead
        // To use cloud: register CloudEmbeddingProvider (OpenAI, Cohere, etc.)
        services.AddSingleton<IEmbeddingProvider>(sp => 
        {
            IEmbeddingProvider baseProvider;
            
            // Option 1: Try ONNX model if available (bge-small-en-v1.5)
            var profileModel = sp.GetService<IConfiguration>()?["JARVIS:EmbeddingModelDirectory"];
            var modelPath = profileModel ?? JARVIS.Contracts.Common.InstallPaths.Find("models", "bge-small-en-v1.5");

            // Otherwise a copy in AppData
            if (profileModel is null && !Directory.Exists(modelPath))
            {
                modelPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "JARVIS",
                    "models",
                    "bge-small-en-v1.5");
            }

            if (Directory.Exists(modelPath) && 
                (File.Exists(Path.Combine(modelPath, "model_quantized.onnx")) || 
                 File.Exists(Path.Combine(modelPath, "model.onnx"))))
            {
                var logger = sp.GetRequiredService<ILogger<Embeddings.OnnxEmbeddingProvider>>();
                logger.LogInformation("[Embeddings] Using ONNX model from {Path}", modelPath);
                baseProvider = new Embeddings.OnnxEmbeddingProvider(modelPath, logger, dimensionSize: 384);
            }
            else
            {
                // Option 2: Fallback to SimpleEmbeddingProvider (deterministic, good enough for most cases)
                var fallbackLogger = sp.GetRequiredService<ILogger<SemanticVectorIndex>>();
                fallbackLogger.LogInformation("[Embeddings] Using SimpleEmbeddingProvider (384D hash-based embeddings)");
                baseProvider = new Embeddings.SimpleEmbeddingProvider(384);
            }
            
            // Phase 10: Wrap with caching provider for 500x performance boost
            var cacheLogger = sp.GetRequiredService<ILogger<Embeddings.CachedEmbeddingProvider>>();
            return new Embeddings.CachedEmbeddingProvider(baseProvider, cacheLogger);
        });

        // Phase 9: Semantic vector index (replaces bag-of-words)
        services.AddSingleton<IVectorMemoryIndex>(sp => new SemanticVectorIndex(
            sp.GetRequiredService<IEmbeddingProvider>(),
            sp.GetRequiredService<ILogger<SemanticVectorIndex>>()));

        // SQLite repository
        services.AddSingleton<MemoryRepository>(sp => new MemoryRepository(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<MemoryRepository>>()));

        // IFC-MK-01 IMemoryWrite
        services.AddSingleton<IMemoryWrite>(sp => new MemoryWriter(
            sp.GetRequiredService<MemoryRepository>(),
            sp.GetRequiredService<WorkingMemory>(),
            sp.GetRequiredService<IVectorMemoryIndex>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<ILogger<MemoryWriter>>(),
            sp.GetService<Security.IMemoryEncryption>()));  // Phase 8.1: Inject encryption

        // IFC-MK-02 IMemoryRetrieve
        // Phase 7.1: Use ContextualRetriever as the primary facade
        // (wraps base MemoryRetriever with enhanced ranking)
        services.AddSingleton<IMemoryRetrieve>(sp => new ContextualRetriever(
            sp.GetRequiredService<MemoryRetriever>(),
            sp.GetRequiredService<RetrievalRanker>(),
            sp.GetRequiredService<ILogger<ContextualRetriever>>()));

        // IFC-MK-03 IMemoryGovernance
        services.AddSingleton<IMemoryGovernance>(sp => new MemoryGovernance(
            sp.GetRequiredService<MemoryRepository>(),
            sp.GetRequiredService<WorkingMemory>(),
            sp.GetRequiredService<IVectorMemoryIndex>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<ILogger<MemoryGovernance>>(),
            sp.GetService<Security.IMemoryEncryption>()));

        // IFC-CM-01 IConversationHistory (Phase 4)
        services.AddSingleton<IConversationHistory>(sp => new SqliteConversationHistory(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<SqliteConversationHistory>>(),
            sp.GetRequiredService<Security.IMemoryEncryption>()));

        // IFC-CM-02 IEntityMemory (Phase 4)
        services.AddSingleton<IEntityMemory>(sp => new SqliteEntityMemory(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<SqliteEntityMemory>>()));

        // IFC-CM-03 IConversationContextBuilder (Phase 4)
        services.AddSingleton<IConversationContextBuilder>(sp => new ConversationContextBuilder(
            sp.GetRequiredService<IConversationHistory>(),
            sp.GetRequiredService<ILogger<ConversationContextBuilder>>(),
            sp.GetRequiredService<Security.IMemoryPIIDetector>()));

        // Phase 6: Knowledge Graph Repository
        services.AddSingleton<KnowledgeGraphRepository>(sp => new KnowledgeGraphRepository(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<KnowledgeGraphRepository>>()));

        // Phase 6: Embedding Repository (stores embeddings in SQLite)
        services.AddSingleton<EmbeddingRepository>(sp => new EmbeddingRepository(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<EmbeddingRepository>>()));

        // Phase 7.1: Enhanced Contextual Retrieval
        services.AddSingleton<MemoryRetriever>(sp => new MemoryRetriever(
            sp.GetRequiredService<MemoryRepository>(),
            sp.GetRequiredService<WorkingMemory>(),
            sp.GetRequiredService<IVectorMemoryIndex>(),
            sp.GetRequiredService<ILogger<MemoryRetriever>>(),
            sp.GetService<Security.IMemoryEncryption>(),
            sp.GetService<Security.IMemoryAccessControl>(),
            sp.GetService<Security.IMemoryAuditLog>()));

        services.AddSingleton<RetrievalRanker>(sp => new RetrievalRanker(
            sp.GetRequiredService<ILogger<RetrievalRanker>>()));

        services.AddSingleton<ContextualRetriever>(sp => new ContextualRetriever(
            sp.GetRequiredService<MemoryRetriever>(),
            sp.GetRequiredService<RetrievalRanker>(),
            sp.GetRequiredService<ILogger<ContextualRetriever>>()));

        services.AddSingleton<SemanticSearchEngine>(sp => new SemanticSearchEngine(
            sp.GetRequiredService<EmbeddingRepository>(),
            sp.GetRequiredService<IEmbeddingProvider>(),
            sp.GetRequiredService<MemoryRepository>(),
            sp.GetRequiredService<ILogger<SemanticSearchEngine>>()));

        // Phase 7.2: Conversation Threading
        services.AddSingleton<ConversationThreadManager>(sp => new ConversationThreadManager(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<ConversationThreadManager>>()));

        services.AddSingleton<TurnRelationshipTracker>(sp => new TurnRelationshipTracker(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<TurnRelationshipTracker>>()));

        services.AddSingleton<SessionGrouper>(sp => new SessionGrouper(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<ILogger<SessionGrouper>>()));

        // Phase 7.3: Knowledge Graph Enhancement
        services.AddSingleton<EntityExtractor>(sp => new EntityExtractor(
            sp.GetRequiredService<ILogger<EntityExtractor>>()));

        services.AddSingleton<RelationshipMiner>(sp => new RelationshipMiner(
            sp.GetRequiredService<ILogger<RelationshipMiner>>()));

        services.AddSingleton<EntityLinker>(sp => new EntityLinker(
            sp.GetRequiredService<ILogger<EntityLinker>>()));

        services.AddSingleton<GraphEnricher>(sp => new GraphEnricher(
            sp.GetRequiredService<EntityExtractor>(),
            sp.GetRequiredService<RelationshipMiner>(),
            sp.GetRequiredService<EntityLinker>(),
            sp.GetRequiredService<KnowledgeGraphRepository>(),
            sp.GetRequiredService<ILogger<GraphEnricher>>()));

        // Phase 7.4: Memory Consolidation & Summarization
        services.AddSingleton<Consolidation.MemoryConsolidator>(sp => new Consolidation.MemoryConsolidator(
            sp.GetRequiredService<ILogger<Consolidation.MemoryConsolidator>>()));

        services.AddSingleton<Consolidation.MemorySummarizer>(sp => new Consolidation.MemorySummarizer(
            sp.GetRequiredService<ILogger<Consolidation.MemorySummarizer>>()));

        services.AddSingleton<Consolidation.ImportanceScorer>(sp => new Consolidation.ImportanceScorer(
            sp.GetRequiredService<ILogger<Consolidation.ImportanceScorer>>()));

        services.AddSingleton<Consolidation.ConsolidationOrchestrator>(sp => new Consolidation.ConsolidationOrchestrator(
            sp.GetRequiredService<Consolidation.MemoryConsolidator>(),
            sp.GetRequiredService<Consolidation.MemorySummarizer>(),
            sp.GetRequiredService<Consolidation.ImportanceScorer>(),
            sp.GetRequiredService<ILogger<Consolidation.ConsolidationOrchestrator>>(),
            sp.GetRequiredService<MemoryRepository>(),
            sp.GetRequiredService<Security.IMemoryEncryption>()));

        // Phase 7.2/7.3/7.4: Automatic enrichment orchestration
        services.AddSingleton<MemoryEnrichmentService>(sp => new MemoryEnrichmentService(
            sp.GetRequiredService<GraphEnricher>(),
            sp.GetRequiredService<Consolidation.ConsolidationOrchestrator>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<ILogger<MemoryEnrichmentService>>(),
            sp.GetRequiredService<MemoryRepository>()));

        // Fact extraction service (regex + AI-assisted)
        services.AddSingleton<FactExtractor>(sp => new FactExtractor(
            sp.GetRequiredService<ILogger<FactExtractor>>()));

        // Phase 7.4: Scheduled consolidation (background hosted service)
        // Register as hosted service for automatic startup
        // To disable, remove this registration or set ConsolidationScheduleConfig.Enabled = false
        services.AddHostedService<MemoryConsolidationHostedService>();

        // Phase 8.1: Memory Encryption
        services.AddSingleton<Security.IMemoryEncryption>(sp =>
        {
            var service = new Security.MemoryEncryptionService(
                sp.GetRequiredService<ISecretsAdapter>(),
                sp.GetRequiredService<ILogger<Security.MemoryEncryptionService>>());
            
            // Initialize encryption service on startup
            service.InitializeAsync().GetAwaiter().GetResult();
            
            return service;
        });

        // Phase 8.3: Memory Audit Log (register before access control)
        services.AddSingleton<Security.IMemoryAuditLog, Security.MemoryAuditLogService>();

        // Phase 8.2: Memory Access Control (receives audit log)
        services.AddSingleton<Security.IMemoryAccessControl>(sp =>
            new Security.MemoryAccessControlService(
                sp.GetRequiredService<JarvisDatabase>(),
                sp.GetRequiredService<ILogger<Security.MemoryAccessControlService>>(),
                sp.GetRequiredService<Security.IMemoryAuditLog>()));

        // Phase 8.4: Consent Management
        services.AddSingleton<Security.IMemoryConsent>(sp =>
            new Security.MemoryConsentService(
                sp.GetRequiredService<JarvisDatabase>(),
                sp.GetRequiredService<ILogger<Security.MemoryConsentService>>(),
                sp.GetRequiredService<Security.IMemoryAuditLog>()));

        // Phase 8.5: PII Detection
        services.AddSingleton<Security.IMemoryPIIDetector, Security.MemoryPIIDetectorService>();

        // Phase 11: Analytics
        services.AddSingleton<Analytics.IMemoryAnalytics>(sp =>
            new Analytics.MemoryAnalyticsService(
                sp.GetRequiredService<MemoryRepository>(),
                sp.GetRequiredService<ILogger<Analytics.MemoryAnalyticsService>>()));

        return services;
    }
}

