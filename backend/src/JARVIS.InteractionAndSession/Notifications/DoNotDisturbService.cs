using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// SQLite-backed Do Not Disturb service (IFC-NS-02).
/// Suppresses Toast and Voice delivery when active.
/// Critical-priority notifications bypass DND.
/// </summary>
public sealed class DoNotDisturbService : IDoNotDisturbService
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<DoNotDisturbService> _logger;

    /// <summary>Local hour of day (0–23). Replaceable in tests.</summary>
    internal Func<int> CurrentHour { get; init; } = () => DateTime.Now.Hour;

    public DoNotDisturbService(JarvisDatabase db, ILogger<DoNotDisturbService> logger)
    {
        _db     = db;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<bool> IsActiveAsync()
    {
        using var lease = await _db.AcquireAsync();
        var conn = lease.Connection;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT is_active, schedule_start_hour, schedule_end_hour FROM dnd_settings WHERE id = 1";
        using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return false;

        bool manualActive = reader.GetInt32(0) == 1;
        int  startHour    = reader.GetInt32(1);
        int  endHour      = reader.GetInt32(2);

        if (manualActive) return true;

        return IsInScheduledWindow(CurrentHour(), startHour, endHour);
    }

    /// <summary>
    /// Whether <paramref name="hour"/> falls in the quiet window [start, end).
    /// F38: start == end means NO schedule. It used to fall into the midnight-crossing branch
    /// and made DND active around the clock.
    /// </summary>
    internal static bool IsInScheduledWindow(int hour, int startHour, int endHour)
    {
        if (startHour == endHour) return false;
        return startHour < endHour
            ? hour >= startHour && hour < endHour
            : hour >= startHour || hour < endHour; // crosses midnight
    }

    /// <inheritdoc/>
    public Task SetActiveAsync(bool active)
    {
        _logger.LogInformation("[DoNotDisturbService] DND set to {Active}", active);
        return _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE dnd_settings SET is_active = @active, updated_at = @now WHERE id = 1";
            cmd.Parameters.AddWithValue("@active", active ? 1 : 0);
            cmd.Parameters.AddWithValue("@now",    DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        });
    }

    /// <inheritdoc/>
    public Task SetScheduleAsync(int startHour, int endHour)
    {
        if (startHour < 0 || startHour > 23 || endHour < 0 || endHour > 23)
            throw new ArgumentOutOfRangeException(nameof(startHour), "Hours must be 0–23");

        _logger.LogInformation("[DoNotDisturbService] DND schedule set {Start}:00–{End}:00",
            startHour, endHour);
        return _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE dnd_settings
                SET schedule_start_hour = @start,
                    schedule_end_hour   = @end,
                    updated_at          = @now
                WHERE id = 1
                """;
            cmd.Parameters.AddWithValue("@start", startHour);
            cmd.Parameters.AddWithValue("@end",   endHour);
            cmd.Parameters.AddWithValue("@now",   DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        });
    }
}
