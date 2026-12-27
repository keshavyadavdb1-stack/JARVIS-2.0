using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Common;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// IFC-CM-01 — SQLite-backed implementation of IConversationHistory.
/// All writes go through <see cref="JarvisDatabase.ExecuteWriteAsync"/> to
/// respect the single-writer lock (ADR-024).
/// </summary>
internal sealed class SqliteConversationHistory : IConversationHistory
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<SqliteConversationHistory> _logger;

    private readonly Security.IMemoryEncryption? _encryption;

    public SqliteConversationHistory(JarvisDatabase db, ILogger<SqliteConversationHistory> logger,
        Security.IMemoryEncryption? encryption = null)
    {
        _db     = db;
        _logger = logger;
        _encryption = encryption;
    }

    /// <inheritdoc/>
    public Task AddTurnAsync(
        string sessionId,
        string role,
        string content,
        CancellationToken ct = default) => AddTurnAsync(sessionId, role, content, null, ct);

    public Task AddLinkedTurnAsync(string sessionId, string role, string content, Guid memoryRecordId,
        CancellationToken ct = default) => AddTurnAsync(sessionId, role, content, memoryRecordId, ct);

    private Task AddTurnAsync(string sessionId, string role, string content, Guid? memoryRecordId,
        CancellationToken ct)
    {
        return _db.ExecuteWriteAsync(async conn =>
        {
            // Compute next turn_index atomically within the same write lock
            int nextIndex;
            using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.CommandText =
                    "SELECT COALESCE(MAX(turn_index), -1) + 1 FROM conversation_turns WHERE session_id = @sid";
                selectCmd.Parameters.AddWithValue("@sid", sessionId);
                var scalar = await selectCmd.ExecuteScalarAsync(ct);
                nextIndex = Convert.ToInt32(scalar);
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO conversation_turns (id, session_id, role, content, timestamp, turn_index)
                SELECT @id, @sid, @role, @content, @ts, @idx
                WHERE @linked = 0 OR EXISTS (
                    SELECT 1 FROM memory_records WHERE id = @id AND is_deleted = 0
                )
                """;
            cmd.Parameters.AddWithValue("@id", (memoryRecordId ?? Guid.NewGuid()).ToString());
            cmd.Parameters.AddWithValue("@linked", memoryRecordId.HasValue ? 1 : 0);
            cmd.Parameters.AddWithValue("@sid",     sessionId);
            cmd.Parameters.AddWithValue("@role",    role);
            var storedContent = memoryRecordId.HasValue
                ? string.Empty
                : _encryption?.EncryptIfNeeded(content, PrivacyTier.Sensitive) ?? content;
            cmd.Parameters.AddWithValue("@content", storedContent);
            cmd.Parameters.AddWithValue("@ts",      DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@idx",     nextIndex);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ConversationTurn>> GetRecentAsync(
        string sessionId,
        int    limit = 10,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;

        // Sub-select the last N by turn_index DESC, then re-order ASC for oldest-first output.
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, session_id, role, content, timestamp, turn_index, linked
            FROM (
                SELECT t.id, t.session_id, t.role, COALESCE(m.content, t.content) AS content,
                       t.timestamp, t.turn_index, m.id IS NOT NULL AS linked
                FROM conversation_turns t
                LEFT JOIN memory_records m ON m.id = t.id
                WHERE t.session_id = @sid AND (m.id IS NULL OR (
                    m.is_deleted = 0
                    AND {MemoryRepository.SensitivityRank("m.sensitivity")} <= @sens
                    AND (m.expires_at IS NULL OR julianday(m.expires_at) > julianday('now'))
                ))
                ORDER BY t.turn_index DESC
                LIMIT @lim
            )
            ORDER BY turn_index ASC
            """;
        cmd.Parameters.AddWithValue("@sid", sessionId);
        cmd.Parameters.AddWithValue("@lim", limit);
        cmd.Parameters.AddWithValue("@sens", (int)PrivacyTier.Sensitive);

        var results = new List<ConversationTurn>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var role = reader.GetString(2);
            var stored = reader.GetString(3);
            var content = _encryption?.DecryptIfNeeded(stored) ?? stored;
            if (reader.GetBoolean(6))
            {
                var prefix = role == "user" ? "User: " : "Assistant: ";
                if (content.StartsWith(prefix, StringComparison.Ordinal))
                    content = content[prefix.Length..];
            }
            results.Add(new ConversationTurn(
                Id:         reader.GetString(0),
                SessionId:  reader.GetString(1),
                Role:       role,
                Content:    content,
                Timestamp:  reader.GetString(4),
                TurnIndex:  reader.GetInt32(5)));
        }

        return results;
    }

    /// <inheritdoc/>
    public Task ClearSessionAsync(string sessionId, CancellationToken ct = default)
    {
        return _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM conversation_turns WHERE session_id = @sid";
            cmd.Parameters.AddWithValue("@sid", sessionId);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<string> GetSessionSummaryAsync(string sessionId, CancellationToken ct = default)
    {
        var turns = await GetRecentAsync(sessionId, limit: 3, ct);
        if (turns.Count == 0) return string.Empty;

        return string.Join(Environment.NewLine,
            turns.Select(t => t.Role == "user"
                ? $"[User]: {t.Content}"
                : $"[JARVIS]: {t.Content}"));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> GetRecentSessionIdsAsync(
        int    limit = 5,
        CancellationToken ct = default)
    {
        using var lease = await _db.AcquireAsync(ct);
        var conn = lease.Connection;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id
            FROM conversation_turns
            GROUP BY session_id
            ORDER BY MAX(timestamp) DESC
            LIMIT @lim
            """;
        cmd.Parameters.AddWithValue("@lim", limit);

        var results = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            results.Add(reader.GetString(0));

        return results;
    }
}
