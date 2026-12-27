using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// SQLite-backed store for notification rules (IFC-NS-01).
/// Seeds three default rules on first run if the table is empty.
/// </summary>
public sealed class NotificationRuleStore : INotificationRuleStore
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<NotificationRuleStore> _logger;

    public NotificationRuleStore(JarvisDatabase db, ILogger<NotificationRuleStore> logger)
    {
        _db     = db;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NotificationRule>> GetAllAsync()
    {
        using var lease = await _db.AcquireAsync();
        var conn  = lease.Connection;
        var rules = new List<NotificationRule>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, trigger_type, condition_expr, message,
                   delivery_mode, priority, is_enabled, cooldown_minutes,
                   last_fired_at, created_at
            FROM notification_rules ORDER BY created_at
            """;
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rules.Add(MapRow(reader));
        return rules;
    }

    /// <inheritdoc/>
    public Task SaveAsync(NotificationRule rule) =>
        _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO notification_rules
                    (id, name, trigger_type, condition_expr, message,
                     delivery_mode, priority, is_enabled, cooldown_minutes,
                     last_fired_at, created_at)
                VALUES
                    (@id, @name, @trigger_type, @condition_expr, @message,
                     @delivery_mode, @priority, @is_enabled, @cooldown_minutes,
                     @last_fired_at, @created_at)
                ON CONFLICT(id) DO UPDATE SET
                    name            = excluded.name,
                    trigger_type    = excluded.trigger_type,
                    condition_expr  = excluded.condition_expr,
                    message         = excluded.message,
                    delivery_mode   = excluded.delivery_mode,
                    priority        = excluded.priority,
                    is_enabled      = excluded.is_enabled,
                    cooldown_minutes = excluded.cooldown_minutes,
                    last_fired_at   = excluded.last_fired_at
                """;
            cmd.Parameters.AddWithValue("@id",             rule.Id);
            cmd.Parameters.AddWithValue("@name",           rule.Name);
            cmd.Parameters.AddWithValue("@trigger_type",   rule.TriggerType.ToString());
            cmd.Parameters.AddWithValue("@condition_expr", (object?)rule.Condition ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@message",        rule.Message);
            cmd.Parameters.AddWithValue("@delivery_mode",  (int)rule.DeliveryMode);
            cmd.Parameters.AddWithValue("@priority",       rule.Priority.ToString());
            cmd.Parameters.AddWithValue("@is_enabled",     rule.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@cooldown_minutes", rule.CooldownMinutes);
            cmd.Parameters.AddWithValue("@last_fired_at",
                rule.LastFiredAt.HasValue ? (object)rule.LastFiredAt.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@created_at", rule.CreatedAt.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        });

    /// <inheritdoc/>
    public Task DeleteAsync(string id) =>
        _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM notification_rules WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            await cmd.ExecuteNonQueryAsync();
        });

    /// <inheritdoc/>
    public Task UpdateLastFiredAsync(string id, DateTimeOffset firedAt) =>
        _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE notification_rules SET last_fired_at = @fired WHERE id = @id";
            cmd.Parameters.AddWithValue("@fired", firedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@id",    id);
            await cmd.ExecuteNonQueryAsync();
        });

    /// <summary>Seeds default rules if the table is empty.</summary>
    public async Task SeedDefaultsAsync()
    {
        long count;
        // Release the lease before SaveAsync below: it takes the same (non-reentrant) lock.
        using (var lease = await _db.AcquireAsync())
        {
            using var countCmd = lease.Connection.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM notification_rules";
            count = (long)(await countCmd.ExecuteScalarAsync() ?? 0L);
        }
        if (count > 0) return;

        _logger.LogInformation("[NotificationRuleStore] Seeding 3 default notification rules");
        var defaults = new[]
        {
            new NotificationRule(
                Guid.NewGuid().ToString(),
                "High CPU Alert",
                NotificationTriggerType.CpuThreshold,
                "cpu > 90",
                "CPU usage is above 90% — system is under heavy load.",
                DeliveryMode.Toast | DeliveryMode.Tray | DeliveryMode.Log,
                NotificationPriority.High,
                true, 10, null,
                DateTimeOffset.UtcNow),
            new NotificationRule(
                Guid.NewGuid().ToString(),
                "Low Disk Space",
                NotificationTriggerType.DiskThreshold,
                "disk_free_gb < 5",
                "Disk space is critically low (less than 5 GB free).",
                DeliveryMode.Toast | DeliveryMode.Tray | DeliveryMode.Log,
                NotificationPriority.Critical,
                true, 60, null,
                DateTimeOffset.UtcNow),
            new NotificationRule(
                Guid.NewGuid().ToString(),
                "Network Down",
                NotificationTriggerType.NetworkDown,
                null,
                "Network connectivity has been lost.",
                DeliveryMode.Toast | DeliveryMode.Tray | DeliveryMode.Voice | DeliveryMode.Log,
                NotificationPriority.High,
                true, 5, null,
                DateTimeOffset.UtcNow),
        };

        foreach (var rule in defaults)
            await SaveAsync(rule);
    }

    private static NotificationRule MapRow(SqliteDataReader r)
    {
        DateTimeOffset? lastFired = r.IsDBNull(9) ? null : DateTimeOffset.Parse(r.GetString(9));
        return new NotificationRule(
            r.GetString(0),
            r.GetString(1),
            Enum.Parse<NotificationTriggerType>(r.GetString(2)),
            r.IsDBNull(3) ? null : r.GetString(3),
            r.GetString(4),
            (DeliveryMode)r.GetInt32(5),
            Enum.Parse<NotificationPriority>(r.GetString(6)),
            r.GetInt32(7) == 1,
            r.GetInt32(8),
            lastFired,
            DateTimeOffset.Parse(r.GetString(10)));
    }
}
