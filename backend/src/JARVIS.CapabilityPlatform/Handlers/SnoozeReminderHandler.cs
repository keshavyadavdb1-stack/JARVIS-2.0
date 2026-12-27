using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SCHED-006 — SnoozeReminder
/// Snoozes an existing reminder by a specified duration (e.g., 5 min, 10 min, 1 hour).
///
/// Risk: Low — temporarily reschedules a reminder.
/// Idempotent: Idempotent (multiple snoozes of same amount have same effect).
///
/// Argument contract:
///   { "scheduleId": string }       — GUID of the reminder to snooze
///   { "snoozeMinutes": double? }   — snooze duration in minutes (default: 10)
///   { "snoozeHours": double? }     — snooze duration in hours
///
/// Resolution priority: snoozeMinutes > snoozeHours
/// </summary>
public sealed class SnoozeReminderHandler : CapabilityHandlerBase<SnoozeReminderArgs>
{
    private readonly IScheduleManagement _scheduler;
    private readonly IRecentScheduleFires? _recentFires;

    /// <summary>How long after a reminder goes off a bare "snooze" still means that reminder.</summary>
    internal static readonly TimeSpan RecentFireWindow = TimeSpan.FromHours(2);

    public SnoozeReminderHandler(
        IScheduleManagement scheduler,
        ILogger<SnoozeReminderHandler> logger,
        IRecentScheduleFires? recentFires = null) : base(logger)
    {
        _scheduler = scheduler;
        _recentFires = recentFires;
    }

    /// <summary>Category marking the one-off copy made when a repeating reminder is snoozed.</summary>
    internal static string SnoozeCopyCategory(Guid originalId) => $"snooze-of:{originalId:N}";

    protected override async Task<CapabilityResult> ExecuteAsync(
        SnoozeReminderArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // "snooze" right after a reminder went off means that reminder (a one-off one is no longer active).
        Guid id;
        if (string.IsNullOrWhiteSpace(args.ScheduleId)
            && _recentFires?.LastFired is { } fired
            && fired.HandlerReference.Equals("notification:reminder", StringComparison.OrdinalIgnoreCase)
            && DateTimeOffset.UtcNow - fired.FiredAt < RecentFireWindow)
        {
            id = fired.ScheduleId;
        }
        else
        {
            var (resolved, refError) = await ScheduleReference.ResolveAsync(_scheduler, args.ScheduleId, "notification:reminder", ct);
            if (refError is not null)
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    string.IsNullOrWhiteSpace(args.ScheduleId) && refError == ScheduleReference.NoReminders
                        ? "No reminder has gone off recently, sir, so there's nothing to snooze."
                        : refError);
            id = resolved;
        }

        // Calculate snooze duration
        double snoozeDuration;
        if (args.SnoozeMinutes.HasValue)
        {
            snoozeDuration = args.SnoozeMinutes.Value;
        }
        else if (args.SnoozeHours.HasValue)
        {
            snoozeDuration = args.SnoozeHours.Value * 60;
        }
        else
        {
            snoozeDuration = 10; // Default: 10 minutes
        }

        if (snoozeDuration <= 0)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "Snooze duration must be positive.");

        // Get existing schedule
        var allSchedules = await _scheduler.ListAsync("notification:reminder", includeDisabled: true, ct);
        var existing = allSchedules.FirstOrDefault(s => s.Id == id);
        
        if (existing is null)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                "I couldn't find that reminder, sir.", sw.Elapsed);

        var newFireTime = DateTimeOffset.UtcNow.AddMinutes(snoozeDuration);
        var snoozeDef = new ScheduleDefinition
        {
            DisplayName = existing.DisplayName,
            Trigger = new ScheduleTrigger { OneShot = newFireTime },
            HandlerReference = existing.HandlerReference,
            MisfirePolicy = existing.MisfirePolicy,
            TimeZoneId = existing.TimeZoneId,
            CorrelationId = JARVIS.Contracts.Common.CorrelationId.Empty,
            SkipWeekends = existing.SkipWeekends,
            HolidayCalendar = existing.HolidayCalendar
        };

        Guid snoozedId;
        if (existing.Trigger.Recurrence is not null)
        {
            // A repeating reminder keeps its schedule: the snooze is a one-off copy. (Rewriting it to a
            // one-off time used to end "every day at 8 am" after the first snooze.)
            // F29: snoozing again replaces the pending copy instead of adding a second alert.
            var copyTag = SnoozeCopyCategory(id);
            foreach (var pending in allSchedules.Where(s => s.IsEnabled && s.Id != id))
                if ((await _scheduler.GetAsync(pending.Id, ct))?.Category == copyTag)
                    await _scheduler.CancelAsync(pending.Id, ct);
            snoozeDef = snoozeDef with { Category = copyTag };
            var created = await _scheduler.CreateAsync(snoozeDef, ct);
            if (!created.Succeeded)
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                    created.ValidationError ?? "Failed to snooze reminder.", sw.Elapsed);
            snoozedId = created.ScheduleId;
            // A nag ("keep reminding me") rests while snoozed; the snoozed reminder comes once, at the new time.
            if ((await _scheduler.GetAsync(id, includeDisabled: true, ct))?.Category == CreateReminderHandler.NagCategory)
                await _scheduler.CancelAsync(id, ct);
        }
        else
        {
            if (!existing.IsEnabled)
                await _scheduler.EnableAsync(id, true, ct);
            if (!await _scheduler.ModifyAsync(id, snoozeDef, ct))
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                    "Failed to snooze reminder.", sw.Elapsed);
            snoozedId = id;
        }
        sw.Stop();

        Logger.LogInformation("[CAP-SCHED-006] Snoozed reminder {Id} for {Duration} minutes",
            id, snoozeDuration);

        return CapabilityResult.Success(new
        {
            scheduleId = snoozedId,
            message = $"Sure, sir. I'll remind you {ReminderFormat.About(ReminderFormat.Message(existing.DisplayName))} again {ReminderFormat.In(newFireTime)}, at {newFireTime.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture)}.",
            newFireTime = newFireTime.ToString("O"),
            snoozedForMinutes = snoozeDuration
        }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.SnoozeReminder,
        Version          = SemanticVersion.V1,
        DisplayName      = "Snooze Reminder",
        Description      = "Snoozes an existing reminder by temporarily rescheduling it after a specified duration.",
        CategoryCode     = "SCHED",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SCHED.Write",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(10),
        SupportsCancellation         = true,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record SnoozeReminderArgs
{
    /// <summary>Schedule GUID, a name fragment ("stretch"), or empty when only one is active.</summary>
    [System.ComponentModel.Description("reminder id, or words from its name, e.g. \"stretch\"")]
    public string? ScheduleId { get; init; }
    public double? SnoozeMinutes { get; init; }
    public double? SnoozeHours { get; init; }
}
