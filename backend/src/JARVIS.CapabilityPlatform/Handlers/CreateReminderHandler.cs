using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SCHED-001 — CreateReminder
/// Creates a reminder (one-shot or recurring) via the Scheduling module.
///
/// Risk: Low — creates a future notification, easily cancelled.
/// Idempotent: IdempotentWithKey (same idempotency key = same reminder, no duplicate).
///
/// Argument contract:
///   { "message": string }              — reminder text
///   { "fireAtUtc": string? }           — ISO-8601 datetime (one-shot, converted to UTC based on timezone)
///   { "delayMinutes": double? }        — relative delay from now in minutes (one-shot)
///   { "delayHours": double? }          — relative delay in hours (one-shot)
///   { "recurrence": string? }          — cron expression for recurring (e.g., "0 9 * * 1" = weekly Mon 9am)
///   { "recurrenceType": string? }      — preset: "daily", "weekly", "monthly", "weekdays", "weekends"
///   { "recurrenceTime": string? }      — time for preset recurrence (e.g., "14:30" for 2:30 PM, default: "09:00")
///   { "timeZoneId": string? }          — IANA/Windows timezone id (default: local)
///   { "skipWeekends": bool? }          — skip weekends for recurring (default: false)
///   { "holidayCalendar": string? }     — holiday calendar name to skip (default: null)
///   { "idempotencyKey": string? }      — unique key to prevent duplicate reminders (optional)
///
/// Resolution priority: fireAtUtc > delayMinutes > delayHours > recurrence
/// Timezone is applied to fireAtUtc and recurring schedules
/// </summary>
public sealed class CreateReminderHandler : CapabilityHandlerBase<CreateReminderArgs>
{
    private readonly IScheduleManagement _scheduler;

    public CreateReminderHandler(
        IScheduleManagement scheduler,
        ILogger<CreateReminderHandler> logger) : base(logger)
    {
        _scheduler = scheduler;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(
        CreateReminderArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // The sentence had no usable time (or an impossible one): ask instead of inventing a time.
        if (!string.IsNullOrWhiteSpace(args.Clarify))
            return CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired, args.Clarify);

        if (string.IsNullOrWhiteSpace(args.Message))
            return CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                "What should I remind you about, sir?");

        // Check for duplicate reminder using idempotency key
        if (!string.IsNullOrWhiteSpace(args.IdempotencyKey))
        {
            var existing = await _scheduler.ListAsync("notification:reminder", includeDisabled: false, ct);
            if (existing.Any(s => s.DisplayName.Contains($"[{args.IdempotencyKey}]")))
            {
                Logger.LogInformation("[CAP-SCHED-001] Reminder with idempotency key '{Key}' already exists, skipping creation",
                    args.IdempotencyKey);
                var existingReminder = existing.First(s => s.DisplayName.Contains($"[{args.IdempotencyKey}]"));
                return CapabilityResult.Success(new
                {
                    scheduleId = existingReminder.Id,
                    message = "You already have that reminder, sir.",
                    isExisting = true
                }, sw.Elapsed);
            }
        }

        var tzId = args.TimeZoneId ?? TimeZoneInfo.Local.Id;
        TimeZoneInfo timezone;
        try
        {
            timezone = TimeZoneInfo.FindSystemTimeZoneById(tzId);
        }
        catch (TimeZoneNotFoundException)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"Invalid timezone ID: '{tzId}'. Use IANA or Windows timezone identifiers.");
        }

        // Parse recurrence if provided
        ScheduleTrigger trigger;
        bool isRecurring = false;
        
        if (!string.IsNullOrWhiteSpace(args.Recurrence))
        {
            // Custom cron expression provided - validate it
            isRecurring = true;
            try
            {
                var testCron = JARVIS.Scheduling.CronExpression.Parse(args.Recurrence, tzId);
                trigger = new ScheduleTrigger 
                { 
                    Recurrence = new RecurrenceRule(args.Recurrence) 
                };
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[CAP-SCHED-001] Invalid recurrence '{Cron}': {Error}", args.Recurrence, ex.Message);
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                    "I couldn't work out how often to repeat that, sir. Could you say it another way, like \"every day at 8 am\"?");
            }
        }
        else if (!string.IsNullOrWhiteSpace(args.RecurrenceType))
        {
            // Preset recurrence type
            var time = args.RecurrenceTime ?? "09:00";
            var cron = GetCronFromPreset(args.RecurrenceType, time);
            if (cron is null)
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                    $"Unknown recurrence type: '{args.RecurrenceType}'. Use: daily, weekly, monthly, weekdays, weekends.");
            
            isRecurring = true;
            trigger = new ScheduleTrigger 
            { 
                Recurrence = new RecurrenceRule(cron) 
            };
        }
        else
        {
            // One-shot: resolve fire time and apply timezone conversion
            DateTimeOffset fireAt;
            
            if (!string.IsNullOrWhiteSpace(args.FireAtUtc))
            {
                if (!DateTimeOffset.TryParse(args.FireAtUtc, out var parsedTime))
                    return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                        $"Cannot parse 'fireAtUtc': '{args.FireAtUtc}'. Use ISO-8601 format.");
                
                // If the parsed time has no timezone info (DateTimeKind.Unspecified),
                // treat it as being in the specified timezone
                // Only a string with NO offset designator is wall-clock local time; an explicit
                // "+00:00" is UTC and must not be converted a second time.
                if (!System.Text.RegularExpressions.Regex.IsMatch(args.FireAtUtc.Trim(), @"(Z|[+-]\d{2}:?\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    // User provided time without timezone indicator, convert from specified timezone
                    var localTime = DateTime.SpecifyKind(parsedTime.DateTime, DateTimeKind.Unspecified);
                    fireAt = TimeZoneInfo.ConvertTimeToUtc(localTime, timezone);
                }
                else
                {
                    // User provided UTC or explicit timezone, use as-is
                    fireAt = parsedTime.ToUniversalTime();
                }
            }
            else if (args.DelayMinutes.HasValue)
            {
                fireAt = DateTimeOffset.UtcNow.AddMinutes(args.DelayMinutes.Value);
            }
            else if (args.DelayHours.HasValue)
            {
                fireAt = DateTimeOffset.UtcNow.AddHours(args.DelayHours.Value);
            }
            else
            {
                // No time at all: ask, never pick one ("When should I remind you …?").
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                    $"When should I remind you {ReminderFormat.About(args.Message)}, sir? Say a time, like \"at 6 pm\" or \"in 20 minutes\".");
            }

            // Validate: must be in the future (allow 2s buffer for processing overhead)
            if (fireAt <= DateTimeOffset.UtcNow.AddSeconds(2))
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                    $"That time has already passed, sir. When should I remind you {ReminderFormat.About(args.Message)}?");

            trigger = new ScheduleTrigger { OneShot = fireAt };
        }

        // How a repeat ends: "until 6 pm" / "for a week" (Until), "3 times" (Times), or a nag's safety stop.
        if (isRecurring && trigger.Recurrence is { } rule)
        {
            DateTimeOffset? until = null;
            if (!string.IsNullOrWhiteSpace(args.Until))
            {
                if (!DateTimeOffset.TryParse(args.Until, out var u))
                    return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule, $"Cannot parse 'until': '{args.Until}'.");
                until = u.ToUniversalTime();
            }
            var cron = JARVIS.Scheduling.CronExpression.Parse(rule.CronExpression, tzId);
            if (args.Times is int times && times > 0)
            {
                DateTimeOffset? nth = DateTimeOffset.UtcNow;
                for (var i = 0; i < times && nth is not null; i++) nth = cron.GetNextOccurrence(nth.Value);
                if (nth is { } last && (until is null || last < until)) until = last.AddSeconds(1);
            }
            if (args.Nag == true && until is null)
                until = DateTimeOffset.UtcNow.Add(NagLimit);
            if (until is { } end)
            {
                var first = cron.GetNextOccurrence(DateTimeOffset.UtcNow);
                if (first is null || first > end)
                    return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                        $"That would end before the first reminder, sir{(first is { } f ? $" (it would be {ReminderFormat.When(f)})" : "")}. When should it stop?");
                trigger = trigger with { Until = end };
            }
        }

        // Same text at the same time already set: don't add a second one.
        var active = await _scheduler.ListAsync("notification:reminder", includeDisabled: false, ct);
        var duplicate = active.FirstOrDefault(s =>
            ReminderFormat.Message(s.DisplayName).Equals(args.Message.Trim(), StringComparison.OrdinalIgnoreCase)
            && (trigger.Recurrence is { } r1
                ? s.Trigger.Recurrence?.CronExpression == r1.CronExpression
                : s.Trigger.OneShot is { } o && trigger.OneShot is { } n1 && Math.Abs((o - n1).TotalSeconds) < 60));
        if (duplicate is not null)
        {
            var whenText = duplicate.Trigger.Recurrence is { } dr ? ReminderFormat.Repeat(dr.CronExpression)
                         : duplicate.NextFireTime is { } dn ? ReminderFormat.When(dn) : "";
            return CapabilityResult.Success(new
            {
                scheduleId = duplicate.Id,
                message = $"You already have that one, sir: a reminder {ReminderFormat.About(args.Message)} {whenText}. I didn't add it twice.",
                isExisting = true
            }, sw.Elapsed);
        }

        var displayName = $"Reminder: {args.Message.Truncate(150)}";
        if (!string.IsNullOrWhiteSpace(args.IdempotencyKey))
        {
            displayName += $" [{args.IdempotencyKey}]";
        }

        var definition = new ScheduleDefinition
        {
            DisplayName     = displayName,
            Trigger         = trigger,
            HandlerReference= "notification:reminder",
            MisfirePolicy   = MisfirePolicy.CatchUpOnce,
            TimeZoneId      = tzId,
            CorrelationId   = JARVIS.Contracts.Common.CorrelationId.Empty,
            SkipWeekends    = args.SkipWeekends ?? false,
            HolidayCalendar = args.HolidayCalendar,
            Category        = args.Nag == true ? NagCategory : null
        };

        var result = await _scheduler.CreateAsync(definition, ct);
        sw.Stop();

        if (!result.Succeeded)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidSchedule,
                result.ValidationError ?? "Scheduling failed.", sw.Elapsed);

        Logger.LogInformation("[CAP-SCHED-001] Reminder '{Msg}' scheduled ({Type}) for {At}",
            args.Message, isRecurring ? "recurring" : "one-shot", result.NextFireTime.ToString("O"));

        // Said back the way a person would: "Sure, sir. I'll remind you to call mom today at 5:00 PM. That's in 3 hours."
        var timeDesc = trigger.Recurrence is { } rec ? ReminderFormat.Repeat(rec.CronExpression) : "";
        if (trigger.Until is { } stop && args.Nag != true)
            timeDesc += " " + ReminderFormat.Until(stop);
        if (args.Times is > 0)
            timeDesc += $", {args.Times} times";
        var next = result.NextFireTime;
        var about = ReminderFormat.About(args.Message);

        // Another reminder within 10 minutes: mention it, so two things at once are no surprise.
        var near = active
            .Where(s => s.NextFireTime is { } t && Math.Abs((t - next).TotalMinutes) <= 10)
            .OrderBy(s => s.NextFireTime)
            .FirstOrDefault();
        var nearNote = near is null || isRecurring ? ""
            : $" Heads up: you also have a reminder {ReminderFormat.About(ReminderFormat.Message(near.DisplayName))} at {near.NextFireTime!.Value.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture)}.";

        string reply;
        if (args.Nag == true)
            reply = $"Okay, sir. I'll keep reminding you {about} {timeDesc} until you say \"done\". "
                  + $"The first nudge is {ReminderFormat.When(next)}, and I'll stop by {ReminderFormat.When(trigger.Until ?? next)} at the latest.";
        else if (ReminderFormat.IsTimer(args.Message, out var length))
            reply = $"Sure, sir. Your {length} timer is running. I'll let you know when it's up, at {next.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture)}.";
        else if (ReminderFormat.IsAlarm(args.Message))
            reply = isRecurring
                ? $"Alarm set {timeDesc}, sir. The first one is {ReminderFormat.When(next)}."
                : $"Alarm set for {ReminderFormat.When(next)}, sir. That's {ReminderFormat.In(next)}.";
        else
            reply = isRecurring
                ? $"Done, sir. I'll remind you {about} {timeDesc}. The first one is {ReminderFormat.When(next)}."
                : $"Sure, sir. I'll remind you {about} {ReminderFormat.When(next)}. That's {ReminderFormat.In(next)}.";
        reply += nearNote;
        return CapabilityResult.Success(new
        {
            scheduleId   = result.ScheduleId,
            message      = reply,
            fireAt       = result.NextFireTime.ToString("O"),
            nextFireTime = result.NextFireTime.ToString("O"),
            reminderText = args.Message,
            isRecurring  = isRecurring,
            recurrence   = trigger.Recurrence?.CronExpression
        }, sw.Elapsed);
    }

    /// <summary>Category of a reminder that keeps repeating until dismissed ("done").</summary>
    public const string NagCategory = "nag";
    private static readonly TimeSpan NagLimit = TimeSpan.FromHours(2);

    private static string? GetCronFromPreset(string preset, string time)
    {
        // Parse time (HH:mm format)
        if (!TimeSpan.TryParse(time, out var timeOfDay))
            return null;

        var hour = timeOfDay.Hours;
        var minute = timeOfDay.Minutes;

        return preset.ToLowerInvariant() switch
        {
            "daily"       => $"{minute} {hour} * * *",      // Every day at specified time
            "weekly"      => $"{minute} {hour} * * 1",      // Every Monday at specified time
            "monthly"     => $"{minute} {hour} 1 * *",      // First day of month at specified time
            "weekdays"    => $"{minute} {hour} * * 1-5",    // Mon-Fri at specified time
            "weekends"    => $"{minute} {hour} * * 0,6",    // Sat-Sun at specified time
            _             => null
        };
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.CreateReminder,
        Version          = SemanticVersion.V1,
        DisplayName      = "Create Reminder",
        Description      = "Creates a one-shot or recurring reminder that fires at a specified time or on a schedule.",
        CategoryCode     = "SCHED",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SCHED.Write",
        IdempotencyClass = IdempotencyClass.IdempotentWithKey,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(10),
        SupportsCancellation         = true,
        SupportsCompensation         = true,
        CompensationCapabilityId     = CapabilityId.CancelSchedule,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record CreateReminderArgs
{
    public required string Message { get; init; }
    public string? FireAtUtc       { get; init; }
    public double? DelayMinutes    { get; init; }
    public double? DelayHours      { get; init; }
    public string? Recurrence      { get; init; }
    public string? RecurrenceType  { get; init; }
    public string? RecurrenceTime  { get; init; }  // e.g., "14:30" for 2:30 PM
    public string? TimeZoneId      { get; init; }
    public bool?   SkipWeekends    { get; init; }
    public string? HolidayCalendar { get; init; }
    public string? IdempotencyKey  { get; init; }  // Prevents duplicate reminders
    /// <summary>Set by the reminder parser when it needs to ask (no time, impossible date): returned as the failure message.</summary>
    public string? Clarify         { get; init; }
    /// <summary>A repeat stops after this time (ISO-8601).</summary>
    public string? Until           { get; init; }
    /// <summary>A repeat stops after this many reminders.</summary>
    public int?    Times           { get; init; }
    /// <summary>Keep reminding (every few minutes) until the user says "done"; stops on its own after 2 hours.</summary>
    public bool?   Nag             { get; init; }
}

file static class StringExtensions
{
    public static string Truncate(this string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}