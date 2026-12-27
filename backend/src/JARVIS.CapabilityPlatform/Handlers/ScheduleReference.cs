using System.Globalization;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Resolves how a user refers to a schedule to its id. Users (and the AI classifier)
/// say "the stretch reminder", "my alarm", "the 5 pm one" or "it", not a GUID. Accepts, in order:
/// a GUID; a clock time ("5 pm", "17:30") matched against next fire times; a name fragment matched
/// against display names; or a generic reference ("the reminder", "it", empty) when exactly one
/// schedule is a candidate. "alarm" narrows the candidates to alarms.
/// Ambiguity is an error — never a guess.
/// </summary>
internal static class ScheduleReference
{
    private static readonly Regex Filler = new(
        @"\b(the|my|a|an|this|that|it|reminder|reminders|schedule|alarm|alarms|timer|timers|one|for|about|to|called|named)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Clock = new(
        @"^(?:at\s+)?(?<h>\d{1,2})(?::(?<m>[0-5]\d))?\s*(?<ap>am|pm|a\.m\.|p\.m\.)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The error when there is no reminder at all to choose from.</summary>
    internal const string NoReminders = "You don't have any reminders right now, sir.";

    /// <summary>A generic "the reminder" / "it" means the reminder set within this time, if any.</summary>
    internal static readonly TimeSpan JustSetWindow = TimeSpan.FromMinutes(10);

    /// <param name="includeDisabled">Also paused / finished reminders (to resume one).</param>
    public static async Task<(Guid Id, string? Error)> ResolveAsync(
        IScheduleManagement scheduler, string? reference, string? handlerReference, CancellationToken ct,
        bool includeDisabled = false, bool strictCategory = false)
    {
        if (Guid.TryParse(reference?.Trim(), out var direct))
            return (direct, null);

        var schedules = (await scheduler.ListAsync(handlerReference, includeDisabled, ct)).ToList();
        if (includeDisabled)
        {
            // A one-off that already went off is finished, not paused: it cannot be resumed.
            var now = DateTimeOffset.UtcNow;
            schedules = schedules
                .Where(s => s.IsEnabled || s.Trigger.Recurrence is not null || s.NextFireTime > now)
                .OrderBy(s => s.IsEnabled)   // prefer the paused one when resuming
                .ToList();
        }
        if (schedules.Count == 0)
            return (Guid.Empty, NoReminders);

        if (Regex.IsMatch(reference ?? "", @"\balarms?\b", RegexOptions.IgnoreCase))
        {
            var alarms = schedules.Where(s => ReminderFormat.IsAlarm(ReminderFormat.Message(s.DisplayName))).ToList();
            if (strictCategory || alarms.Count > 0) schedules = alarms;
        }
        if (Regex.IsMatch(reference ?? "", @"\btimers?\b", RegexOptions.IgnoreCase))
        {
            var timers = schedules.Where(s => ReminderFormat.IsTimer(ReminderFormat.Message(s.DisplayName), out _)).ToList();
            if (strictCategory || timers.Count > 0) schedules = timers;
        }

        if (schedules.Count == 0) return (Guid.Empty, "No active entry matches that schedule type.");

        var fragment = Regex.Replace(Filler.Replace(reference ?? "", " "), @"\s+", " ").Trim();
        if (fragment.Length == 0)
        {
            if (schedules.Count == 1) return (schedules[0].Id, null);
            // "move that reminder to 6" right after setting one: the one just set.
            var justSet = schedules.Where(s => DateTimeOffset.UtcNow - s.CreatedAt <= JustSetWindow)
                .OrderByDescending(s => s.CreatedAt).FirstOrDefault();
            return justSet is not null
                ? (justSet.Id, null)
                : (Guid.Empty, $"Which one, sir? You have {Names(schedules)}.");
        }

        // "the 5 pm reminder": the one due at that time.
        var clock = Clock.Match(fragment);
        if (clock.Success)
        {
            var h = int.Parse(clock.Groups["h"].Value, CultureInfo.InvariantCulture);
            int? minute = clock.Groups["m"].Success ? int.Parse(clock.Groups["m"].Value, CultureInfo.InvariantCulture) : null;
            if (clock.Groups["ap"].Success)
                h = h % 12 + (clock.Groups["ap"].Value.StartsWith("p", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
            var atTime = schedules.Where(s => s.NextFireTime is { } n
                && (n.ToLocalTime().Hour == h || (!clock.Groups["ap"].Success && n.ToLocalTime().Hour == h + 12))
                && (minute is null || n.ToLocalTime().Minute == minute)).ToList();
            if (atTime.Count == 1) return (atTime[0].Id, null);
            if (atTime.Count > 1) return (Guid.Empty, $"You have a few reminders at that time, sir: {Names(atTime)}. Which one did you mean?");
        }

        var matches = schedules
            .Where(s => s.DisplayName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0)
        {
            // Every word present, in any order ("stretch reminder" vs "Reminder: stretch now").
            var words = fragment.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            matches = schedules
                .Where(s => words.All(w => s.DisplayName.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
        if (matches.Count > 1 && includeDisabled)
        {
            // Resuming: an exact name may exist both paused and finished; the paused one wins.
            var paused = matches.Where(s => !s.IsEnabled && s.NextFireTime is not null).ToList();
            if (paused.Count == 1) return (paused[0].Id, null);
        }

        return matches.Count switch
        {
            1 => (matches[0].Id, null),
            0 => (Guid.Empty, $"I couldn't find a reminder about \"{fragment}\", sir."),
            _ => (Guid.Empty, $"A few reminders match \"{fragment}\", sir: {Names(matches)}. Which one did you mean?")
        };
    }

    private static string Names(IEnumerable<ScheduleInfo> schedules) =>
        JoinOr(schedules.Take(6).Select(s => $"\"{ReminderFormat.Message(s.DisplayName)}\"").ToList());

    private static string JoinOr(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Join("", items) : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];
}
