using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.KnowledgeGraph;

/// <summary>
/// Phase 7.3: Orchestrates entity extraction, relationship mining, and graph linking.
/// Enriches the knowledge graph from conversation memory.
/// </summary>
public sealed class GraphEnricher
{
    private readonly EntityExtractor _extractor;
    private readonly RelationshipMiner _miner;
    private readonly EntityLinker _linker;
    private readonly KnowledgeGraphRepository _graphRepo;
    private readonly ILogger<GraphEnricher> _logger;

    public GraphEnricher(
        EntityExtractor extractor,
        RelationshipMiner miner,
        EntityLinker linker,
        KnowledgeGraphRepository graphRepo,
        ILogger<GraphEnricher> logger)
    {
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        _miner = miner ?? throw new ArgumentNullException(nameof(miner));
        _linker = linker ?? throw new ArgumentNullException(nameof(linker));
        _graphRepo = graphRepo ?? throw new ArgumentNullException(nameof(graphRepo));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Enrich the knowledge graph from a memory record.
    /// </summary>
    public async Task<GraphEnrichmentResult> EnrichFromMemoryAsync(
        MemoryRecord record,
        CancellationToken ct = default)
    {
        if (record == null)
            throw new ArgumentNullException(nameof(record));

        _logger.LogDebug(
            "[GraphEnricher] Starting enrichment for memory record {RecordId}",
            record.RecordId);

        var startTime = DateTimeOffset.UtcNow;

        try
        {
            // Extract entities from memory content
            var entities = _extractor.ExtractEntities(record.Content);

            if (entities.Count == 0)
            {
                _logger.LogDebug(
                    "[GraphEnricher] No entities extracted from record {RecordId}",
                    record.RecordId);
                
                return new GraphEnrichmentResult
                {
                    Success = true,
                    EntitiesExtracted = 0,
                    RelationshipsMined = 0,
                    NodesCreated = 0,
                    EdgesCreated = 0,
                    Duration = DateTimeOffset.UtcNow - startTime
                };
            }

            // Mine relationships between entities
            var relationships = _miner.MineRelationships(entities, record.Content);

            // Link entities to graph nodes
            var entityToNodeMap = await _linker.LinkEntitiesAsync(entities, _graphRepo, ct);

            // Link relationships to graph edges
            var edgeIds = await _linker.LinkRelationshipsAsync(relationships, entityToNodeMap, _graphRepo, ct);

            var duration = DateTimeOffset.UtcNow - startTime;

            _logger.LogInformation(
                "[GraphEnricher] Enriched record {RecordId}: {Entities} entities, {Relationships} relationships, {Duration}ms",
                record.RecordId, entities.Count, relationships.Count, duration.TotalMilliseconds);

            return new GraphEnrichmentResult
            {
                Success = true,
                EntitiesExtracted = entities.Count,
                RelationshipsMined = relationships.Count,
                NodesCreated = entityToNodeMap.Count,
                EdgesCreated = edgeIds.Count,
                NodeIds = entityToNodeMap.Values.ToList(),
                EdgeIds = edgeIds,
                Duration = duration
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[GraphEnricher] Failed to enrich record {RecordId}",
                record.RecordId);

            return new GraphEnrichmentResult
            {
                Success = false,
                ErrorMessage = ex.Message,
                Duration = DateTimeOffset.UtcNow - startTime
            };
        }
    }

    /// <summary>
    /// Enrich the knowledge graph from a conversation turn.
    /// </summary>
    public async Task<GraphEnrichmentResult> EnrichFromConversationAsync(
        string turnId,
        string text,
        string? conversationTopic = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Text cannot be empty", nameof(text));

        _logger.LogDebug(
            "[GraphEnricher] Starting enrichment for conversation turn {TurnId}",
            turnId);

        var startTime = DateTimeOffset.UtcNow;

        try
        {
            // Create extraction context
            var extractionContext = conversationTopic != null
                ? new ExtractionContext(ConversationTopic: conversationTopic)
                : null;

            // Extract entities
            var entities = _extractor.ExtractEntities(text, extractionContext);

            if (entities.Count == 0)
            {
                return new GraphEnrichmentResult
                {
                    Success = true,
                    EntitiesExtracted = 0,
                    Duration = DateTimeOffset.UtcNow - startTime
                };
            }

            // Mine relationships
            var relationships = _miner.MineRelationships(entities, text);

            // Link to graph
            var entityToNodeMap = await _linker.LinkEntitiesAsync(entities, _graphRepo, ct);
            var edgeIds = await _linker.LinkRelationshipsAsync(relationships, entityToNodeMap, _graphRepo, ct);

            var duration = DateTimeOffset.UtcNow - startTime;

            _logger.LogInformation(
                "[GraphEnricher] Enriched turn {TurnId}: {Entities} entities, {Relationships} relationships",
                turnId, entities.Count, relationships.Count);

            return new GraphEnrichmentResult
            {
                Success = true,
                EntitiesExtracted = entities.Count,
                RelationshipsMined = relationships.Count,
                NodesCreated = entityToNodeMap.Count,
                EdgesCreated = edgeIds.Count,
                NodeIds = entityToNodeMap.Values.ToList(),
                EdgeIds = edgeIds,
                Duration = duration
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[GraphEnricher] Failed to enrich turn {TurnId}",
                turnId);

            return new GraphEnrichmentResult
            {
                Success = false,
                ErrorMessage = ex.Message,
                Duration = DateTimeOffset.UtcNow - startTime
            };
        }
    }

    /// <summary>
    /// Batch enrich multiple memory records for efficiency.
    /// </summary>
    public async Task<BatchEnrichmentResult> EnrichBatchAsync(
        List<MemoryRecord> records,
        CancellationToken ct = default)
    {
        if (records == null || records.Count == 0)
            throw new ArgumentException("Records list cannot be empty", nameof(records));

        _logger.LogInformation(
            "[GraphEnricher] Starting batch enrichment for {Count} records",
            records.Count);

        var startTime = DateTimeOffset.UtcNow;
        var results = new List<GraphEnrichmentResult>();

        foreach (var record in records)
        {
            var result = await EnrichFromMemoryAsync(record, ct);
            results.Add(result);
        }

        var duration = DateTimeOffset.UtcNow - startTime;
        var successful = results.Count(r => r.Success);

        _logger.LogInformation(
            "[GraphEnricher] Batch enrichment complete: {Successful}/{Total} successful, {Duration}ms",
            successful, records.Count, duration.TotalMilliseconds);

        return new BatchEnrichmentResult
        {
            TotalRecords = records.Count,
            SuccessfulEnrichments = successful,
            FailedEnrichments = records.Count - successful,
            TotalEntitiesExtracted = results.Sum(r => r.EntitiesExtracted),
            TotalRelationshipsMined = results.Sum(r => r.RelationshipsMined),
            TotalNodesCreated = results.Sum(r => r.NodesCreated),
            TotalEdgesCreated = results.Sum(r => r.EdgesCreated),
            Duration = duration,
            IndividualResults = results
        };
    }

    /// <summary>
    /// Get context about an entity from the knowledge graph.
    /// Returns neighboring nodes and relationships.
    /// </summary>
    public async Task<EntityContext> GetEntityContextAsync(
        string entityId,
        int maxDepth = 2,
        CancellationToken ct = default)
    {
        var node = await _graphRepo.GetNodeAsync(entityId, ct);
        if (node == null)
        {
            return new EntityContext
            {
                EntityId = entityId,
                Found = false
            };
        }

        // Get neighbors
        var neighbors = await _graphRepo.GetNeighborsAsync(entityId, maxDepth, ct);

        // Get outgoing edges
        var outgoingEdges = await _graphRepo.GetOutgoingEdgesAsync(entityId, ct);

        // Get incoming edges
        var incomingEdges = await _graphRepo.GetIncomingEdgesAsync(entityId, ct);

        _logger.LogDebug(
            "[GraphEnricher] Retrieved context for entity {EntityId}: {Neighbors} neighbors, {Outgoing} outgoing, {Incoming} incoming",
            entityId, neighbors.Count, outgoingEdges.Count, incomingEdges.Count);

        return new EntityContext
        {
            EntityId = entityId,
            Found = true,
            Node = node,
            Neighbors = neighbors,
            OutgoingRelationships = outgoingEdges,
            IncomingRelationships = incomingEdges
        };
    }
}

/// <summary>
/// Result of enriching the knowledge graph from a single source.
/// </summary>
public sealed class GraphEnrichmentResult
{
    public bool Success { get; init; }
    public int EntitiesExtracted { get; init; }
    public int RelationshipsMined { get; init; }
    public int NodesCreated { get; init; }
    public int EdgesCreated { get; init; }
    public List<string> NodeIds { get; init; } = new();
    public List<string> EdgeIds { get; init; } = new();
    public string? ErrorMessage { get; init; }
    public TimeSpan Duration { get; init; }
}

/// <summary>
/// Result of batch enrichment operation.
/// </summary>
public sealed class BatchEnrichmentResult
{
    public int TotalRecords { get; init; }
    public int SuccessfulEnrichments { get; init; }
    public int FailedEnrichments { get; init; }
    public int TotalEntitiesExtracted { get; init; }
    public int TotalRelationshipsMined { get; init; }
    public int TotalNodesCreated { get; init; }
    public int TotalEdgesCreated { get; init; }
    public TimeSpan Duration { get; init; }
    public List<GraphEnrichmentResult> IndividualResults { get; init; } = new();
}

/// <summary>
/// Context information about an entity in the knowledge graph.
/// </summary>
public sealed class EntityContext
{
    public string EntityId { get; init; } = string.Empty;
    public bool Found { get; init; }
    public GraphNode? Node { get; init; }
    public List<GraphNode> Neighbors { get; init; } = new();
    public List<GraphEdge> OutgoingRelationships { get; init; } = new();
    public List<GraphEdge> IncomingRelationships { get; init; } = new();
}
