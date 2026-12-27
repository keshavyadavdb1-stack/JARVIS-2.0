using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.KnowledgeGraph;

/// <summary>
/// Phase 7.3: Links extracted entities to knowledge graph nodes.
/// Performs entity resolution with fuzzy matching and confidence-based merging.
/// </summary>
public sealed class EntityLinker
{
    private readonly ILogger<EntityLinker> _logger;
    private const double ExactMatchThreshold = 1.0;
    private const double FuzzyMatchThreshold = 0.85;
    private const double MergeConfidenceThreshold = 0.7;

    public EntityLinker(ILogger<EntityLinker> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Link an extracted entity to a knowledge graph node.
    /// Returns the node ID (existing or newly created).
    /// </summary>
    public async Task<string> LinkEntityAsync(
        ExtractedEntity entity,
        KnowledgeGraphRepository graphRepo,
        CancellationToken ct = default)
    {
        // Step 1: Try exact match on label and type
        var exactMatch = await FindExactMatchAsync(entity, graphRepo, ct);
        if (exactMatch != null)
        {
            // Update node properties with new information
            await UpdateNodeFromEntityAsync(exactMatch, entity, graphRepo, ct);
            
            _logger.LogDebug(
                "[EntityLinker] Linked entity '{Entity}' to existing node {NodeId} (exact match)",
                entity.Value, exactMatch);
            
            return exactMatch;
        }

        // Step 2: Try fuzzy match on label
        var fuzzyMatch = await FindFuzzyMatchAsync(entity, graphRepo, ct);
        if (fuzzyMatch != null)
        {
            // Merge if confidence is high enough
            if (entity.Confidence >= MergeConfidenceThreshold)
            {
                await UpdateNodeFromEntityAsync(fuzzyMatch.NodeId, entity, graphRepo, ct);
                
                _logger.LogDebug(
                    "[EntityLinker] Linked entity '{Entity}' to existing node {NodeId} (fuzzy match, similarity: {Similarity})",
                    entity.Value, fuzzyMatch.NodeId, fuzzyMatch.Similarity);
                
                return fuzzyMatch.NodeId;
            }
        }

        // Step 3: No good match found, create new node
        var nodeId = await CreateNodeFromEntityAsync(entity, graphRepo, ct);
        
        _logger.LogDebug(
            "[EntityLinker] Created new node {NodeId} for entity '{Entity}'",
            nodeId, entity.Value);
        
        return nodeId;
    }

    /// <summary>
    /// Link multiple entities and create relationships between them.
    /// </summary>
    public async Task<Dictionary<string, string>> LinkEntitiesAsync(
        List<ExtractedEntity> entities,
        KnowledgeGraphRepository graphRepo,
        CancellationToken ct = default)
    {
        var entityToNodeMap = new Dictionary<string, string>();

        foreach (var entity in entities)
        {
            var nodeId = await LinkEntityAsync(entity, graphRepo, ct);
            entityToNodeMap[entity.Value] = nodeId;
        }

        _logger.LogInformation(
            "[EntityLinker] Linked {Count} entities to graph nodes",
            entities.Count);

        return entityToNodeMap;
    }

    /// <summary>
    /// Link relationships to graph edges.
    /// </summary>
    public async Task<List<string>> LinkRelationshipsAsync(
        List<EntityRelationship> relationships,
        Dictionary<string, string> entityToNodeMap,
        KnowledgeGraphRepository graphRepo,
        CancellationToken ct = default)
    {
        var edgeIds = new List<string>();

        foreach (var relationship in relationships)
        {
            if (!entityToNodeMap.TryGetValue(relationship.SourceEntity, out var sourceNodeId))
            {
                _logger.LogWarning(
                    "[EntityLinker] Source entity '{Entity}' not found in mapping",
                    relationship.SourceEntity);
                continue;
            }

            if (!entityToNodeMap.TryGetValue(relationship.TargetEntity, out var targetNodeId))
            {
                _logger.LogWarning(
                    "[EntityLinker] Target entity '{Entity}' not found in mapping",
                    relationship.TargetEntity);
                continue;
            }

            // Check if edge already exists
            var existingEdges = await graphRepo.GetEdgesFromNodeAsync(sourceNodeId, relationship.RelationType.ToString(), ct);
            var existingEdge = existingEdges.FirstOrDefault(e => e.TargetId == targetNodeId);

            if (existingEdge != null)
            {
                // Edge already exists, optionally update weight/properties
                _logger.LogDebug(
                    "[EntityLinker] Edge already exists: {EdgeId} ({Source} -> {Target})",
                    existingEdge.Id, sourceNodeId, targetNodeId);
                edgeIds.Add(existingEdge.Id);
            }
            else
            {
                // Create new edge
                var edgeId = await graphRepo.CreateEdgeAsync(
                    sourceNodeId,
                    targetNodeId,
                    relationship.RelationType.ToString(),
                    relationship.Properties,
                    ct);

                edgeIds.Add(edgeId);

                _logger.LogDebug(
                    "[EntityLinker] Created edge {EdgeId} ({Source} --{Relation}--> {Target})",
                    edgeId, sourceNodeId, relationship.RelationType, targetNodeId);
            }
        }

        _logger.LogInformation(
            "[EntityLinker] Linked {Count} relationships to graph edges",
            edgeIds.Count);

        return edgeIds;
    }

    private async Task<string?> FindExactMatchAsync(
        ExtractedEntity entity,
        KnowledgeGraphRepository graphRepo,
        CancellationToken ct)
    {
        // Search for nodes with exact label match and same type
        var candidates = await graphRepo.SearchNodesByLabelAsync(entity.Value, ct);
        
        var exactMatch = candidates.FirstOrDefault(node =>
            string.Equals(node.Label, entity.Value, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(node.Type, entity.Type.ToString(), StringComparison.OrdinalIgnoreCase));

        return exactMatch?.Id;
    }

    private async Task<FuzzyMatch?> FindFuzzyMatchAsync(
        ExtractedEntity entity,
        KnowledgeGraphRepository graphRepo,
        CancellationToken ct)
    {
        // Get candidates of the same type
        var candidates = await graphRepo.GetNodesByTypeAsync(entity.Type.ToString(), ct);

        FuzzyMatch? bestMatch = null;
        double bestSimilarity = 0;

        foreach (var candidate in candidates)
        {
            var similarity = CalculateStringSimilarity(entity.Value, candidate.Label);
            if (similarity >= FuzzyMatchThreshold && similarity > bestSimilarity)
            {
                bestSimilarity = similarity;
                bestMatch = new FuzzyMatch(candidate.Id, similarity);
            }
        }

        return bestMatch;
    }

    private async Task<string> CreateNodeFromEntityAsync(
        ExtractedEntity entity,
        KnowledgeGraphRepository graphRepo,
        CancellationToken ct)
    {
        var properties = new Dictionary<string, object>
        {
            { "confidence", entity.Confidence },
            { "first_seen", DateTimeOffset.UtcNow.ToUnixTimeSeconds() },
            { "mention_count", 1 }
        };

        if (entity.Properties != null)
        {
            foreach (var prop in entity.Properties)
            {
                properties[prop.Key] = prop.Value;
            }
        }

        return await graphRepo.CreateNodeAsync(
            entity.Type.ToString(),
            entity.Value,
            properties,
            ct);
    }

    private async Task UpdateNodeFromEntityAsync(
        string nodeId,
        ExtractedEntity entity,
        KnowledgeGraphRepository graphRepo,
        CancellationToken ct)
    {
        // Get existing node
        var node = await graphRepo.GetNodeAsync(nodeId, ct);
        if (node == null)
            return;

        // Update properties
        var properties = node.Properties ?? new Dictionary<string, object>();
        
        // Increment mention count
        if (properties.TryGetValue("mention_count", out var countObj))
        {
            var count = ConvertToLong(countObj);
            properties["mention_count"] = count + 1;
        }
        else
        {
            properties["mention_count"] = 1;
        }

        // Update last seen
        properties["last_seen"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Update confidence (take max)
        if (properties.TryGetValue("confidence", out var confObj))
        {
            var existingConf = ConvertToDouble(confObj);
            properties["confidence"] = Math.Max(existingConf, entity.Confidence);
        }
        else
        {
            properties["confidence"] = entity.Confidence;
        }

        await graphRepo.UpdateNodePropertiesAsync(nodeId, properties, ct);
    }

    private static long ConvertToLong(object value)
    {
        return value switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            System.Text.Json.JsonElement je => je.GetInt64(),
            _ => Convert.ToInt64(value)
        };
    }

    private static double ConvertToDouble(object value)
    {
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

    private double CalculateStringSimilarity(string str1, string str2)
    {
        // Simplified Levenshtein-based similarity
        if (string.Equals(str1, str2, StringComparison.OrdinalIgnoreCase))
            return 1.0;

        str1 = str1.ToLowerInvariant();
        str2 = str2.ToLowerInvariant();

        var distance = LevenshteinDistance(str1, str2);
        var maxLength = Math.Max(str1.Length, str2.Length);
        
        return 1.0 - ((double)distance / maxLength);
    }

    private int LevenshteinDistance(string str1, string str2)
    {
        var len1 = str1.Length;
        var len2 = str2.Length;
        var matrix = new int[len1 + 1, len2 + 1];

        for (int i = 0; i <= len1; i++)
            matrix[i, 0] = i;
        
        for (int j = 0; j <= len2; j++)
            matrix[0, j] = j;

        for (int i = 1; i <= len1; i++)
        {
            for (int j = 1; j <= len2; j++)
            {
                var cost = str1[i - 1] == str2[j - 1] ? 0 : 1;
                matrix[i, j] = Math.Min(
                    Math.Min(matrix[i - 1, j] + 1, matrix[i, j - 1] + 1),
                    matrix[i - 1, j - 1] + cost);
            }
        }

        return matrix[len1, len2];
    }

    private sealed record FuzzyMatch(string NodeId, double Similarity);
}
