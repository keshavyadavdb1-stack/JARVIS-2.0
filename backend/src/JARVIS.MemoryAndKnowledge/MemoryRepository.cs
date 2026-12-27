using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// SQLite-backed persistent memory store.
/// ADR-024: SQLite is the system of record.
/// ADR-025: single facade (this class) for all memory store types.
///
/// Schema: memory_records table (created in DatabaseMigrations V003).
/// Columns: id, record_type, content, sensitivity, provenance_source,
///          confidence, created_at, last_confirmed_at, expires_at,
///          is_deleted (soft-delete), deletion_cascade_complete.
///
/// INVARIANT: Soft-delete only — hard DELETE is reserved for IMemoryGovernance.
///            is_deleted=1 means "logically deleted but not yet cascaded to indexes".
///            deletion_cascade_complete=1 means all derived indexes are purged.
///
/// INVARIANT: Sensitivity classification once set is NEVER silently downgraded (IFC-MK-01).
/// </summary>
public sealed class MemoryRepository
{
    // TEXT affinity stores current integer writes as digit strings. Also accept
    // legacy names. Unrecognized values produce SQL NULL and fail every ceiling.
    internal static string SensitivityRank(string column) => $"""
        CASE lower(trim(CAST({column} AS TEXT)))
            WHEN '0' THEN 0 WHEN 'internal' THEN 0
            WHEN '1' THEN 1 WHEN 'sensitive' THEN 1
            WHEN '2' THEN 2 WHEN 'cloudexcluded' THEN 2
            WHEN '3' THEN 3 WHEN 'privacycritical' THEN 3
        END
        """;

    private readonly JarvisDatabase _db;
    private readonly ILogger<MemoryRepository> _logger;

    public MemoryRepository(JarvisDatabase db, ILogger<MemoryRepository> logger)
    {
        _db     = db;
        _logger = logger;
    }

    public async Task<Guid> InsertAsync(MemoryRecord record, DateTimeOffset? expiresAt = null, bool isEncrypted = false, CancellationToken ct = default,
        Func<string, bool>? matchesExisting = null)
    {
        return await _db.ExecuteWriteAsync(async conn =>
        {
            using var transaction = matchesExisting is null ? null : conn.BeginTransaction();
            if (matchesExisting != null)
            {
                using var lookup = conn.CreateCommand();
                lookup.Transaction = transaction;
                lookup.CommandText = """
                    SELECT id, content FROM memory_records
                    WHERE is_deleted = 0 AND expires_at IS NULL AND record_type = @type
                      AND provenance_source = @source AND sensitivity = @sensitivity
                    ORDER BY created_at DESC LIMIT 32
                    """;
                lookup.Parameters.AddWithValue("@type", record.RecordType.ToString());
                lookup.Parameters.AddWithValue("@source", record.ProvenanceSource);
                lookup.Parameters.AddWithValue("@sensitivity", (int)record.SensitivityClassification);
                using var reader = await lookup.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    if (matchesExisting(reader.GetString(1))) return Guid.Parse(reader.GetString(0));
            }
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO memory_records
                    (id, record_type, content, sensitivity, provenance_source,
                     confidence, created_at, last_confirmed_at, expires_at,
                     is_deleted, deletion_cascade_complete, is_encrypted)
                VALUES
                    (@id, @type, @content, @sens, @prov,
                     @conf, @created, @confirmed, @expires,
                     0, 1, @encrypted)
                """;
            cmd.Parameters.AddWithValue("@id",        record.RecordId.ToString());
            cmd.Parameters.AddWithValue("@type",      record.RecordType.ToString());
            cmd.Parameters.AddWithValue("@content",   record.Content);
            cmd.Parameters.AddWithValue("@sens",      (int)record.SensitivityClassification); // Store as integer
            cmd.Parameters.AddWithValue("@prov",      record.ProvenanceSource);
            cmd.Parameters.AddWithValue("@conf",      record.Confidence);
            cmd.Parameters.AddWithValue("@created",   record.CreatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@confirmed", record.LastConfirmedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@expires",   expiresAt.HasValue
                                                        ? expiresAt.Value.ToString("O")
                                                        : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@encrypted", isEncrypted ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
            transaction?.Commit();
            return record.RecordId;
        }, ct);
    }

    public async Task<IReadOnlyList<MemoryRecord>> SearchAsync(
        MemoryRetrievalQuery query, CancellationToken ct = default, int offset = 0, bool includeExpired = false)
    {
        var results = new List<MemoryRecord>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            // FTS5 search if query looks like keywords; fallback to standard SQL
            // Empty query: useFts=false, returns all non-deleted rows ordered by date
            var useFts = query.Query.Length > 2 && !query.Query.Any(c => "'\"*(){}[]^~:".Contains(c));
            using var cmd = conn.CreateCommand();

            var sourceParameters = query.SourceFilter?.Select((_, index) => $"@source{index}").ToArray();
            var sourceFilter = sourceParameters is { Length: > 0 }
                ? $"AND {{0}}record_type IN ({string.Join(", ", sourceParameters)})"
                : string.Empty;

            if (useFts)
            {
                cmd.CommandText = $"""
                    SELECT m.id, m.record_type, m.content, {SensitivityRank("m.sensitivity")},
                           m.provenance_source, m.confidence,
                           m.created_at, m.last_confirmed_at, m.expires_at
                    FROM memory_records m
                    JOIN memory_fts f ON m.rowid = f.rowid
                    WHERE f.content MATCH @q
                      AND m.is_deleted = 0
                      AND {SensitivityRank("m.sensitivity")} <= @sens
                      AND (m.expires_at IS NULL OR julianday(m.expires_at) > julianday('now'))
                      {string.Format(sourceFilter, "m.")}
                    ORDER BY rank
                    LIMIT @limit
                    """;
                // Tokenize query into words for FTS5 prefix matching
                // This allows "my coffee preference" to match "I like coffee with oat milk"
                var tokens = query.Query
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(t => t.Length >= 2)
                    .Select(t => t.Replace("\"", "").Replace("'", "") + "*")
                    .ToArray();
                var ftsQuery = tokens.Length > 0 ? string.Join(" ", tokens) : query.Query.Replace("\"", "").Trim() + "*";
                cmd.Parameters.AddWithValue("@q", ftsQuery);
            }
            else
            {
                cmd.CommandText = $"""
                    SELECT id, record_type, content, {SensitivityRank("sensitivity")},
                           provenance_source, confidence,
                           created_at, last_confirmed_at, expires_at
                    FROM memory_records
                    WHERE is_deleted = 0
                      AND {SensitivityRank("sensitivity")} <= @sens
                      AND (@includeExpired OR expires_at IS NULL OR julianday(expires_at) > julianday('now'))
                      {string.Format(sourceFilter, string.Empty)}
                    ORDER BY created_at DESC, id
                    LIMIT @limit OFFSET @offset
                    """;
            }

            if (sourceParameters is not null)
            {
                for (var i = 0; i < sourceParameters.Length; i++)
                    cmd.Parameters.AddWithValue(sourceParameters[i], query.SourceFilter![i].ToString());
            }
            cmd.Parameters.AddWithValue("@limit", query.MaxResults);
            cmd.Parameters.AddWithValue("@sens", Enum.IsDefined(query.SensitivityCeiling) ? (int)query.SensitivityCeiling : -1);
            if (!useFts)
            {
                cmd.Parameters.AddWithValue("@offset", offset);
                cmd.Parameters.AddWithValue("@includeExpired", includeExpired);
            }

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                results.Add(MapRecord(reader));
        }, ct);

        return results;
    }

    public async Task<MemoryRecord?> GetByIdAsync(Guid id, CancellationToken ct = default, bool activeOnly = false)
    {
        MemoryRecord? result = null;
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, record_type, content, {SensitivityRank("sensitivity")},
                       provenance_source, confidence,
                       created_at, last_confirmed_at, expires_at
                FROM memory_records
                WHERE id = @id AND is_deleted = 0
                  AND {SensitivityRank("sensitivity")} IS NOT NULL
                  AND (@activeOnly = 0 OR expires_at IS NULL OR julianday(expires_at) > julianday('now'))
                """;
            cmd.Parameters.AddWithValue("@activeOnly", activeOnly);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
                result = MapRecord(reader);
        }, ct);
        return result;
    }

    /// <summary>
    /// Soft-delete. Sets is_deleted=1 and deletion_cascade_complete=0.
    /// IMemoryGovernance will issue EVT-11 only after cascading to all derived indexes.
    /// INVARIANT: Never hard-DELETE here — that is IMemoryGovernance's job.
    /// </summary>
    public async Task SoftDeleteAsync(Guid id, CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                UPDATE memory_records
                SET is_deleted = 1, deletion_cascade_complete = 0
                WHERE id = @id;
                DELETE FROM conversation_turns WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
            transaction.Commit();
        }, ct);
    }

    public async Task MarkCascadeCompleteAsync(Guid id, CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE memory_records
                SET deletion_cascade_complete = 1
                WHERE id = @id
                """;
            cmd.Parameters.AddWithValue("@id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public async Task UpdateContentAsync(Guid id, string newContent, CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE memory_records
                SET content = @content, last_confirmed_at = @now
                WHERE id = @id AND is_deleted = 0
                """;
            cmd.Parameters.AddWithValue("@content", newContent);
            cmd.Parameters.AddWithValue("@now",     DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@id",      id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public async Task<IReadOnlyList<MemoryRecord>> GetAllAsync(
        PrivacyTier maxSensitivity = PrivacyTier.Sensitive,
        CancellationToken ct = default)
    {
        var results = new List<MemoryRecord>();
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, record_type, content, {SensitivityRank("sensitivity")},
                       provenance_source, confidence,
                       created_at, last_confirmed_at, expires_at
                FROM memory_records
                WHERE is_deleted = 0 AND {SensitivityRank("sensitivity")} <= @sens
                ORDER BY created_at DESC
                """;
            cmd.Parameters.AddWithValue("@sens", Enum.IsDefined(maxSensitivity) ? (int)maxSensitivity : -1);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                results.Add(MapRecord(reader));
        }, ct);
        return results;
    }

    public async Task<IReadOnlyList<MemoryRecord>> GetMaintenanceBatchAsync(
        DateTimeOffset cutoff, int limit, CancellationToken ct)
    {
        var results = new List<MemoryRecord>();
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, record_type, content, {SensitivityRank("sensitivity")}, provenance_source,
                       confidence, created_at, last_confirmed_at, expires_at
                FROM memory_records
                WHERE is_deleted = 0 AND created_at <= @cutoff
                  AND record_type IN ('ExplicitPreference', 'SemanticPersonalMemory', 'EpisodicMemory')
                  AND {SensitivityRank("sensitivity")} BETWEEN @internal AND @sensitive
                ORDER BY created_at DESC, id
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@cutoff", cutoff.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("@internal", (int)PrivacyTier.Internal);
            cmd.Parameters.AddWithValue("@sensitive", (int)PrivacyTier.Sensitive);
            cmd.Parameters.AddWithValue("@limit", limit);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) results.Add(MapRecord(reader));
        }, ct);
        return results;
    }

    private static MemoryRecord MapRecord(SqliteDataReader r) => new()
    {
        RecordId                = Guid.Parse(r.GetString(0)),
        RecordType              = Enum.Parse<MemoryRecordType>(r.GetString(1)),
        Content                 = r.GetString(2),
        SensitivityClassification = (PrivacyTier)r.GetInt32(3),
        ProvenanceSource        = r.GetString(4),
        Confidence              = r.GetDouble(5),
        CreatedAt               = DateTimeOffset.Parse(r.GetString(6)),
        LastConfirmedAt         = DateTimeOffset.Parse(r.GetString(7)),
        ExpiresAt               = r.IsDBNull(8) ? null : DateTimeOffset.Parse(r.GetString(8))
    };
}
