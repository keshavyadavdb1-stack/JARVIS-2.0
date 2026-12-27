using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SCHED-005 — ModifyReminder
/// Modifies an existing reminder (reschedule, change message, enable/disable, change recurrence).
///
/// Argument contract:
///   { "scheduleId": string }        — GUID of the reminder to modify
///   { "message": string? }          — new reminder text
///   { "fireAtUtc": string? }        — new absolute fire time (one-shot)
///   { "delayMinutes": int? }        — new relative delay (one-shot)
///   { "delayHours": int? }          — new relative delay in hours (one-shot)
///   { "recurrence": string? }       — new cron expression for recurring
///   { "recurrenceType": string? }   — new preset: "daily", "weekly", "monthly", "weekdays", "weekends"
///   { "enabled": bool? }            — enable/disable the reminder
///   { "timeZoneId": string? }       — new timezone
///   { "skipWeekends": bool? }       — skip weekends for recurring
///   { "holidayCalendar": string? }  — holiday calendar name
///
/// Note: To clear recurrence and make it one-shot, provide fireAtUtc/delayMinutes/delayHours without recurrence.
/// To make one-shot recurring, provide recurrence/recurrenceType without one-shot time.
/// </summary>
public sealed class ModifyReminderHandler : CapabilityHandlerBase<ModifyReminderArgs>
{
    private readonly IScheduleManagement _scheduler;

    public ModifyReminderHandler(
        IScheduleManagement scheduler,
        ILogger<ModifyReminderHandler> logger) : base(logger)
    {
        _scheduler = scheduler;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(
        ModifyReminderArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (!string.IsNullOrWhiteSpace(args.Clarify))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule, args.Clarify);

        // Resuming looks at paused reminders too.
        var (id, refError) = await ScheduleReference.ResolveAsync(_scheduler, args.ScheduleId, "notification:reminder", ct,
            includeDisabled: args.Enabled == true);
        if (refError is not null)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, refError);

        // Get the existing schedule (including disabled ones)
        var allSchedules = await _scheduler.ListAsync("notification:reminder", includeDisabled: true, ct);
        var existingInfo = allSchedules.FirstOrDefault(s => s.Id == id);
        
        if (existingInfo is null)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                "I couldn't find that reminder, sir.", sw.Elapsed);

        // Verify it's a reminder
        if (!existingInfo.HandlerReference.Equals("notification:reminder", StringComparison.OrdinalIgnoreCase))
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                "That isn't one of your reminders, sir.", sw.Elapsed);

        var name = ReminderFormat.Message(existingInfo.DisplayName);

        // Pause: keep everything, stop it firing.
        if (args.Enabled == false)
        {
            if (existingInfo.IsEnabled)
                await _scheduler.EnableAsync(id, false, ct);
            return CapabilityResult.Success(new
            {
                scheduleId = id,
                enabled = false,
                message = $"Okay, sir. I've paused your reminder {ReminderFormat.About(name)}. Just say \"resume the {name} reminder\" when you want it back."
            }, sw.Elapsed);
        }

        // Nothing to change ("change my gym reminder"): ask what, rather than "moving" it to the same time.
        var changesSomething = args.Enabled == true || args.PostponeMinutes is not null || !string.IsNullOrWhiteSpace(args.Message)
            || !string.IsNullOrWhiteSpace(args.FireAtUtc) || !string.IsNullOrWhiteSpace(args.Recurrence)
            || !string.IsNullOrWhiteSpace(args.RecurrenceType) || args.DelayMinutes is not null || args.DelayHours is not null
            || args.SkipWeekends is not null || args.HolidayCalendar is not null || args.TimeZoneId is not null;
        if (!changesSomething)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                $"What would you like to change about your reminder {ReminderFormat.About(name)}, sir? A new time, like \"move it to 6 pm\", or new words?");

        // "postpone the meeting reminder by 30 minutes"
        ScheduleTrigger? newTrigger;
        if (args.PostponeMinutes is { } postpone)
        {
            if (existingInfo.Trigger.Recurrence is not null)
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                    $"That reminder repeats, sir, so I can't push it back. Should I move it to a new time instead, like \"move the {name} reminder to 9 am\"?");
            var from = existingInfo.NextFireTime ?? existingInfo.Trigger.OneShot ?? DateTimeOffset.UtcNow;
            if (from < DateTimeOffset.UtcNow) from = DateTimeOffset.UtcNow;
            newTrigger = new ScheduleTrigger { OneShot = from.AddMinutes(postpone) };
        }
        else
        {
            newTrigger = BuildNewTrigger(args, existingInfo.Trigger);
        }
        if (newTrigger is null)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                "That time has already passed, sir. What time should I move it to?");
        }
        // A repeat keeps its end ("until 6 pm") when only its time changes.
        if (newTrigger.Recurrence is not null && newTrigger.Until is null)
            newTrigger = newTrigger with { Until = existingInfo.Trigger.Until };
        // e.g. a nag stays a nag. F19: include paused reminders, or resuming a paused nag
        // saved its category as null and "done" no longer stopped it.
        var category = (await _scheduler.GetAsync(id, includeDisabled: true, ct))?.Category;

        // Build updated definition
        var updatedDef = new ScheduleDefinition
        {
            Category = category,
            DisplayName = !string.IsNullOrWhiteSpace(args.Message)
                ? $"Reminder: {args.Message.Truncate(150)}"
                : existingInfo.DisplayName,
            Trigger = newTrigger,
            HandlerReference = existingInfo.HandlerReference,
            MisfirePolicy = existingInfo.MisfirePolicy,
            TimeZoneId = args.TimeZoneId ?? existingInfo.TimeZoneId,
            CorrelationId = JARVIS.Contracts.Common.CorrelationId.Empty,
            SkipWeekends = args.SkipWeekends ?? existingInfo.SkipWeekends,
            HolidayCalendar = args.HolidayCalendar ?? existingInfo.HolidayCalendar
        };

        // A finished one-off reminder can only come back with a new time.
        var resuming = args.Enabled == true && !existingInfo.IsEnabled;
        if (updatedDef.Trigger.Recurrence is null && (updatedDef.Trigger.OneShot ?? DateTimeOffset.MinValue) <= DateTimeOffset.UtcNow)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                $"Your reminder {ReminderFormat.About(name)} has already gone off, sir. What new time should I set, like \"move the {name} reminder to 6 pm\"?");

        if (resuming)
            await _scheduler.EnableAsync(id, true, ct);

        // Modify the schedule
        var success = await _scheduler.ModifyAsync(id, updatedDef, ct);
        sw.Stop();

        if (!success)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                "Sorry, sir, I couldn't change that reminder.", sw.Elapsed);

        Logger.LogInformation("[CAP-SCHED-005] Modified reminder {Id}", id);

        var newName = ReminderFormat.Message(updatedDef.DisplayName);
        var whenText = updatedDef.Trigger.Recurrence is { } rule
            ? ReminderFormat.Repeat(rule.CronExpression)
            : $"{ReminderFormat.When(updatedDef.Trigger.OneShot!.Value)}. That's {ReminderFormat.In(updatedDef.Trigger.OneShot!.Value)}";
        var reply = resuming ? $"Okay, sir. Your reminder {ReminderFormat.About(newName)} is back on: {whenText}."
                  : newName != name ? $"Done, sir. It now says \"{newName}\", still {whenText}."
                  : $"Done, sir. Your reminder {ReminderFormat.About(name)} is now {whenText}.";

        return CapabilityResult.Success(new
        {
            scheduleId = id,
            message = reply,
            nextFireTime = updatedDef.Trigger.OneShot?.ToString("O"),
            recurrence = updatedDef.Trigger.Recurrence?.CronExpression,
            isRecurring = updatedDef.Trigger.Recurrence is not null,
            enabled = true
        }, sw.Elapsed);
    }

    private ScheduleTrigger? BuildNewTrigger(ModifyReminderArgs args, ScheduleTrigger existingTrigger)
    {
        // Priority: recurrence > recurrenceType > fireAtUtc > delayMinutes > delayHours > existing
        
        if (!string.IsNullOrWhiteSpace(args.Recurrence))
        {
            return new ScheduleTrigger { Recurrence = new RecurrenceRule(args.Recurrence) };
        }
        
        if (!string.IsNullOrWhiteSpace(args.RecurrenceType))
        {
            var cron = GetCronFromPreset(args.RecurrenceType);
            if (cron is null)
                return null;
            return new ScheduleTrigger { Recurrence = new RecurrenceRule(cron) };
        }
        
        if (!string.IsNullOrWhiteSpace(args.FireAtUtc))
        {
            if (!DateTimeOffset.TryParse(args.FireAtUtc, out var fireAt))
                return null;
            
            if (fireAt <= DateTimeOffset.UtcNow.AddSeconds(2))
                return null;

            // "move my daily water reminder to 9 am": still daily, now at 9 am.
            if (existingTrigger.Recurrence is { } rule
                && System.Text.RegularExpressions.Regex.Match(rule.CronExpression, @"^\d+ \d+ (.+)$") is { Success: true } cron)
            {
                var local = fireAt.ToLocalTime();
                return new ScheduleTrigger { Recurrence = new RecurrenceRule($"{local.Minute} {local.Hour} {cron.Groups[1].Value}") };
            }
            
            return new ScheduleTrigger { OneShot = fireAt };
        }
        
        if (args.DelayMinutes.HasValue)
        {
            var fireAt = DateTimeOffset.UtcNow.AddMinutes(args.DelayMinutes.Value);
            if (fireAt <= DateTimeOffset.UtcNow.AddSeconds(2))
                return null;
            return new ScheduleTrigger { OneShot = fireAt };
        }
        
        if (args.DelayHours.HasValue)
        {
            var fireAt = DateTimeOffset.UtcNow.AddHours(args.DelayHours.Value);
            if (fireAt <= DateTimeOffset.UtcNow.AddSeconds(2))
                return null;
            return new ScheduleTrigger { OneShot = fireAt };
        }
        
        // No new trigger specified, keep existing
        return existingTrigger;
    }

    private static string? GetCronFromPreset(string preset) => preset.ToLowerInvariant() switch
    {
        "daily"       => "0 9 * * *",
        "weekly"      => "0 9 * * 1",
        "monthly"     => "0 9 1 * *",
        "weekdays"    => "0 9 * * 1-5",
        "weekends"    => "0 9 * * 0,6",
        _             => null
    };

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ModifyReminder,
        Version          = SemanticVersion.V1,
        DisplayName      = "Modify Reminder",
        Description      = "Modifies an existing reminder (reschedule, change message, enable/disable, change recurrence).",
        CategoryCode     = "SCHED",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SCHED.Write",
        IdempotencyClass = IdempotencyClass.IdempotentWithKey,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(10),
        SupportsCancellation         = true,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record ModifyReminderArgs
{
    /// <summary>Schedule GUID, a name fragment ("stretch"), or empty when only one is active.</summary>
    [System.ComponentModel.Description("reminder id, or words from its name, e.g. \"stretch\"")]
    public string? ScheduleId { get; init; }
    public string? Message { get; init; }
    public string? FireAtUtc { get; init; }
    public double? DelayMinutes { get; init; }
    public double? DelayHours { get; init; }
    public string? Recurrence { get; init; }
    public string? RecurrenceType { get; init; }
    public bool? Enabled { get; init; }
    public string? TimeZoneId { get; init; }
    public bool? SkipWeekends { get; init; }
    public string? HolidayCalendar { get; init; }
    /// <summary>"postpone it by 30 minutes": minutes added to the reminder's current time.</summary>
    public double? PostponeMinutes { get; init; }
    /// <summary>Set by the reminder parser when it needs to ask (impossible time): returned as the failure message.</summary>
    public string? Clarify { get; init; }
}

file static class StringExtensions
{
    public static string Truncate(this string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
