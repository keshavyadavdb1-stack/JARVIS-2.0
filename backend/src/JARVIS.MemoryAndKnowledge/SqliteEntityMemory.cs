using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// IFC-CM-02 — SQLite-backed implementation of IEntityMemory.
/// Each (session_id, key) pair is unique; upsert semantics keep the value
/// current without growing the table unboundedly.
/// All writes go through <see cref="JarvisDatabase.ExecuteWriteAsync"/>.
/// </summary>
internal sealed class SqliteEntityMemory : IEntityMemory
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<SqliteEntityMemory> _logger;

    public SqliteEntityMemory(JarvisDatabase db, ILogger<SqliteEntityMemory> logger)
    {
        _db     = db;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task RememberAsync(
        string key,
        string value,
        string sessionId,
        CancellationToken ct = default)
    {
        return _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO entity_memory (session_id, key, value, updated_at)
                VALUES (@sid, @key, @val, @at)
                ON CONFLICT(session_id, key) DO UPDATE SET
                    value      = excluded.value,
                    updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@val", value);
            cmd.Parameters.AddWithValue("@at",  DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task<string?> RecallAsync(string key, string sessionId)
    {
        using var lease = await _db.AcquireAsync();
        var conn = lease.Connection;

        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT value FROM entity_memory WHERE session_id = @sid AND key = @key LIMIT 1";
        cmd.Parameters.AddWithValue("@sid", sessionId);
        cmd.Parameters.AddWithValue("@key", key);

        var result = await cmd.ExecuteScalarAsync();
        return result is string s ? s : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(string sessionId)
    {
        using var lease = await _db.AcquireAsync();
        var conn = lease.Connection;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM entity_memory WHERE session_id = @sid";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        var dict = new Dictionary<string, string>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            dict[reader.GetString(0)] = reader.GetString(1);

        return dict;
    }
}
