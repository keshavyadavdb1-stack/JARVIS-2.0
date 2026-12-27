using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// SQLite-backed store for notification delivery history (IFC-NS-02).
/// Tracks all delivery attempts with status, retries, and errors.
/// </summary>
public sealed class NotificationHistoryStore : INotificationHistoryStore
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<NotificationHistoryStore> _logger;

    public NotificationHistoryStore(JarvisDatabase db, ILogger<NotificationHistoryStore> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task RecordAsync(NotificationHistoryEntry entry)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO notification_history
                    (notification_id, rule_id, rule_name, trigger_type, channel,
                     status, message, context, error_message, retry_count,
                     scheduled_at, delivered_at, created_at)
                VALUES
                    (@nid, @rid, @rname, @rtype, @channel,
                     @status, @msg, @ctx, @err, @retry,
                     @sched, @deliv, @created)
                """;
            cmd.Parameters.AddWithValue("@nid", entry.NotificationId);
            cmd.Parameters.AddWithValue("@rid", entry.RuleId);
            cmd.Parameters.AddWithValue("@rname", entry.RuleName);
            cmd.Parameters.AddWithValue("@rtype", entry.TriggerType);
            cmd.Parameters.AddWithValue("@channel", entry.Channel);
            cmd.Parameters.AddWithValue("@status", entry.Status);
            cmd.Parameters.AddWithValue("@msg", entry.Message);
            cmd.Parameters.AddWithValue("@ctx", (object?)entry.Context ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@err", (object?)entry.ErrorMessage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@retry", entry.RetryCount);
            cmd.Parameters.AddWithValue("@sched", entry.ScheduledAt.ToString("O"));
            cmd.Parameters.AddWithValue("@deliv", entry.DeliveredAt.HasValue ? (object)entry.DeliveredAt.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@created", entry.CreatedAt.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        });

        _logger.LogDebug("[NotificationHistory] Recorded {Status} for rule '{Rule}' via {Channel}",
            entry.Status, entry.RuleName, entry.Channel);
    }

    public async Task<IReadOnlyList<NotificationHistoryEntry>> GetByRuleAsync(string ruleId, int limit = 100)
    {
        var results = new List<NotificationHistoryEntry>();
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, notification_id, rule_id, rule_name, trigger_type,
                       channel, status, message, context, error_message,
                       retry_count, scheduled_at, delivered_at, created_at
                FROM notification_history
                WHERE rule_id = @rid
                ORDER BY created_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@rid", ruleId);
            cmd.Parameters.AddWithValue("@limit", limit);
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                results.Add(MapRow(reader));
        });
        return results;
    }

    public async Task<IReadOnlyList<NotificationHistoryEntry>> GetRecentAsync(int limit = 100)
    {
        var results = new List<NotificationHistoryEntry>();
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, notification_id, rule_id, rule_name, trigger_type,
                       channel, status, message, context, error_message,
                       retry_count, scheduled_at, delivered_at, created_at
                FROM notification_history
                ORDER BY created_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", limit);
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                results.Add(MapRow(reader));
        });
        return results;
    }

    public async Task<IReadOnlyList<NotificationHistoryEntry>> GetFailedForRetryAsync(int maxRetries = 3, int limit = 50)
    {
        var results = new List<NotificationHistoryEntry>();
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, notification_id, rule_id, rule_name, trigger_type,
                       channel, status, message, context, error_message,
                       retry_count, scheduled_at, delivered_at, created_at
                FROM notification_history
                WHERE status IN ('Failed', 'Retrying')
                  AND retry_count < @maxRetries
                ORDER BY created_at ASC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@maxRetries", maxRetries);
            cmd.Parameters.AddWithValue("@limit", limit);
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                results.Add(MapRow(reader));
        });
        return results;
    }

    public async Task UpdateStatusAsync(long id, string status, string? errorMessage = null, int? retryCount = null)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            
            var sql = "UPDATE notification_history SET status = @status";
            var parameters = new List<(string, object)> { ("@status", status) };

            if (errorMessage is not null)
            {
                sql += ", error_message = @error";
                parameters.Add(("@error", errorMessage));
            }

            if (retryCount.HasValue)
            {
                sql += ", retry_count = @retry";
                parameters.Add(("@retry", retryCount.Value));
            }

            if (status == "Delivered")
            {
                sql += ", delivered_at = @delivered";
                parameters.Add(("@delivered", DateTimeOffset.UtcNow.ToString("O")));
            }

            sql += " WHERE id = @id";
            parameters.Add(("@id", id));

            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
                cmd.Parameters.AddWithValue(name, value);

            await cmd.ExecuteNonQueryAsync();
        });

        _logger.LogDebug("[NotificationHistory] Updated entry {Id} status to {Status}", id, status);
    }

    private static NotificationHistoryEntry MapRow(SqliteDataReader r)
    {
        DateTimeOffset? deliveredAt = r.IsDBNull(12) ? null : DateTimeOffset.Parse(r.GetString(12));
        return new NotificationHistoryEntry(
            r.GetInt64(0),
            r.GetString(1),
            r.GetString(2),
            r.GetString(3),
            r.GetString(4),
            r.GetString(5),
            r.GetString(6),
            r.GetString(7),
            r.IsDBNull(8) ? null : r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9),
            r.GetInt32(10),
            DateTimeOffset.Parse(r.GetString(11)),
            deliveredAt,
            DateTimeOffset.Parse(r.GetString(13)));
    }
}