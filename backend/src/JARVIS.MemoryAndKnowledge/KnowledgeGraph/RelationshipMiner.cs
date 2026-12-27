using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.KnowledgeGraph;

/// <summary>
/// Phase 7.3: Discovers relationships between extracted entities.
/// Analyzes co-occurrence, semantic proximity, and contextual patterns.
/// </summary>
public sealed class RelationshipMiner
{
    private readonly ILogger<RelationshipMiner> _logger;

    public RelationshipMiner(ILogger<RelationshipMiner> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Mine relationships between entities in the same text.
    /// </summary>
    public List<EntityRelationship> MineRelationships(
        List<ExtractedEntity> entities,
        string text,
        MiningContext? context = null)
    {
        if (entities == null || entities.Count < 2)
            return new List<EntityRelationship>();

        var relationships = new List<EntityRelationship>();

        // Co-occurrence relationships (entities appearing together)
        relationships.AddRange(MineCooccurrence(entities, text));

        // Semantic relationships (based on context and patterns)
        relationships.AddRange(MineSemanticRelationships(entities, text));

        // Temporal relationships (time-based connections)
        relationships.AddRange(MineTemporalRelationships(entities, text));

        // Remove duplicates and low-confidence relationships
        relationships = FilterRelationships(relationships, minConfidence: 0.3);

        _logger.LogDebug(
            "[RelationshipMiner] Mined {Count} relationships from {EntityCount} entities",
            relationships.Count, entities.Count);

        return relationships;
    }

    private List<EntityRelationship> MineCooccurrence(List<ExtractedEntity> entities, string text)
    {
        var relationships = new List<EntityRelationship>();

        // Create relationships for entities that appear close together
        for (int i = 0; i < entities.Count; i++)
        {
            for (int j = i + 1; j < entities.Count; j++)
            {
                var entity1 = entities[i];
                var entity2 = entities[j];

                // Calculate distance between entities in text
                var distance = Math.Abs(entity1.StartIndex - entity2.StartIndex);
                var proximityScore = CalculateProximityScore(distance);

                if (proximityScore > 0.3)
                {
                    relationships.Add(new EntityRelationship
                    {
                        SourceEntity = entity1.Value,
                        TargetEntity = entity2.Value,
                        RelationType = RelationType.MentionedWith,
                        Confidence = proximityScore * 0.8, // Scale down for co-occurrence
                        Properties = new Dictionary<string, object>
                        {
                            { "distance", distance },
                            { "proximity_score", proximityScore }
                        }
                    });
                }
            }
        }

        return relationships;
    }

    private List<EntityRelationship> MineSemanticRelationships(List<ExtractedEntity> entities, string text)
    {
        var relationships = new List<EntityRelationship>();

        // Pattern: Person + Location (Person works_in/lives_in/visits Location)
        var persons = entities.Where(e => e.Type == EntityType.Person).ToList();
        var locations = entities.Where(e => e.Type == EntityType.Location).ToList();

        foreach (var person in persons)
        {
            foreach (var location in locations)
            {
                var relationPattern = FindRelationPattern(text, person, location, new[] { "in", "at", "to", "from", "works in", "lives in", "visited" });
                if (relationPattern != null)
                {
                    relationships.Add(new EntityRelationship
                    {
                        SourceEntity = person.Value,
                        TargetEntity = location.Value,
                        RelationType = RelationType.LocatedIn,
                        Confidence = 0.75,
                        Properties = new Dictionary<string, object>
                        {
                            { "pattern", relationPattern }
                        }
                    });
                }
            }
        }

        // Pattern: Person + Organization (Person works_for Organization)
        var organizations = entities.Where(e => e.Type == EntityType.Organization).ToList();

        foreach (var person in persons)
        {
            foreach (var org in organizations)
            {
                var relationPattern = FindRelationPattern(text, person, org, new[] { "works for", "works at", "employed by", "CEO of", "at" });
                if (relationPattern != null)
                {
                    relationships.Add(new EntityRelationship
                    {
                        SourceEntity = person.Value,
                        TargetEntity = org.Value,
                        RelationType = RelationType.WorksFor,
                        Confidence = 0.8,
                        Properties = new Dictionary<string, object>
                        {
                            { "pattern", relationPattern }
                        }
                    });
                }
            }
        }

        // Pattern: Organization + Location (Organization located_in Location)
        foreach (var org in organizations)
        {
            foreach (var location in locations)
            {
                var relationPattern = FindRelationPattern(text, org, location, new[] { "in", "at", "based in", "headquartered in" });
                if (relationPattern != null)
                {
                    relationships.Add(new EntityRelationship
                    {
                        SourceEntity = org.Value,
                        TargetEntity = location.Value,
                        RelationType = RelationType.LocatedIn,
                        Confidence = 0.75,
                        Properties = new Dictionary<string, object>
                        {
                            { "pattern", relationPattern }
                        }
                    });
                }
            }
        }

        return relationships;
    }

    private List<EntityRelationship> MineTemporalRelationships(List<ExtractedEntity> entities, string text)
    {
        var relationships = new List<EntityRelationship>();

        // Find entities mentioned with temporal context
        var temporalEntities = entities.Where(e => e.Type == EntityType.DateTime).ToList();
        var otherEntities = entities.Where(e => e.Type != EntityType.DateTime).ToList();

        foreach (var temporal in temporalEntities)
        {
            foreach (var entity in otherEntities)
            {
                // Check if entity is mentioned near the temporal reference
                var distance = Math.Abs(temporal.StartIndex - entity.StartIndex);
                if (distance < 50) // Within 50 characters
                {
                    relationships.Add(new EntityRelationship
                    {
                        SourceEntity = entity.Value,
                        TargetEntity = temporal.Value,
                        RelationType = RelationType.RelatedTo,
                        Confidence = 0.6,
                        Properties = new Dictionary<string, object>
                        {
                            { "temporal", true },
                            { "distance", distance }
                        }
                    });
                }
            }
        }

        return relationships;
    }

    private string? FindRelationPattern(string text, ExtractedEntity entity1, ExtractedEntity entity2, string[] patterns)
    {
        // Determine order: which entity comes first in text
        int start, end;
        if (entity1.StartIndex < entity2.StartIndex)
        {
            // entity1 comes first: text between entity1.EndIndex and entity2.StartIndex
            start = entity1.EndIndex;
            end = entity2.StartIndex;
        }
        else
        {
            // entity2 comes first: text between entity2.EndIndex and entity1.StartIndex
            start = entity2.EndIndex;
            end = entity1.StartIndex;
        }

        if (end - start > 100 || start >= end) // Too far apart or wrong order
            return null;

        var betweenText = text.Substring(start, end - start).ToLowerInvariant();

        foreach (var pattern in patterns)
        {
            if (betweenText.Contains(pattern))
                return pattern;
        }

        return null;
    }

    private double CalculateProximityScore(int distance)
    {
        // Exponential decay based on distance
        // Close entities (< 20 chars) get high scores
        // Distant entities (> 200 chars) get very low scores
        if (distance < 20) return 1.0;
        if (distance < 50) return 0.8;
        if (distance < 100) return 0.6;
        if (distance < 200) return 0.4;
        return 0.2;
    }

    private List<EntityRelationship> FilterRelationships(List<EntityRelationship> relationships, double minConfidence)
    {
        // Remove duplicates and low-confidence relationships
        var filtered = new Dictionary<string, EntityRelationship>();

        foreach (var rel in relationships.OrderByDescending(r => r.Confidence))
        {
            if (rel.Confidence < minConfidence)
                continue;

            var key = $"{rel.SourceEntity}:{rel.RelationType}:{rel.TargetEntity}";
            if (!filtered.ContainsKey(key))
            {
                filtered[key] = rel;
            }
        }

        return filtered.Values.ToList();
    }
}

/// <summary>
/// Optional context to improve relationship mining.
/// </summary>
public sealed record MiningContext(
    string? ConversationTopic = null,
    Dictionary<string, string>? KnownRelationships = null);

/// <summary>
/// A discovered relationship between two entities.
/// </summary>
public sealed class EntityRelationship
{
    public string SourceEntity { get; init; } = string.Empty;
    public string TargetEntity { get; init; } = string.Empty;
    public RelationType RelationType { get; init; }
    public double Confidence { get; init; }
    public Dictionary<string, object>? Properties { get; init; }
}

/// <summary>
/// Types of relationships between entities.
/// </summary>
public enum RelationType
{
    /// <summary>Entities mentioned together in text</summary>
    MentionedWith,

    /// <summary>Generic semantic relationship</summary>
    RelatedTo,

    /// <summary>Hierarchical relationship (A is part of B)</summary>
    PartOf,

    /// <summary>Spatial relationship (A is located in B)</summary>
    LocatedIn,

    /// <summary>Employment relationship (Person works for Organization)</summary>
    WorksFor,

    /// <summary>Custom domain-specific relationship</summary>
    Custom
}
