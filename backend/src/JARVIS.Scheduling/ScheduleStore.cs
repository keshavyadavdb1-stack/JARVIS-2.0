using System.Collections.Concurrent;
using System.Text.Json;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.Scheduling;

/// <summary>
/// IFC-SC-01 — IScheduleManagement
/// Persists and fires schedules via SQLite + a background timer loop.
///
/// ADR-029: Scheduler NEVER invokes a capability directly.
///          It publishes EVT-12 ScheduleTriggered only. The handler reference
///          is a string key that another subscriber resolves.
///
/// INVARIANT: Schedules survive process restart (SQLite persistence + crash recovery).
/// INVARIANT: Misfire policy is explicit per schedule — CatchUpOnce, SkipToNext, CatchUpAll, RunAllMissed, RunLatestOnly.
/// INVARIANT: No schedule with an invalid handler reference is accepted.
/// PHASE 3: Supports timezone-aware scheduling, holiday calendar checking, and weekend skipping.
/// </summary>
public sealed class ScheduleStore : IScheduleManagement, IRecentScheduleFires, IDisposable
{
    private ScheduleFire? _lastFired;

    /// <inheritdoc />
    public ScheduleFire? LastFired => _lastFired;

    /// <summary>
    /// The timer sleeps until the next due schedule (up to an hour). A schedule added or changed meanwhile
    /// used to wait for that wake-up: a 5-minute reminder could fire ~55 minutes late. Re-arm it now.
    /// </summary>
    private void WakeTimer()
    {
        lock (_checkLock)
        {
            try { _ticker.Change(CalculateNextPollTime(), Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { /* shutting down */ }
        }
    }

    private readonly JarvisDatabase  _db;
    private readonly IEventBus       _eventBus;
    private readonly ILogger<ScheduleStore> _logger;

    // In-memory index of active schedules for fast timer resolution
    private readonly ConcurrentDictionary<Guid, ScheduleEntry> _active = new();
    private readonly Timer _ticker;
    
    // PHASE 3: Holiday calendar cache
    private readonly ConcurrentDictionary<string, HolidayCalendar> _holidayCalendars = new();
    private readonly string _calendarBasePath;

    public ScheduleStore(JarvisDatabase db, IEventBus eventBus, ILogger<ScheduleStore> logger, string? dataDirectory = null)
    {
        _db       = db;
        _eventBus = eventBus;
        _logger   = logger;

        // PHASE 3: Set calendar base path
        _calendarBasePath = Path.Combine(dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JARVIS"), "calendars");
        
        // Otherwise the calendars that ship with JARVIS. An empty folder doesn't count: this
        // constructor used to create one, which then hid the shipped calendars for good.
        if (!Directory.Exists(_calendarBasePath) || !Directory.EnumerateFiles(_calendarBasePath, "*.json").Any())
        {
            var baseDir = AppContext.BaseDirectory;
            var relativePath = Path.Combine(baseDir, "resources", "calendars");
            if (Directory.Exists(relativePath))
            {
                _calendarBasePath = Path.GetFullPath(relativePath);
            }
        }

        // Ensure directory exists
        Directory.CreateDirectory(_calendarBasePath);

        // Dynamic polling interval: sleep until next reminder
        var nextFireTime = CalculateNextPollTime();
        _ticker = new Timer(CheckDue, null, nextFireTime, Timeout.InfiniteTimeSpan);
    }

public async Task InitializeAsync(CancellationToken ct = default)
        {
            // Load active schedules from SQLite on startup (crash recovery)
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT id, display_name, trigger_json, handler_ref,
                           misfire_policy, timezone_id, next_fire_time,
                           holiday_calendar, skip_weekends, category, priority
                    FROM schedules
                    WHERE is_enabled = 1
                    """;
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var entry = MapEntry(reader);
                    if (entry.NextFireTime.HasValue)
                        _active[entry.Id] = entry;
                }
            }, ct);

            _logger.LogInformation("[Scheduling] Loaded {Count} active schedules", _active.Count);
            // F7: the timer was armed in the constructor with nothing loaded (1-minute poll);
            // re-arm it for the earliest loaded schedule.
            WakeTimer();
        }

    public async Task<ScheduleCreationResult> CreateAsync(
        ScheduleDefinition definition, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(definition.HandlerReference))
            return new ScheduleCreationResult
            {
                ScheduleId    = Guid.Empty,
                NextFireTime  = DateTimeOffset.MinValue,
                ValidationError = "HandlerReference is required."
            };

        var id          = Guid.NewGuid();
        var nextFire    = ComputeNextFire(definition, DateTimeOffset.UtcNow);
        var triggerJson = JsonSerializer.Serialize(definition.Trigger);

await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO schedules
                        (id, display_name, trigger_json, handler_ref,
                         misfire_policy, timezone_id, is_enabled, next_fire_time, created_at,
                         holiday_calendar, skip_weekends, category, priority)
                    VALUES
                        (@id, @name, @trigger, @handler,
                         @misfire, @tz, 1, @next, @created,
                         @holiday, @skip_weekends, @category, @priority)
                    """;
                cmd.Parameters.AddWithValue("@id",      id.ToString());
                cmd.Parameters.AddWithValue("@name",    definition.DisplayName);
                cmd.Parameters.AddWithValue("@trigger", triggerJson);
                cmd.Parameters.AddWithValue("@handler", definition.HandlerReference);
                cmd.Parameters.AddWithValue("@misfire", definition.MisfirePolicy.ToString());
                cmd.Parameters.AddWithValue("@tz",      definition.TimeZoneId);
                cmd.Parameters.AddWithValue("@next",    nextFire?.ToString("O") ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@created", DateTimeOffset.UtcNow.ToString("O"));
                cmd.Parameters.AddWithValue("@holiday", definition.HolidayCalendar ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@skip_weekends", definition.SkipWeekends ? 1 : 0);
                cmd.Parameters.AddWithValue("@category", definition.Category ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@priority", definition.Priority?.ToString() ?? (object)DBNull.Value);
                await cmd.ExecuteNonQueryAsync(ct);
            }, ct);

        var entry = new ScheduleEntry(id, definition.DisplayName, definition,
            nextFire, definition.HandlerReference);

        if (nextFire.HasValue)
        {
            _active[id] = entry;
            WakeTimer();
        }

        _logger.LogInformation("[Scheduling] Created schedule {Id} '{Title}' next={Next}",
            id, definition.DisplayName, nextFire?.ToString("O") ?? "none");

        return new ScheduleCreationResult
        {
            ScheduleId   = id,
            NextFireTime = nextFire ?? DateTimeOffset.MaxValue
        };
    }

    public async Task<bool> ModifyAsync(Guid scheduleId, ScheduleDefinition updated,
        CancellationToken ct = default)
    {
        var nextFire    = ComputeNextFire(updated, DateTimeOffset.UtcNow);
        var triggerJson = JsonSerializer.Serialize(updated.Trigger);

        var enabled = await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE schedules
                    SET display_name=@name, trigger_json=@trigger, handler_ref=@handler,
                        misfire_policy=@misfire, timezone_id=@tz, next_fire_time=@next,
                        holiday_calendar=@holiday, skip_weekends=@skip_weekends,
                        category=@category, priority=@priority
                    WHERE id=@id
                    RETURNING is_enabled
                    """;
                cmd.Parameters.AddWithValue("@id",      scheduleId.ToString());
                cmd.Parameters.AddWithValue("@name",    updated.DisplayName);
                cmd.Parameters.AddWithValue("@trigger", triggerJson);
                cmd.Parameters.AddWithValue("@handler", updated.HandlerReference);
                cmd.Parameters.AddWithValue("@misfire", updated.MisfirePolicy.ToString());
                cmd.Parameters.AddWithValue("@tz",      updated.TimeZoneId);
                cmd.Parameters.AddWithValue("@next",    nextFire?.ToString("O") ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@holiday", updated.HolidayCalendar ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@skip_weekends", updated.SkipWeekends ? 1 : 0);
                cmd.Parameters.AddWithValue("@category", updated.Category ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@priority", updated.Priority?.ToString() ?? (object)DBNull.Value);
                return await cmd.ExecuteScalarAsync(ct);
        }, ct);

        if (enabled is null or DBNull) return false;

        if (Convert.ToInt64(enabled) != 0 && nextFire.HasValue)
            _active[scheduleId] = new ScheduleEntry(scheduleId, updated.DisplayName, updated,
                nextFire, updated.HandlerReference);
        else
            _active.TryRemove(scheduleId, out _);

        WakeTimer();
        return true;
    }

    public async Task<bool> CancelAsync(Guid scheduleId, CancellationToken ct = default)
    {
        _active.TryRemove(scheduleId, out _);

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE schedules SET is_enabled=0 WHERE id=@id";
            cmd.Parameters.AddWithValue("@id", scheduleId.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

        _logger.LogInformation("[Scheduling] Cancelled schedule {Id}", scheduleId);
        return true;
    }

    public async Task<bool> EnableAsync(Guid scheduleId, bool enabled, CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE schedules SET is_enabled=@enabled WHERE id=@id";
            cmd.Parameters.AddWithValue("@id", scheduleId.ToString());
            cmd.Parameters.AddWithValue("@enabled", enabled ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

        if (enabled)
        {
            // Re-load and add to active if it has a next fire time
            var def = await GetAsync(scheduleId, ct);
            if (def is not null)
            {
                var nextFire = ComputeNextFire(def, DateTimeOffset.UtcNow);
                if (nextFire.HasValue)
                {
                    var entry = new ScheduleEntry(scheduleId, def.DisplayName, def, nextFire, def.HandlerReference);
                    _active[scheduleId] = entry;
                }
            }
        }
        else
        {
            _active.TryRemove(scheduleId, out _);
        }

        WakeTimer();
        _logger.LogInformation("[Scheduling] {Action} schedule {Id}", enabled ? "Enabled" : "Disabled", scheduleId);
        return true;
    }

    public async Task<ScheduleDefinition?> GetAsync(Guid scheduleId, CancellationToken ct = default)
    {
        return await GetAsync(scheduleId, includeDisabled: false, ct);
    }

public async Task<ScheduleDefinition?> GetAsync(Guid scheduleId, bool includeDisabled, CancellationToken ct = default)
        {
            ScheduleDefinition? result = null;
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = includeDisabled
                    ? """
                      SELECT trigger_json, handler_ref, misfire_policy, timezone_id, display_name,
                             holiday_calendar, skip_weekends, category, priority
                      FROM schedules WHERE id=@id
                      """
                    : """
                      SELECT trigger_json, handler_ref, misfire_policy, timezone_id, display_name,
                             holiday_calendar, skip_weekends, category, priority
                      FROM schedules WHERE id=@id AND is_enabled=1
                      """;
                cmd.Parameters.AddWithValue("@id", scheduleId.ToString());
                using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    var trigger = JsonSerializer.Deserialize<ScheduleTrigger>(reader.GetString(0))
                                  ?? new ScheduleTrigger();
                    result = new ScheduleDefinition
                    {
                        DisplayName      = reader.GetString(4),
                        Trigger          = trigger,
                        HandlerReference = reader.GetString(1),
                        MisfirePolicy    = Enum.Parse<MisfirePolicy>(reader.GetString(2)),
                        TimeZoneId       = reader.GetString(3),
                        HolidayCalendar  = reader.IsDBNull(5) ? null : reader.GetString(5),
                        SkipWeekends     = !reader.IsDBNull(6) && reader.GetInt32(6) == 1,
                        Category         = reader.IsDBNull(7) ? null : reader.GetString(7),
                        Priority         = reader.IsDBNull(8) ? null : Enum.Parse<NotificationPriority>(reader.GetString(8))
                    };
                }
            }, ct);
            return result;
        }

    public async Task<IReadOnlyList<ScheduleInfo>> ListAsync(string? handlerReference = null, bool includeDisabled = false, CancellationToken ct = default)
    {
        var results = new List<ScheduleInfo>();
        await _db.ExecuteWriteAsync(async conn =>
        {
            var sql = """
                SELECT id, display_name, trigger_json, handler_ref,
                       misfire_policy, timezone_id, is_enabled, next_fire_time, created_at,
                       holiday_calendar, skip_weekends, category, priority
                FROM schedules
                """;
            var conditions = new List<string>();
            if (!includeDisabled)
                conditions.Add("is_enabled = 1");
            if (!string.IsNullOrWhiteSpace(handlerReference))
                conditions.Add("handler_ref = @handler");
            
            if (conditions.Count > 0)
                sql += " WHERE " + string.Join(" AND ", conditions);
            
            sql += " ORDER BY created_at DESC";

            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            if (!string.IsNullOrWhiteSpace(handlerReference))
                cmd.Parameters.AddWithValue("@handler", handlerReference);
            
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var trigger = JsonSerializer.Deserialize<ScheduleTrigger>(reader.GetString(2))
                              ?? new ScheduleTrigger();
                results.Add(new ScheduleInfo(
                    Guid.Parse(reader.GetString(0)),
                    reader.GetString(1),
                    trigger,
                    reader.GetString(3),
                    Enum.Parse<MisfirePolicy>(reader.GetString(4)),
                    reader.GetString(5),
                    reader.GetInt32(6) == 1,
                    reader.IsDBNull(7) ? null : DateTimeOffset.Parse(reader.GetString(7)),
                    DateTimeOffset.Parse(reader.GetString(8)),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    !reader.IsDBNull(10) && reader.GetInt32(10) == 1
                ));
            }
        }, ct);
        return results;
    }

    // — Background timer loop —

    private TimeSpan CalculateNextPollTime()
    {
        if (_active.IsEmpty)
        {
            // No active schedules, check every minute for new schedules added
            return TimeSpan.FromMinutes(1);
        }

        var now = DateTimeOffset.UtcNow;
        var nextFire = _active.Values
            .Where(e => e.NextFireTime.HasValue)
            .Select(e => e.NextFireTime!.Value)
            .DefaultIfEmpty()
            .Min();

        if (nextFire == default)
        {
            // No valid next fire times.
            return TimeSpan.FromSeconds(5);
        }

        var delay = nextFire - now;
        
        // Clamp to reasonable bounds: minimum 1 second, maximum 1 hour
        if (delay < TimeSpan.FromSeconds(1))
            return TimeSpan.FromSeconds(1);
        if (delay > TimeSpan.FromHours(1))
            return TimeSpan.FromHours(1);
        
        return delay;
    }

    private readonly object _checkLock = new();

    private void CheckDue(object? _)
    {
        // WakeTimer can start a check while one runs: one at a time, so nothing fires twice.
        lock (_checkLock)
            CheckDueLocked();
    }

    private void CheckDueLocked()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var fired = new List<Guid>();

            foreach (var (id, entry) in _active)
            {
                if (!entry.NextFireTime.HasValue || entry.NextFireTime.Value > now)
                    continue;

                var isMisfire = now - entry.NextFireTime.Value > TimeSpan.FromMinutes(1);

                // PHASE 3: Handle misfire policies
                if (isMisfire)
                {
                    HandleMisfire(id, entry, now);
                }
                else
                {
                    // Normal firing (not a misfire)
                    PublishScheduleTriggered(id, entry, entry.NextFireTime.Value, now, false);
                }

                fired.Add(id);
            }

            // Update schedules that fired
            foreach (var id in fired)
            {
                if (!_active.TryGetValue(id, out var entry))
                    continue;

                // One-shot: remove from active after firing
                if (entry.Definition.Trigger.Recurrence is null)
                {
                    _active.TryRemove(id, out _);
                    _ = _db.ExecuteWriteAsync(async conn =>
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "UPDATE schedules SET is_enabled=0 WHERE id=@id";
                        cmd.Parameters.AddWithValue("@id", id.ToString());
                        await cmd.ExecuteNonQueryAsync();
                    });
                }
                // Recurring: compute next fire time from NOW for SkipToNext policy
                else
                {
                    var next = ComputeNextFire(entry.Definition, now);
                    if (next.HasValue)
                    {
                        _active[id] = entry with { NextFireTime = next.Value };
                        
                        // Persist next fire time to database
                        _ = _db.ExecuteWriteAsync(async conn =>
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = "UPDATE schedules SET next_fire_time=@next WHERE id=@id";
                            cmd.Parameters.AddWithValue("@id", id.ToString());
                            cmd.Parameters.AddWithValue("@next", next.Value.ToString("O"));
                            await cmd.ExecuteNonQueryAsync();
                        });
                    }
                    else
                    {
                        // No next occurrence (a repeat reached its end): disable it, also in the database,
                        // so it is not listed as active and does not come back after a restart.
                        _active.TryRemove(id, out _);
                        _ = _db.ExecuteWriteAsync(async conn =>
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = "UPDATE schedules SET is_enabled=0 WHERE id=@id";
                            cmd.Parameters.AddWithValue("@id", id.ToString());
                            await cmd.ExecuteNonQueryAsync();
                        });
                    }
                }
            }
        }
        finally
        {
            // Schedule next check with dynamic interval
            var nextInterval = CalculateNextPollTime();
            try
            {
                _ticker.Change(nextInterval, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // Timer was disposed, ignore
            }
        }
    }

    /// <summary>
    /// PHASE 3: Handle misfire based on policy.
    /// </summary>
    private void HandleMisfire(Guid id, ScheduleEntry entry, DateTimeOffset now)
    {
        switch (entry.Definition.MisfirePolicy)
        {
            case MisfirePolicy.CatchUpOnce:
                // Fire once immediately, then resume normal schedule
                PublishScheduleTriggered(id, entry, entry.NextFireTime!.Value, now, true);
                _logger.LogInformation("[Scheduling] Fired schedule {Id} '{Title}' with CatchUpOnce policy",
                    id, entry.DisplayName);
                break;

            case MisfirePolicy.SkipToNext:
                // Skip all missed occurrences, compute next fire time from NOW (not from original schedule)
                _logger.LogWarning("[Scheduling] Schedule {Id} '{Title}' misfired, skipping to next occurrence from now",
                    id, entry.DisplayName);
                // Next fire time is computed from NOW in the calling code
                // No need to publish event - just skip the missed firing
                break;

            case MisfirePolicy.CatchUpAll:
                // Fire every missed occurrence in order
                var missedOccurrences = CalculateMissedOccurrences(entry, now);
                foreach (var missed in missedOccurrences)
                {
                    PublishScheduleTriggered(id, entry, missed, now, true);
                }
                _logger.LogInformation("[Scheduling] Fired {Count} missed occurrences for schedule {Id} '{Title}'",
                    missedOccurrences.Count, id, entry.DisplayName);
                break;

            case MisfirePolicy.RunAllMissed:
                // Fire all missed occurrences immediately (no order guarantee)
                var allMissed = CalculateMissedOccurrences(entry, now);
                foreach (var missed in allMissed)
                {
                    PublishScheduleTriggered(id, entry, missed, now, true);
                }
                _logger.LogInformation("[Scheduling] Fired {Count} missed occurrences for schedule {Id} '{Title}' (RunAllMissed)",
                    allMissed.Count, id, entry.DisplayName);
                break;

            case MisfirePolicy.RunLatestOnly:
                // Fire only the most recent missed occurrence
                var latestMissed = CalculateMissedOccurrences(entry, now).LastOrDefault();
                if (latestMissed != default)
                {
                    PublishScheduleTriggered(id, entry, latestMissed, now, true);
                    _logger.LogInformation("[Scheduling] Fired latest missed occurrence for schedule {Id} '{Title}' (RunLatestOnly)",
                        id, entry.DisplayName);
                }
                break;

            default:
                _logger.LogWarning("[Scheduling] Unknown misfire policy {Policy} for schedule {Id}",
                    entry.Definition.MisfirePolicy, id);
                break;
        }
    }

    /// <summary>
    /// PHASE 3: Calculate all missed occurrences for a schedule.
    /// Limited to last 30 days or 100 occurrences to prevent runaway execution.
    /// </summary>
    private List<DateTimeOffset> CalculateMissedOccurrences(ScheduleEntry entry, DateTimeOffset now)
    {
        var missed = new List<DateTimeOffset>();
        if (entry.Definition.Trigger.Recurrence is null || !entry.NextFireTime.HasValue)
            return missed;

        try
        {
            var cronExpr = CronExpression.Parse(
                entry.Definition.Trigger.Recurrence.CronExpression,
                entry.Definition.TimeZoneId);

            var current = entry.NextFireTime.Value;
            var cutoffTime = now.AddDays(-30); // Only catch up for last 30 days
            
            // Limit to prevent infinite loop (max 100 missed occurrences or 30 days)
            int safeguard = 0;
            while (current < now && current >= cutoffTime && safeguard++ < 100)
            {
                missed.Add(current);
                var next = cronExpr.GetNextOccurrence(current);
                if (next is null || next >= now)
                    break;
                current = next.Value;
            }

            if (safeguard >= 100)
            {
                _logger.LogWarning("[Scheduling] Reached 100 missed occurrences limit for schedule {Id}, stopping catch-up",
                    entry.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Scheduling] Failed to calculate missed occurrences for schedule {Id}", entry.Id);
        }

        return missed;
    }

    /// <summary>
    /// PHASE 3: Publish ScheduleTriggered event.
    /// </summary>
    private void PublishScheduleTriggered(Guid id, ScheduleEntry entry, DateTimeOffset scheduledTime,
        DateTimeOffset actualFireTime, bool isMisfire)
    {
        _lastFired = new ScheduleFire(id, entry.DisplayName, entry.HandlerReference, actualFireTime);
        _eventBus.Publish(new ScheduleTriggered
        {
            CorrelationId   = JARVIS.Contracts.Common.CorrelationId.New(),
            ScheduleId      = id,
            ScheduledTime   = scheduledTime,
            ActualFireTime  = actualFireTime,
            IsMisfire       = isMisfire,
            HandlerReference= entry.HandlerReference,
            DisplayName     = entry.DisplayName,
            Category        = entry.Definition.Category
        });
    }

    /// <summary>
    /// PHASE 3: Compute next fire time with timezone support, holiday checking, and weekend skipping.
    /// </summary>
    private DateTimeOffset? ComputeNextFire(ScheduleDefinition def, DateTimeOffset from)
    {
        // One-shot: return if future, else null (past one-shots don't reschedule)
        if (def.Trigger.OneShot.HasValue && def.Trigger.OneShot.Value > from)
            return def.Trigger.OneShot.Value;
        
        // Recurring: parse cron expression with timezone support and compute next occurrence
        if (def.Trigger.Recurrence is not null)
        {
            try
            {
                // PHASE 3: Use CronExpression with timezone support
                var cronExpr = CronExpression.Parse(def.Trigger.Recurrence.CronExpression, def.TimeZoneId);
                var next = cronExpr.GetNextOccurrence(from);

                if (next is null)
                    return null;

                // PHASE 3: Apply holiday and weekend skipping
                next = SkipHolidaysAndWeekends(def, next.Value);

                // A repeat with an end ("until 6 pm", "for a week") stops after it.
                if (def.Trigger.Until is { } until && next > until)
                    return null;

                return next;
            }
            catch (Exception ex)
            {
                // Invalid cron expression — log and return null (schedule becomes inactive)
                // This is fail-safe: a malformed recurrence won't crash the scheduler
                _logger.LogError(ex, "[Scheduling] Invalid cron '{Cron}' or timezone '{Tz}'",
                    def.Trigger.Recurrence.CronExpression, def.TimeZoneId);
                return null;
            }
        }
        
        return null; // No one-shot, no recurrence → inactive
    }

    /// <summary>
    /// PHASE 3: Skip holidays and weekends if configured.
    /// </summary>
    private DateTimeOffset SkipHolidaysAndWeekends(ScheduleDefinition def, DateTimeOffset candidate)
    {
        int iterations = 0;
        const int maxIterations = 365; // Safety limit to prevent infinite loop

        while (iterations++ < maxIterations)
        {
            bool shouldSkip = false;

            // Check weekend skipping - optimize by jumping to Monday if on weekend
            if (def.SkipWeekends)
            {
                if (candidate.DayOfWeek == DayOfWeek.Saturday)
                {
                    candidate = candidate.AddDays(2); // Saturday -> Monday
                    continue;
                }
                else if (candidate.DayOfWeek == DayOfWeek.Sunday)
                {
                    candidate = candidate.AddDays(1); // Sunday -> Monday
                    continue;
                }
            }

            // Check holiday calendar
            if (!string.IsNullOrWhiteSpace(def.HolidayCalendar))
            {
                var calendar = LoadHolidayCalendar(def.HolidayCalendar);
                if (calendar is not null && calendar.IsHoliday(candidate))
                {
                    shouldSkip = true;
                    _logger.LogDebug("[Scheduling] Skipping holiday date {Date} for schedule with HolidayCalendar='{Calendar}'",
                        candidate.ToString("yyyy-MM-dd"), def.HolidayCalendar);
                }
            }

            if (!shouldSkip)
                return candidate;

            // Move to next day and re-evaluate
            candidate = candidate.AddDays(1);
        }

        // Safety fallback: if we couldn't find a valid date after 365 iterations, return original
        _logger.LogWarning("[Scheduling] Could not find valid date after {Iterations} iterations, using original date",
            maxIterations);
        return candidate;
    }

    /// <summary>
    /// PHASE 3: Load holiday calendar from JSON file with caching.
    /// </summary>
    private HolidayCalendar? LoadHolidayCalendar(string name)
    {
        // Return cached calendar if available
        if (_holidayCalendars.TryGetValue(name, out var cached))
            return cached;

        try
        {
            // Try to load from file
            var filePath = Path.Combine(_calendarBasePath, $"{name}.json");
            if (!File.Exists(filePath))
            {
                _logger.LogWarning("[Scheduling] Holiday calendar file not found: {Path}", filePath);
                return null;
            }

            var calendar = HolidayCalendar.LoadFromFile(filePath);
            _holidayCalendars.TryAdd(name, calendar);
            _logger.LogInformation("[Scheduling] Loaded holiday calendar '{Name}' with {Count} holidays",
                name, calendar.Holidays.Count);
            return calendar;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Scheduling] Failed to load holiday calendar '{Name}'", name);
            return null;
        }
    }

    private static ScheduleEntry MapEntry(SqliteDataReader r)
    {
        var trigger = JsonSerializer.Deserialize<ScheduleTrigger>(r.GetString(2))
                      ?? new ScheduleTrigger();
        var def = new ScheduleDefinition
        {
            DisplayName      = r.GetString(1),
            Trigger          = trigger,
            HandlerReference = r.GetString(3),
            MisfirePolicy    = Enum.Parse<MisfirePolicy>(r.GetString(4)),
            TimeZoneId       = r.GetString(5),
            HolidayCalendar  = r.IsDBNull(7) ? null : r.GetString(7),
            SkipWeekends     = !r.IsDBNull(8) && r.GetInt32(8) == 1,
            Category         = r.IsDBNull(9) ? null : r.GetString(9),
            Priority         = r.IsDBNull(10) ? null : Enum.Parse<NotificationPriority>(r.GetString(10))
        };
        DateTimeOffset? next = r.IsDBNull(6) ? null : DateTimeOffset.Parse(r.GetString(6));
        return new ScheduleEntry(Guid.Parse(r.GetString(0)), def.DisplayName, def, next, def.HandlerReference);
    }

    public void Dispose() => _ticker.Dispose();
}

internal sealed record ScheduleEntry(
    Guid             Id,
    string           DisplayName,
    ScheduleDefinition Definition,
    DateTimeOffset?  NextFireTime,
    string           HandlerReference);