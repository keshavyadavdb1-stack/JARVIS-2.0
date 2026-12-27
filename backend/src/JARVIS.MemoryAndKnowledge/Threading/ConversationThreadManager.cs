using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Threading;

/// <summary>
/// Phase 7.2: Manages conversation threads for branching and merging conversations.
/// Supports hierarchical thread structure with parent/child relationships.
/// ADR-025: Multi-Type Memory Architecture
/// </summary>
public sealed class ConversationThreadManager
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<ConversationThreadManager> _logger;

    public ConversationThreadManager(
        JarvisDatabase db,
        ILogger<ConversationThreadManager> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Create a new root thread for a session.
    /// </summary>
    public async Task<ConversationThread> CreateRootThreadAsync(
        string sessionId,
        string? topic = null,
        CancellationToken ct = default)
    {
        var threadId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var thread = new ConversationThread
        {
            ThreadId = threadId,
            ParentThreadId = null,
            RootThreadId = threadId, // Root thread's root is itself
            BranchPointTurnId = null,
            SessionId = sessionId,
            Topic = topic,
            CreatedAt = now,
            LastActivityAt = now,
            IsActive = true
        };

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO conversation_threads 
                (thread_id, parent_thread_id, root_thread_id, branch_point_turn_id, 
                 session_id, topic, created_at, last_activity_at, is_active)
            VALUES 
                (@threadId, NULL, @rootThreadId, NULL, 
                 @sessionId, @topic, @createdAt, @lastActivityAt, 1)
            """;
        cmd.Parameters.AddWithValue("@threadId", threadId);
        cmd.Parameters.AddWithValue("@rootThreadId", threadId);
        cmd.Parameters.AddWithValue("@sessionId", sessionId);
        cmd.Parameters.AddWithValue("@topic", topic ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@createdAt", now);
        cmd.Parameters.AddWithValue("@lastActivityAt", now);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation(
            "[ThreadManager] Created root thread {ThreadId} for session {SessionId}",
            threadId, sessionId);

        return thread;
    }

    /// <summary>
    /// Branch a conversation at a specific turn.
    /// Creates a new child thread that diverges from the parent at the branch point.
    /// </summary>
    public async Task<ConversationThread> BranchThreadAsync(
        string parentThreadId,
        string branchPointTurnId,
        string newSessionId,
        string? newTopic = null,
        CancellationToken ct = default)
    {
        // Get parent thread to find root
        var parentThread = await GetThreadAsync(parentThreadId, ct);
        if (parentThread == null)
        {
            throw new ArgumentException($"Parent thread not found: {parentThreadId}", nameof(parentThreadId));
        }

        var threadId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var thread = new ConversationThread
        {
            ThreadId = threadId,
            ParentThreadId = parentThreadId,
            RootThreadId = parentThread.RootThreadId,
            BranchPointTurnId = branchPointTurnId,
            SessionId = newSessionId,
            Topic = newTopic ?? parentThread.Topic,
            CreatedAt = now,
            LastActivityAt = now,
            IsActive = true
        };

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO conversation_threads 
                (thread_id, parent_thread_id, root_thread_id, branch_point_turn_id, 
                 session_id, topic, created_at, last_activity_at, is_active)
            VALUES 
                (@threadId, @parentThreadId, @rootThreadId, @branchPointTurnId, 
                 @sessionId, @topic, @createdAt, @lastActivityAt, 1)
            """;
        cmd.Parameters.AddWithValue("@threadId", threadId);
        cmd.Parameters.AddWithValue("@parentThreadId", parentThreadId);
        cmd.Parameters.AddWithValue("@rootThreadId", parentThread.RootThreadId);
        cmd.Parameters.AddWithValue("@branchPointTurnId", branchPointTurnId);
        cmd.Parameters.AddWithValue("@sessionId", newSessionId);
        cmd.Parameters.AddWithValue("@topic", newTopic ?? parentThread.Topic ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@createdAt", now);
        cmd.Parameters.AddWithValue("@lastActivityAt", now);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation(
            "[ThreadManager] Branched thread {ThreadId} from {ParentThreadId} at turn {TurnId}",
            threadId, parentThreadId, branchPointTurnId);

        return thread;
    }

    /// <summary>
    /// Get a thread by ID.
    /// </summary>
    public async Task<ConversationThread?> GetThreadAsync(
        string threadId,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT thread_id, parent_thread_id, root_thread_id, branch_point_turn_id,
                   session_id, topic, created_at, last_activity_at, is_active
            FROM conversation_threads
            WHERE thread_id = @threadId
            """;
        cmd.Parameters.AddWithValue("@threadId", threadId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new ConversationThread
            {
                ThreadId = reader.GetString(0),
                ParentThreadId = reader.IsDBNull(1) ? null : reader.GetString(1),
                RootThreadId = reader.GetString(2),
                BranchPointTurnId = reader.IsDBNull(3) ? null : reader.GetString(3),
                SessionId = reader.GetString(4),
                Topic = reader.IsDBNull(5) ? null : reader.GetString(5),
                CreatedAt = reader.GetInt64(6),
                LastActivityAt = reader.GetInt64(7),
                IsActive = reader.GetInt32(8) == 1
            };
        }

        return null;
    }

    /// <summary>
    /// Get all threads for a session.
    /// </summary>
    public async Task<List<ConversationThread>> GetThreadsBySessionAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        var threads = new List<ConversationThread>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT thread_id, parent_thread_id, root_thread_id, branch_point_turn_id,
                   session_id, topic, created_at, last_activity_at, is_active
            FROM conversation_threads
            WHERE session_id = @sessionId
            ORDER BY created_at DESC
            """;
        cmd.Parameters.AddWithValue("@sessionId", sessionId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            threads.Add(new ConversationThread
            {
                ThreadId = reader.GetString(0),
                ParentThreadId = reader.IsDBNull(1) ? null : reader.GetString(1),
                RootThreadId = reader.GetString(2),
                BranchPointTurnId = reader.IsDBNull(3) ? null : reader.GetString(3),
                SessionId = reader.GetString(4),
                Topic = reader.IsDBNull(5) ? null : reader.GetString(5),
                CreatedAt = reader.GetInt64(6),
                LastActivityAt = reader.GetInt64(7),
                IsActive = reader.GetInt32(8) == 1
            });
        }

        return threads;
    }

    /// <summary>
    /// Get the full thread hierarchy from a given thread up to the root.
    /// </summary>
    public async Task<List<ConversationThread>> GetThreadHierarchyAsync(
        string threadId,
        int maxDepth = 10,
        CancellationToken ct = default)
    {
        var hierarchy = new List<ConversationThread>();
        var currentThreadId = threadId;
        var depth = 0;

        while (currentThreadId != null && depth < maxDepth)
        {
            var thread = await GetThreadAsync(currentThreadId, ct);
            if (thread == null)
            {
                break;
            }

            hierarchy.Add(thread);
            currentThreadId = thread.ParentThreadId;
            depth++;
        }

        return hierarchy;
    }

    /// <summary>
    /// Get all child threads of a parent thread.
    /// </summary>
    public async Task<List<ConversationThread>> GetChildThreadsAsync(
        string parentThreadId,
        CancellationToken ct = default)
    {
        var children = new List<ConversationThread>();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT thread_id, parent_thread_id, root_thread_id, branch_point_turn_id,
                   session_id, topic, created_at, last_activity_at, is_active
            FROM conversation_threads
            WHERE parent_thread_id = @parentThreadId
            ORDER BY created_at ASC
            """;
        cmd.Parameters.AddWithValue("@parentThreadId", parentThreadId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            children.Add(new ConversationThread
            {
                ThreadId = reader.GetString(0),
                ParentThreadId = reader.IsDBNull(1) ? null : reader.GetString(1),
                RootThreadId = reader.GetString(2),
                BranchPointTurnId = reader.IsDBNull(3) ? null : reader.GetString(3),
                SessionId = reader.GetString(4),
                Topic = reader.IsDBNull(5) ? null : reader.GetString(5),
                CreatedAt = reader.GetInt64(6),
                LastActivityAt = reader.GetInt64(7),
                IsActive = reader.GetInt32(8) == 1
            });
        }

        return children;
    }

    /// <summary>
    /// Update thread activity timestamp.
    /// </summary>
    public async Task UpdateThreadActivityAsync(
        string threadId,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE conversation_threads
            SET last_activity_at = @now
            WHERE thread_id = @threadId
            """;
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@threadId", threadId);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Mark a thread as inactive (archived).
    /// </summary>
    public async Task ArchiveThreadAsync(
        string threadId,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE conversation_threads
            SET is_active = 0
            WHERE thread_id = @threadId
            """;
        cmd.Parameters.AddWithValue("@threadId", threadId);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation(
            "[ThreadManager] Archived thread {ThreadId}",
            threadId);
    }
}

/// <summary>
/// Represents a conversation thread.
/// </summary>
public sealed record ConversationThread
{
    public required string ThreadId { get; init; }
    public string? ParentThreadId { get; init; }
    public required string RootThreadId { get; init; }
    public string? BranchPointTurnId { get; init; }
    public required string SessionId { get; init; }
    public string? Topic { get; init; }
    public required long CreatedAt { get; init; }
    public required long LastActivityAt { get; init; }
    public required bool IsActive { get; init; }
}
