using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-SCHED-002 — CancelSchedule. Compensation for CreateReminder.</summary>
public sealed class CancelScheduleHandler : CapabilityHandlerBase<CancelScheduleArgs>
{
    private readonly IScheduleManagement _scheduler;
    private readonly IRecentScheduleFires? _recent;

    /// <summary>"done" / "stop reminding me" refer to a reminder that went off within this time.</summary>
    internal static readonly TimeSpan RecentFireWindow = TimeSpan.FromMinutes(30);

    public CancelScheduleHandler(IScheduleManagement scheduler, ILogger<CancelScheduleHandler> logger,
        IRecentScheduleFires? recent = null)
        : base(logger)
    {
        _scheduler = scheduler;
        _recent = recent;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(CancelScheduleArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (args.ScopeUnclear == true || args.NameFilter is not null &&
            (string.IsNullOrWhiteSpace(args.NameFilter) ||
             args.ScheduleId?.Trim().ToLowerInvariant() is not ("all" or "all reminders" or "all alarms" or "all timers")))
            return CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                "Which reminders, alarms, or timers should I cancel? Please give their exact names.");

        // "done" / "I did it" (Dismiss) and a bare "stop reminding me" (Recent): the reminder that just went off.
        if (args.Dismiss == true || args.Recent == true)
        {
            var last = _recent?.LastFired;
            if (last is not null && last.HandlerReference == "notification:reminder"
                && DateTimeOffset.UtcNow - last.FiredAt <= RecentFireWindow)
            {
                var name = ReminderFormat.Message(last.DisplayName);
                var def = await _scheduler.GetAsync(last.ScheduleId, ct);   // null: a one-off that has finished
                var isNag = def?.Category == CreateReminderHandler.NagCategory;
                if (def is not null && (isNag || args.Recent == true))
                {
                    await _scheduler.CancelAsync(last.ScheduleId, ct);
                    return CapabilityResult.Success(new
                    {
                        scheduleId = last.ScheduleId,
                        cancelled = true,
                        message = isNag ? $"Well done, sir. I'll stop reminding you {ReminderFormat.About(name)}."
                                        : $"Okay, sir. I'll stop reminding you {ReminderFormat.About(name)}."
                    }, sw.Elapsed);
                }
                // A one-off is already finished; a normal repeating reminder stays (it was only this time).
                var nextText = def?.Trigger.Recurrence is not null
                    && (await _scheduler.ListAsync("notification:reminder", false, ct)).FirstOrDefault(s => s.Id == last.ScheduleId)?.NextFireTime is { } nx
                    ? $" I'll remind you again {ReminderFormat.When(nx)}." : "";
                var doneText = ReminderFormat.IsAction(name) ? $"Great, sir. Glad that's done." : $"Got it, sir.";
                return CapabilityResult.Success(new
                {
                    scheduleId = last.ScheduleId,
                    cancelled = false,
                    message = doneText + nextText
                }, sw.Elapsed);
            }
            if (args.Dismiss == true)
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    "No reminder has gone off recently, sir, so there's nothing to mark as done.");
            // Bare "stop reminding me" with nothing recent: the usual rules (only one active → that one).
        }

        // "cancel all reminders" / "cancel all alarms"
        var all = args.ScheduleId?.Trim().ToLowerInvariant();
        if (all is "all" or "all reminders" or "all alarms" or "all timers")
        {
            var active = (await _scheduler.ListAsync("notification:reminder", includeDisabled: false, ct))
                .Where(s =>
                {
                    var name = ReminderFormat.Message(s.DisplayName);
                    return all switch
                    {
                        "all alarms" => ReminderFormat.IsAlarm(name),
                        "all timers" => ReminderFormat.IsTimer(name, out _),
                        "all reminders" => !ReminderFormat.IsAlarm(name) && !ReminderFormat.IsTimer(name, out _),
                        _ => true
                    };
                })
                .Where(s => args.NameFilter is null || System.Text.RegularExpressions.Regex.IsMatch(
                    ReminderFormat.Message(s.DisplayName),
                    @"(?<![\p{L}\p{N}])" + System.Text.RegularExpressions.Regex.Escape(args.NameFilter.Trim()) + @"(?![\p{L}\p{N}])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                .ToList();
            if (args.NameFilter is not null && active.Count == 0)
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"No active entries match '{args.NameFilter}'.");
            var cancelledIds = new List<Guid>();
            foreach (var s in active)
                if (await _scheduler.CancelAsync(s.Id, ct))
                    cancelledIds.Add(s.Id);
            sw.Stop();
            if (cancelledIds.Count != active.Count)
                return cancelledIds.Count == 0
                    ? CapabilityResult.Failure(CapabilityFailureCause.Unknown, "The matching entries could not be cancelled.", sw.Elapsed)
                    : CapabilityResult.PartialSuccess($"Cancelled {cancelledIds.Count} of {active.Count} matching entries.", sw.Elapsed);
            var what = all == "all alarms" ? "alarm" : all == "all timers" ? "timer" : "reminder";
            return CapabilityResult.Success(new
            {
                cancelled = active.Count,
                scheduleIds = active.Select(s => s.Id).ToList(),
                message = args.NameFilter is not null ? $"Cancelled {active.Count} matching entries for '{args.NameFilter}'."
                        : active.Count == 0 ? $"You don't have any {what}s set, sir."
                        : active.Count == 1 ? $"Done, sir. I've cancelled your only {what}{(what == "reminder" ? " " + ReminderFormat.About(ReminderFormat.Message(active[0].DisplayName)) : "")}."
                        : $"Done, sir. I've cancelled all {active.Count} of your {what}s."
            }, sw.Elapsed);
        }

        var (id, refError) = await ScheduleReference.ResolveAsync(_scheduler, args.ScheduleId, "notification:reminder", ct, strictCategory: true);
        if (refError is not null)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, refError);

        var existing = await _scheduler.GetAsync(id, ct);
        var cancelled = await _scheduler.CancelAsync(id, ct);
        sw.Stop();

        // CancelAsync reports true even for unknown ids: existence decides the outcome.
        if (existing is null || !cancelled)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                "That reminder isn't active any more, sir.", sw.Elapsed);

        return CapabilityResult.Success(new
        {
            scheduleId = id,
            cancelled = true,
            message = CancelledText(ReminderFormat.Message(existing.DisplayName))
        }, sw.Elapsed);
    }

    private static string CancelledText(string message) =>
        ReminderFormat.IsTimer(message, out var length) ? $"Okay, sir. I've cancelled your {length} timer."
        : ReminderFormat.IsAlarm(message) ? "Done, sir. I've cancelled your alarm."
        : $"Done, sir. I've cancelled your reminder {ReminderFormat.About(message)}.";

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CancelSchedule,
        Version = SemanticVersion.V1,
        DisplayName = "Cancel Schedule",
        Description = "Cancels a previously created reminder or schedule.",
        CategoryCode = "SCHED",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "SCHED.Write",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record CancelScheduleArgs
{
    public string? NameFilter { get; init; }
    public bool? ScopeUnclear { get; init; }
    /// <summary>Schedule GUID, a name fragment ("stretch"), or empty when only one is active.</summary>
    [System.ComponentModel.Description("reminder id, or words from its name, e.g. \"stretch\"")]
    public string? ScheduleId { get; init; }
    /// <summary>"done" / "I did it": acknowledges the reminder that just went off (stops a nag).</summary>
    public bool? Dismiss { get; init; }
    /// <summary>Bare "stop reminding me": stops the reminder that just went off, if any.</summary>
    public bool? Recent { get; init; }
}
