using System.Linq;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Threading;

/// <summary>
/// Phase 7.2: Tracks relationships between conversation turns.
/// Detects follow-ups, clarifications, references, and corrections.
/// </summary>
public sealed class TurnRelationshipTracker
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<TurnRelationshipTracker> _logger;

    public TurnRelationshipTracker(
        JarvisDatabase db,
        ILogger<TurnRelationshipTracker> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Record a relationship between two turns.
    /// </summary>
    public async Task<string> RecordRelationshipAsync(
        string sourceTurnId,
        string targetTurnId,
        TurnRelationshipType relationshipType,
        double confidence = 1.0,
        CancellationToken ct = default)
    {
        var relationshipId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO turn_relationships 
                (relationship_id, source_turn_id, target_turn_id, relationship_type, confidence, created_at)
            VALUES 
                (@relationshipId, @sourceTurnId, @targetTurnId, @relationshipType, @confidence, @createdAt)
            """;
        cmd.Parameters.AddWithValue("@relationshipId", relationshipId);
        cmd.Parameters.AddWithValue("@sourceTurnId", sourceTurnId);
        cmd.Parameters.AddWithValue("@targetTurnId", targetTurnId);
        cmd.Parameters.AddWithValue("@relationshipType", FormatRelationshipType(relationshipType));
        cmd.Parameters.AddWithValue("@confidence", confidence);
        cmd.Parameters.AddWithValue("@createdAt", now);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogDebug(
            "[TurnRelationships] Recorded {Type} relationship: {Source} → {Target} (confidence: {Confidence})",
            relationshipType, sourceTurnId, targetTurnId, confidence);

        return relationshipId;
    }

    /// <summary>
    /// Get all relationships for a turn (both incoming and outgoing).
    /// </summary>
    public async Task<List<TurnRelationship>> GetRelationshipsForTurnAsync(
        string turnId,
        CancellationToken ct = default)
    {
        var relationships = new List<TurnRelationship>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT relationship_id, source_turn_id, target_turn_id, relationship_type, confidence, created_at
            FROM turn_relationships
            WHERE source_turn_id = @turnId OR target_turn_id = @turnId
            ORDER BY created_at ASC
            """;
        cmd.Parameters.AddWithValue("@turnId", turnId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            relationships.Add(new TurnRelationship
            {
                RelationshipId = reader.GetString(0),
                SourceTurnId = reader.GetString(1),
                TargetTurnId = reader.GetString(2),
                RelationshipType = ParseRelationshipType(reader.GetString(3)),
                Confidence = reader.GetDouble(4),
                CreatedAt = reader.GetInt64(5)
            });
        }

        return relationships;
    }

    /// <summary>
    /// Get outgoing relationships from a turn (this turn references others).
    /// </summary>
    public async Task<List<TurnRelationship>> GetOutgoingRelationshipsAsync(
        string sourceTurnId,
        TurnRelationshipType? filterType = null,
        CancellationToken ct = default)
    {
        var relationships = new List<TurnRelationship>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();

        if (filterType.HasValue)
        {
            cmd.CommandText = """
                SELECT relationship_id, source_turn_id, target_turn_id, relationship_type, confidence, created_at
                FROM turn_relationships
                WHERE source_turn_id = @turnId AND relationship_type = @type
                ORDER BY created_at ASC
                """;
            cmd.Parameters.AddWithValue("@turnId", sourceTurnId);
            cmd.Parameters.AddWithValue("@type", filterType.Value.ToString().ToLowerInvariant());
        }
        else
        {
            cmd.CommandText = """
                SELECT relationship_id, source_turn_id, target_turn_id, relationship_type, confidence, created_at
                FROM turn_relationships
                WHERE source_turn_id = @turnId
                ORDER BY created_at ASC
                """;
            cmd.Parameters.AddWithValue("@turnId", sourceTurnId);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            relationships.Add(new TurnRelationship
            {
                RelationshipId = reader.GetString(0),
                SourceTurnId = reader.GetString(1),
                TargetTurnId = reader.GetString(2),
                RelationshipType = ParseRelationshipType(reader.GetString(3)),
                Confidence = reader.GetDouble(4),
                CreatedAt = reader.GetInt64(5)
            });
        }

        return relationships;
    }

    /// <summary>
    /// Get incoming relationships to a turn (others reference this turn).
    /// </summary>
    public async Task<List<TurnRelationship>> GetIncomingRelationshipsAsync(
        string targetTurnId,
        TurnRelationshipType? filterType = null,
        CancellationToken ct = default)
    {
        var relationships = new List<TurnRelationship>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();

        if (filterType.HasValue)
        {
            cmd.CommandText = """
                SELECT relationship_id, source_turn_id, target_turn_id, relationship_type, confidence, created_at
                FROM turn_relationships
                WHERE target_turn_id = @turnId AND relationship_type = @type
                ORDER BY created_at ASC
                """;
            cmd.Parameters.AddWithValue("@turnId", targetTurnId);
            cmd.Parameters.AddWithValue("@type", filterType.Value.ToString().ToLowerInvariant());
        }
        else
        {
            cmd.CommandText = """
                SELECT relationship_id, source_turn_id, target_turn_id, relationship_type, confidence, created_at
                FROM turn_relationships
                WHERE target_turn_id = @turnId
                ORDER BY created_at ASC
                """;
            cmd.Parameters.AddWithValue("@turnId", targetTurnId);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            relationships.Add(new TurnRelationship
            {
                RelationshipId = reader.GetString(0),
                SourceTurnId = reader.GetString(1),
                TargetTurnId = reader.GetString(2),
                RelationshipType = ParseRelationshipType(reader.GetString(3)),
                Confidence = reader.GetDouble(4),
                CreatedAt = reader.GetInt64(5)
            });
        }

        return relationships;
    }

    /// <summary>
    /// Find the conversation chain from a turn backwards.
    /// Returns turns in reverse chronological order (most recent first).
    /// </summary>
    public async Task<List<string>> GetConversationChainAsync(
        string startTurnId,
        int maxDepth = 10,
        CancellationToken ct = default)
    {
        var chain = new List<string> { startTurnId };
        var visited = new HashSet<string> { startTurnId };
        var currentTurnId = startTurnId;
        var depth = 0;

        while (depth < maxDepth)
        {
            // Find follow_up or continuation relationships pointing TO this turn
            var incoming = await GetIncomingRelationshipsAsync(currentTurnId, null, ct);
            
            // Filter to only FollowUp, Continuation, and Reference relationships
            var relevantIncoming = incoming
                .Where(r => r.RelationshipType == TurnRelationshipType.FollowUp || 
                           r.RelationshipType == TurnRelationshipType.Continuation ||
                           r.RelationshipType == TurnRelationshipType.Reference)
                .ToList();

            if (relevantIncoming.Count == 0)
            {
                break; // No more predecessors
            }

            // Take the highest confidence relationship
            var best = relevantIncoming.OrderByDescending(r => r.Confidence).First();
            if (visited.Contains(best.SourceTurnId))
            {
                break; // Cycle detected
            }

            chain.Add(best.SourceTurnId);
            visited.Add(best.SourceTurnId);
            currentTurnId = best.SourceTurnId;
            depth++;
        }

        return chain;
    }

    /// <summary>
    /// Delete all relationships for a turn (used when deleting a turn).
    /// </summary>
    public async Task DeleteRelationshipsForTurnAsync(
        string turnId,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM turn_relationships
            WHERE source_turn_id = @turnId OR target_turn_id = @turnId
            """;
        cmd.Parameters.AddWithValue("@turnId", turnId);

        var deleted = await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogDebug(
            "[TurnRelationships] Deleted {Count} relationships for turn {TurnId}",
            deleted, turnId);
    }

    private static TurnRelationshipType ParseRelationshipType(string typeString)
    {
        return typeString.ToLowerInvariant() switch
        {
            "follow_up" => TurnRelationshipType.FollowUp,
            "clarification" => TurnRelationshipType.Clarification,
            "reference" => TurnRelationshipType.Reference,
            "correction" => TurnRelationshipType.Correction,
            "continuation" => TurnRelationshipType.Continuation,
            _ => throw new ArgumentException($"Unknown relationship type: {typeString}")
        };
    }

    private static string FormatRelationshipType(TurnRelationshipType type)
    {
        return type switch
        {
            TurnRelationshipType.FollowUp => "follow_up",
            TurnRelationshipType.Clarification => "clarification",
            TurnRelationshipType.Reference => "reference",
            TurnRelationshipType.Correction => "correction",
            TurnRelationshipType.Continuation => "continuation",
            _ => throw new ArgumentException($"Unknown relationship type: {type}")
        };
    }
}

/// <summary>
/// Types of relationships between conversation turns.
/// </summary>
public enum TurnRelationshipType
{
    /// <summary>This turn follows up on a previous turn</summary>
    FollowUp,

    /// <summary>This turn clarifies a previous turn</summary>
    Clarification,

    /// <summary>This turn references a previous turn</summary>
    Reference,

    /// <summary>This turn corrects a previous turn</summary>
    Correction,

    /// <summary>This turn continues a previous topic/conversation</summary>
    Continuation
}

/// <summary>
/// Represents a relationship between two turns.
/// </summary>
public sealed record TurnRelationship
{
    public required string RelationshipId { get; init; }
    public required string SourceTurnId { get; init; }
    public required string TargetTurnId { get; init; }
    public required TurnRelationshipType RelationshipType { get; init; }
    public required double Confidence { get; init; }
    public required long CreatedAt { get; init; }
}
