using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-SC-01 — IScheduleManagement
/// Create/modify/cancel a schedule (reminder, recurring task, workflow trigger).
/// Interface Spec §2.11.
///
/// INVARIANT: Scheduler NEVER directly invokes a capability (forbidden coupling, §6.5).
/// It publishes EVT-12 ScheduleTriggered only.
///
/// INVARIANT: Schedule persists across restart (crash recovery per ADR-019).
/// Misfire policy is explicit per schedule — never an undefined default.
/// </summary>
public interface IScheduleManagement
{
    Task<ScheduleCreationResult> CreateAsync(ScheduleDefinition definition, CancellationToken ct = default);
    Task<bool> ModifyAsync(Guid scheduleId, ScheduleDefinition updatedDefinition, CancellationToken ct = default);
    Task<bool> CancelAsync(Guid scheduleId, CancellationToken ct = default);
    Task<bool> EnableAsync(Guid scheduleId, bool enabled, CancellationToken ct = default);
    Task<ScheduleDefinition?> GetAsync(Guid scheduleId, CancellationToken ct = default);

    /// <summary>Like <see cref="GetAsync(Guid, CancellationToken)"/>, optionally including paused (disabled) schedules.</summary>
    Task<ScheduleDefinition?> GetAsync(Guid scheduleId, bool includeDisabled, CancellationToken ct = default) =>
        GetAsync(scheduleId, ct);
    Task<IReadOnlyList<ScheduleInfo>> ListAsync(string? handlerReference = null, bool includeDisabled = false, CancellationToken ct = default);
}

/// <summary>
/// Lightweight schedule info for listing operations.
/// </summary>
public sealed record ScheduleInfo
(
    Guid Id,
    string DisplayName,
    ScheduleTrigger Trigger,
    string HandlerReference,
    MisfirePolicy MisfirePolicy,
    string TimeZoneId,
    bool IsEnabled,
    DateTimeOffset? NextFireTime,
    DateTimeOffset CreatedAt,
    string? HolidayCalendar,
    bool SkipWeekends
);

public sealed record ScheduleDefinition
{
    public required string DisplayName { get; init; }
    public required ScheduleTrigger Trigger { get; init; }

    /// <summary>
    /// Reference to the workflow or capability handler that runs when this fires.
    /// Validated at creation time — invalid handler reference = rejected.
    /// </summary>
    public required string HandlerReference { get; init; }

    public required MisfirePolicy MisfirePolicy { get; init; }
    public required string TimeZoneId { get; init; }
    public CorrelationId CorrelationId { get; init; }

    /// <summary>
    /// PHASE 3: Holiday calendar name to skip execution on holidays.
    /// Null = no holiday checking.
    /// </summary>
    public string? HolidayCalendar { get; init; }

    /// <summary>
    /// PHASE 3: If true, skip execution on weekends (Saturday, Sunday).
    /// </summary>
    public bool SkipWeekends { get; init; }

    /// <summary>
    /// Optional category/tag for grouping reminders (e.g., "work", "personal", "health").
    /// </summary>
    public string? Category { get; init; }

    /// <summary>
    /// Optional priority for display ordering (Low, Normal, High, Critical).
    /// </summary>
    public NotificationPriority? Priority { get; init; }
}

public sealed record ScheduleTrigger
{
    public DateTimeOffset? OneShot { get; init; }
    public RecurrenceRule? Recurrence { get; init; }

    /// <summary>A repeating schedule stops after this time ("every hour until 6 pm", "for a week"). Null = no end.</summary>
    public DateTimeOffset? Until { get; init; }
}

public sealed record RecurrenceRule(string CronExpression);

public enum MisfirePolicy
{
    /// <summary>Fire once immediately on recovery, then resume normal cadence.</summary>
    CatchUpOnce,

    /// <summary>Skip all missed occurrences, fire at next upcoming time.</summary>
    SkipToNext,

    /// <summary>Fire every missed occurrence in order.</summary>
    CatchUpAll,

    /// <summary>PHASE 3: Run all missed occurrences immediately (no order guarantee).</summary>
    RunAllMissed,

    /// <summary>PHASE 3: Run only the most recent missed occurrence.</summary>
    RunLatestOnly
}

public sealed record ScheduleCreationResult
{
    public required Guid ScheduleId { get; init; }
    public required DateTimeOffset NextFireTime { get; init; }
    public string? ValidationError { get; init; }
    public bool Succeeded => ValidationError is null;
}

/// <summary>A schedule that has just fired.</summary>
public sealed record ScheduleFire(Guid ScheduleId, string DisplayName, string HandlerReference, DateTimeOffset FiredAt);

/// <summary>
/// The schedule that fired most recently (kept in memory), so "snooze" right after a reminder goes off
/// snoozes that reminder — a one-off reminder is disabled once it has fired and no longer counts as active.
/// </summary>
public interface IRecentScheduleFires
{
    ScheduleFire? LastFired { get; }
}
