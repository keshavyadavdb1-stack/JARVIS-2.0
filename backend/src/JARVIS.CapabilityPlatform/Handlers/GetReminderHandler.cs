using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SCHED-004 — GetReminder
/// Gets details of a specific reminder by ID.
///
/// Argument contract:
///   { "scheduleId": string }  — GUID of the reminder schedule
/// </summary>
public sealed class GetReminderHandler : CapabilityHandlerBase<GetReminderArgs>
{
    private readonly IScheduleManagement _scheduler;

    public GetReminderHandler(
        IScheduleManagement scheduler,
        ILogger<GetReminderHandler> logger) : base(logger)
    {
        _scheduler = scheduler;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(
        GetReminderArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var (id, refError) = await ScheduleReference.ResolveAsync(_scheduler, args.ScheduleId, "notification:reminder", ct);
        if (refError is not null)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, refError, sw.Elapsed);

        // Use ListAsync with includeDisabled to get full ScheduleInfo (has Id, IsEnabled, CreatedAt)
        var schedules = await _scheduler.ListAsync("notification:reminder", includeDisabled: true, ct);
        var schedule = schedules.FirstOrDefault(s => s.Id == id);
        if (schedule is null)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                "I couldn't find that reminder, sir.", sw.Elapsed);

        // Also get the definition for trigger details
        sw.Stop();

        var message = ReminderFormat.Message(schedule.DisplayName);
        var about = ReminderFormat.About(message);
        var recurrence = schedule.Trigger.Recurrence?.CronExpression;
        string reply;
        if (!schedule.IsEnabled)
            reply = recurrence is not null || schedule.NextFireTime > DateTimeOffset.UtcNow
                ? $"Your reminder {about} is paused, sir. Say \"resume the {message} reminder\" to turn it back on."
                : $"Your reminder {about} already went off{(schedule.Trigger.OneShot is { } o ? " " + ReminderFormat.When(o) : "")}, sir.";
        else if (recurrence is not null)
            reply = $"Your reminder {about} repeats {ReminderFormat.Repeat(recurrence)}"
                  + (schedule.Trigger.Until is { } u ? " " + ReminderFormat.Until(u) : "")
                  + (schedule.NextFireTime is { } nr ? $". The next one is {ReminderFormat.When(nr)}, sir." : ", sir.");
        else if (schedule.NextFireTime is { } tn && ReminderFormat.IsTimer(message, out var length))
            reply = $"Your {length} timer is up at {tn.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture)}, sir. That's {ReminderFormat.In(tn)}.";
        else if (schedule.NextFireTime is { } an && ReminderFormat.IsAlarm(message))
            reply = $"Your alarm is set for {ReminderFormat.When(an)}, sir. That's {ReminderFormat.In(an)}.";
        else
            reply = schedule.NextFireTime is { } n
                ? $"Your reminder {about} is set for {ReminderFormat.When(n)}, sir. That's {ReminderFormat.In(n)}."
                : $"Your reminder {about} has no time set, sir.";

        return CapabilityResult.Success(new
        {
            id = schedule.Id,
            scheduleId = schedule.Id,
            message = reply,
            reminderText = message,
            nextFireTime = schedule.NextFireTime?.ToString("O"),
            recurrence,
            isRecurring = recurrence is not null,
            isEnabled = schedule.IsEnabled,
            timeZoneId = schedule.TimeZoneId,
            createdAt = schedule.CreatedAt.ToString("O")
        }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.GetReminder,
        Version          = SemanticVersion.V1,
        DisplayName      = "Get Reminder",
        Description      = "Gets detailed information about a specific reminder by its ID.",
        CategoryCode     = "SCHED",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SCHED.Read",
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

public sealed record GetReminderArgs
{
    /// <summary>Schedule GUID, a name fragment ("stretch"), or empty when only one is active.</summary>
    [System.ComponentModel.Description("reminder id, or words from its name, e.g. \"stretch\"")]
    public string? ScheduleId { get; init; }
}