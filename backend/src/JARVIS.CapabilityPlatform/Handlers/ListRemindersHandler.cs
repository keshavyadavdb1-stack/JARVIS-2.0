using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SCHED-003 — ListReminders
/// Lists all reminders for the user with filtering options.
///
/// Argument contract:
///   { "includeDisabled": bool? }     — include cancelled/completed reminders (default: false)
///   { "handlerReference": string? }  — filter by handler reference (default: all)
/// </summary>
public sealed class ListRemindersHandler : CapabilityHandlerBase<ListRemindersArgs>
{
    private readonly IScheduleManagement _scheduler;

    public ListRemindersHandler(
        IScheduleManagement scheduler,
        ILogger<ListRemindersHandler> logger) : base(logger)
    {
        _scheduler = scheduler;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(
        ListRemindersArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var schedules = await _scheduler.ListAsync(
            handlerReference: "notification:reminder",
            includeDisabled: args.IncludeDisabled ?? false,
            ct);

        sw.Stop();

        var reminders = schedules.Select(s => new
        {
            id              = s.Id,
            message         = ReminderFormat.Message(s.DisplayName),
            next            = s.NextFireTime,
            nextFireTime    = s.NextFireTime?.ToString("O"),
            isRecurring     = s.Trigger.Recurrence is not null,
            recurrence      = s.Trigger.Recurrence?.CronExpression,
            until           = s.Trigger.Until,
            isEnabled       = s.IsEnabled,
            timeZoneId      = s.TimeZoneId,
            createdAt       = s.CreatedAt.ToString("O"),
            skipWeekends    = s.SkipWeekends,
            holidayCalendar = s.HolidayCalendar
        }).ToList();

        // "what reminders do I have tomorrow", "when is my next reminder"
        var now = DateTimeOffset.Now;
        var day = args.Day?.Trim().ToLowerInvariant();
        var (from, to, label) = day switch
        {
            "today" => (now.Date, now.Date.AddDays(1), "today"),
            "tomorrow" => (now.Date.AddDays(1), now.Date.AddDays(2), "tomorrow"),
            "week" => (now.Date, now.Date.AddDays(7), "in the next 7 days"),
            _ => (DateTime.MinValue, DateTime.MaxValue, "")
        };
        // A repeating reminder is due in the window if any occurrence is, not only its next one
        // ("tomorrow" for a daily 8 AM reminder whose next run is today).
        DateTimeOffset? FirstIn(string? cron, string tz)
        {
            if (cron is null || label.Length == 0) return null;
            if (!JARVIS.Scheduling.CronExpression.TryParse(cron, tz, out var c, out _) || c is null) return null;
            var start = new DateTimeOffset(from, now.Offset).AddSeconds(-1);
            if (start < now) start = now;
            return c.GetNextOccurrence(start.ToUniversalTime()) is { } o && o.LocalDateTime < to ? o : null;
        }
        reminders = reminders
            .Select(r => r.isEnabled && FirstIn(r.recurrence, r.timeZoneId) is { } o && (r.until is null || o <= r.until)
                ? r with { next = o } : r)
            .ToList();

        var shown = reminders
            .Where(r => label.Length == 0 || (r.isEnabled && r.next is { } n && n.LocalDateTime >= from && n.LocalDateTime < to))
            .OrderBy(r => r.isEnabled ? 0 : 1)
            .ThenBy(r => r.next ?? DateTimeOffset.MaxValue)
            .ToList();
        if (args.Next == true)
            shown = shown.Where(r => r.isEnabled && r.next is not null).Take(1).ToList();

        Logger.LogInformation("[CAP-SCHED-003] Listed {Count} of {Total} reminders", shown.Count, reminders.Count);

        string response;
        if (args.Next == true)
            response = shown.Count == 0
                ? "You don't have any upcoming reminders, sir."
                : $"Your next one, sir, is a reminder {ReminderFormat.About(shown[0].message)} {ReminderFormat.When(shown[0].next!.Value)}. That's {ReminderFormat.In(shown[0].next!.Value)}.";
        else if (shown.Count == 0)
            response = label.Length > 0 ? $"You're all clear {label}, sir. No reminders." : "You're all clear, sir. No reminders are set.";
        else
            response = (label.Length > 0
                           ? $"Here's what you have {label}, sir:\n"
                           : shown.Count == 1 ? "You have one reminder, sir:\n" : $"You have {shown.Count} reminders, sir:\n")
                       + string.Join("\n", shown.Select(r =>
                       {
                           var when = r.isRecurring
                               ? ReminderFormat.Repeat(r.recurrence!)
                                 + (r.until is { } u ? " " + ReminderFormat.Until(u) : "")
                                 + (r.next is { } nr && r.isEnabled ? $" (next {ReminderFormat.When(nr)})" : "")
                               : r.next is { } n1 ? ReminderFormat.When(n1) : "no time set";
                           // A timer reads as what it is ("1-minute timer"), not its "time's up" text.
                           var what = ReminderFormat.IsTimer(r.message, out var length) ? $"{length} timer" : r.message;
                           return $"• {Capital(what)}, {when}{(r.isEnabled ? "" : " (paused or finished)")}";
                       }));

        return CapabilityResult.Success(new
        {
            count = shown.Count,
            reminders = shown,
            message = response
        }, sw.Elapsed);
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ListReminders,
        Version          = SemanticVersion.V1,
        DisplayName      = "List Reminders",
        Description      = "Lists all reminders with their status and next fire times.",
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

public sealed record ListRemindersArgs
{
    public bool? IncludeDisabled { get; init; }
    public string? HandlerReference { get; init; }
    /// <summary>"today", "tomorrow" or "week" (next 7 days).</summary>
    public string? Day { get; init; }
    /// <summary>Only the next reminder due.</summary>
    public bool? Next { get; init; }
}