using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Threading;

/// <summary>
/// Phase 7.2: Groups related sessions by topic and content similarity.
/// Enables "find related conversations" and topic-based clustering.
/// </summary>
public sealed class SessionGrouper
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<SessionGrouper> _logger;

    public SessionGrouper(
        JarvisDatabase db,
        ILogger<SessionGrouper> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Create a new session group.
    /// </summary>
    public async Task<SessionGroup> CreateGroupAsync(
        string groupName,
        string? topicSignature = null,
        CancellationToken ct = default)
    {
        var groupId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var group = new SessionGroup
        {
            GroupId = groupId,
            GroupName = groupName,
            TopicSignature = topicSignature,
            CreatedAt = now,
            LastUpdatedAt = now
        };

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session_groups 
                (group_id, group_name, topic_signature, created_at, last_updated_at)
            VALUES 
                (@groupId, @groupName, @topicSignature, @createdAt, @lastUpdatedAt)
            """;
        cmd.Parameters.AddWithValue("@groupId", groupId);
        cmd.Parameters.AddWithValue("@groupName", groupName);
        cmd.Parameters.AddWithValue("@topicSignature", topicSignature ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@createdAt", now);
        cmd.Parameters.AddWithValue("@lastUpdatedAt", now);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation(
            "[SessionGrouper] Created group {GroupId}: {GroupName}",
            groupId, groupName);

        return group;
    }

    /// <summary>
    /// Add a session to a group.
    /// </summary>
    public async Task AddSessionToGroupAsync(
        string groupId,
        string sessionId,
        double similarityScore = 1.0,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        
        // Add to group membership
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO session_group_members 
                (group_id, session_id, similarity_score, added_at)
            VALUES 
                (@groupId, @sessionId, @similarityScore, @addedAt)
            """;
        cmd.Parameters.AddWithValue("@groupId", groupId);
        cmd.Parameters.AddWithValue("@sessionId", sessionId);
        cmd.Parameters.AddWithValue("@similarityScore", similarityScore);
        cmd.Parameters.AddWithValue("@addedAt", now);

        await cmd.ExecuteNonQueryAsync(ct);

        // Update group's last_updated_at
        var updateCmd = conn.CreateCommand();
        updateCmd.CommandText = """
            UPDATE session_groups
            SET last_updated_at = @now
            WHERE group_id = @groupId
            """;
        updateCmd.Parameters.AddWithValue("@now", now);
        updateCmd.Parameters.AddWithValue("@groupId", groupId);

        await updateCmd.ExecuteNonQueryAsync(ct);

        _logger.LogDebug(
            "[SessionGrouper] Added session {SessionId} to group {GroupId} (similarity: {Score})",
            sessionId, groupId, similarityScore);
    }

    /// <summary>
    /// Get a group by ID.
    /// </summary>
    public async Task<SessionGroup?> GetGroupAsync(
        string groupId,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_id, group_name, topic_signature, created_at, last_updated_at
            FROM session_groups
            WHERE group_id = @groupId
            """;
        cmd.Parameters.AddWithValue("@groupId", groupId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new SessionGroup
            {
                GroupId = reader.GetString(0),
                GroupName = reader.GetString(1),
                TopicSignature = reader.IsDBNull(2) ? null : reader.GetString(2),
                CreatedAt = reader.GetInt64(3),
                LastUpdatedAt = reader.GetInt64(4)
            };
        }

        return null;
    }

    /// <summary>
    /// Get all sessions in a group.
    /// </summary>
    public async Task<List<SessionGroupMembership>> GetGroupMembersAsync(
        string groupId,
        CancellationToken ct = default)
    {
        var members = new List<SessionGroupMembership>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_id, session_id, similarity_score, added_at
            FROM session_group_members
            WHERE group_id = @groupId
            ORDER BY similarity_score DESC, added_at DESC
            """;
        cmd.Parameters.AddWithValue("@groupId", groupId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            members.Add(new SessionGroupMembership
            {
                GroupId = reader.GetString(0),
                SessionId = reader.GetString(1),
                SimilarityScore = reader.GetDouble(2),
                AddedAt = reader.GetInt64(3)
            });
        }

        return members;
    }

    /// <summary>
    /// Get all groups for a session.
    /// </summary>
    public async Task<List<SessionGroup>> GetGroupsForSessionAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        var groups = new List<SessionGroup>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT g.group_id, g.group_name, g.topic_signature, g.created_at, g.last_updated_at
            FROM session_groups g
            INNER JOIN session_group_members m ON g.group_id = m.group_id
            WHERE m.session_id = @sessionId
            ORDER BY g.last_updated_at DESC
            """;
        cmd.Parameters.AddWithValue("@sessionId", sessionId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            groups.Add(new SessionGroup
            {
                GroupId = reader.GetString(0),
                GroupName = reader.GetString(1),
                TopicSignature = reader.IsDBNull(2) ? null : reader.GetString(2),
                CreatedAt = reader.GetInt64(3),
                LastUpdatedAt = reader.GetInt64(4)
            });
        }

        return groups;
    }

    /// <summary>
    /// Find groups by topic signature.
    /// </summary>
    public async Task<List<SessionGroup>> FindGroupsByTopicAsync(
        string topicQuery,
        CancellationToken ct = default)
    {
        var groups = new List<SessionGroup>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_id, group_name, topic_signature, created_at, last_updated_at
            FROM session_groups
            WHERE topic_signature LIKE @query OR group_name LIKE @query
            ORDER BY last_updated_at DESC
            """;
        cmd.Parameters.AddWithValue("@query", $"%{topicQuery}%");

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            groups.Add(new SessionGroup
            {
                GroupId = reader.GetString(0),
                GroupName = reader.GetString(1),
                TopicSignature = reader.IsDBNull(2) ? null : reader.GetString(2),
                CreatedAt = reader.GetInt64(3),
                LastUpdatedAt = reader.GetInt64(4)
            });
        }

        return groups;
    }

    /// <summary>
    /// Get all groups, optionally limited.
    /// </summary>
    public async Task<List<SessionGroup>> GetAllGroupsAsync(
        int limit = 100,
        CancellationToken ct = default)
    {
        var groups = new List<SessionGroup>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_id, group_name, topic_signature, created_at, last_updated_at
            FROM session_groups
            ORDER BY last_updated_at DESC
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            groups.Add(new SessionGroup
            {
                GroupId = reader.GetString(0),
                GroupName = reader.GetString(1),
                TopicSignature = reader.IsDBNull(2) ? null : reader.GetString(2),
                CreatedAt = reader.GetInt64(3),
                LastUpdatedAt = reader.GetInt64(4)
            });
        }

        return groups;
    }

    /// <summary>
    /// Remove a session from a group.
    /// </summary>
    public async Task RemoveSessionFromGroupAsync(
        string groupId,
        string sessionId,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM session_group_members
            WHERE group_id = @groupId AND session_id = @sessionId
            """;
        cmd.Parameters.AddWithValue("@groupId", groupId);
        cmd.Parameters.AddWithValue("@sessionId", sessionId);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogDebug(
            "[SessionGrouper] Removed session {SessionId} from group {GroupId}",
            sessionId, groupId);
    }

    /// <summary>
    /// Delete a group and all its memberships.
    /// </summary>
    public async Task DeleteGroupAsync(
        string groupId,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM session_groups
            WHERE group_id = @groupId
            """;
        cmd.Parameters.AddWithValue("@groupId", groupId);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation(
            "[SessionGrouper] Deleted group {GroupId}",
            groupId);
    }

    /// <summary>
    /// Get group statistics.
    /// </summary>
    public async Task<SessionGroupStats> GetGroupStatsAsync(
        string groupId,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), AVG(similarity_score), MIN(added_at), MAX(added_at)
            FROM session_group_members
            WHERE group_id = @groupId
            """;
        cmd.Parameters.AddWithValue("@groupId", groupId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new SessionGroupStats
            {
                GroupId = groupId,
                MemberCount = reader.GetInt32(0),
                AverageSimilarity = reader.IsDBNull(1) ? 0.0 : reader.GetDouble(1),
                FirstMemberAddedAt = reader.IsDBNull(2) ? 0 : reader.GetInt64(2),
                LastMemberAddedAt = reader.IsDBNull(3) ? 0 : reader.GetInt64(3)
            };
        }

        return new SessionGroupStats { GroupId = groupId, MemberCount = 0, AverageSimilarity = 0.0 };
    }
}

/// <summary>
/// Represents a session group.
/// </summary>
public sealed record SessionGroup
{
    public required string GroupId { get; init; }
    public required string GroupName { get; init; }
    public string? TopicSignature { get; init; }
    public required long CreatedAt { get; init; }
    public required long LastUpdatedAt { get; init; }
}

/// <summary>
/// Represents a session's membership in a group.
/// </summary>
public sealed record SessionGroupMembership
{
    public required string GroupId { get; init; }
    public required string SessionId { get; init; }
    public required double SimilarityScore { get; init; }
    public required long AddedAt { get; init; }
}

/// <summary>
/// Statistics for a session group.
/// </summary>
public sealed record SessionGroupStats
{
    public required string GroupId { get; init; }
    public required int MemberCount { get; init; }
    public required double AverageSimilarity { get; init; }
    public long FirstMemberAddedAt { get; init; }
    public long LastMemberAddedAt { get; init; }
}
