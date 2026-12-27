using System.Globalization;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Common;

namespace JARVIS.InteractionAndSession;

/// <summary>
/// What JARVIS says and shows when a reminder goes off: a sentence to a person
/// ("Sir, it's time to call mom.") rather than a log line ("Reminder: call mom").
/// The voice, the notification and the orb all use the same text. Built locally — nothing is sent to the AI.
/// </summary>
public static class ReminderAnnouncement
{
    public sealed record Announcement(string Title, string Text);

    /// <summary>Category of a reminder that repeats until the user says "done" (CreateReminderHandler.NagCategory).</summary>
    public const string NagCategory = "nag";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The reminder text inside a schedule's display name ("Reminder: call mom [key]" → "call mom").</summary>
    public static string MessageOf(string? displayName)
    {
        var m = ReminderFormat.Message(displayName ?? "");
        m = Regex.Replace(m, @"^to\s+", "", RegexOptions.IgnoreCase);
        return m.Trim().TrimEnd('.');
    }

    /// <param name="variant">Chooses between equivalent phrasings, so a repeating reminder does not sound canned.</param>
    public static Announcement Compose(string? displayName, DateTimeOffset scheduledTime, bool isMisfire,
        string? category, DateTimeOffset now, int variant)
    {
        var message = MessageOf(displayName);
        var at = scheduledTime.ToLocalTime();
        var time = at.ToString("h:mm tt", Inv);
        variant = Math.Abs(variant);

        // Timers ("set a timer for 5 minutes")
        if (ReminderFormat.IsTimer(message, out var length))
            return new Announcement($"Timer · {time}", isMisfire
                ? $"Sir, your {length} timer finished at {time} while I was away."
                : variant % 2 == 0 ? $"Sir, your {length} timer is up." : $"Time's up, sir. Your {length} timer has finished.");

        // Alarms
        if (ReminderFormat.IsAlarm(message))
        {
            var detail = message.StartsWith("Alarm:", StringComparison.OrdinalIgnoreCase) ? message[6..].Trim() : "";
            var text = message.Equals("Time to wake up", StringComparison.OrdinalIgnoreCase)
                ? $"{Greeting(at)}, sir. It's {time}, time to wake up."
                : detail.Length > 0
                    ? $"Sir, it's {time}. Your alarm: {Sentence(detail)}"
                    : $"Sir, it's {time}. This is your alarm.";
            if (isMisfire) text = $"Sir, I'm sorry, your {time} alarm went off while I was away.";
            return new Announcement($"Alarm · {time}", text);
        }

        var lead = ReminderFormat.LowerFirst(message);
        var verb = ReminderFormat.IsAction(message);

        if (isMisfire)
        {
            var when = WhenSaid(at, now.ToLocalTime());
            var text = verb
                ? $"Sir, I'm sorry, you missed a reminder {when} while I was away: it was time to {Sentence(lead)}"
                : $"Sir, I'm sorry, you missed a reminder {when} while I was away, about {Sentence(lead)}";
            return new Announcement($"Missed reminder · {time}", text);
        }

        if (string.Equals(category, NagCategory, StringComparison.OrdinalIgnoreCase))
        {
            var nags = verb
                ? new[]
                {
                    $"Sir, just checking in: you still need to {lead}. Say \"done\" once you have.",
                    $"A gentle nudge, sir: it's time to {lead}. Tell me \"done\" when it's taken care of.",
                    $"Sir, don't forget to {lead}. Just say \"done\" when you've done it."
                }
                : new[]
                {
                    $"Sir, just checking in about {lead}. Say \"done\" once it's handled.",
                    $"A gentle nudge, sir: {Sentence(message)} Tell me \"done\" when it's taken care of.",
                    $"Sir, still on your list: {Sentence(message)} Just say \"done\" when you've done it."
                };
            return new Announcement($"Reminder · {time}", nags[variant % nags.Length]);
        }

        var options = verb
            ? new[]
            {
                $"Sir, it's time to {Sentence(lead)}",
                $"Excuse me, sir. You asked me to remind you to {Sentence(lead)}",
                $"Sir, just a reminder to {Sentence(lead)}"
            }
            : new[]
            {
                $"Sir, you have a reminder: {Sentence(message)}",
                $"Excuse me, sir. Here's your reminder: {Sentence(message)}",
                $"Sir, a quick reminder about {Sentence(lead)}"
            };
        return new Announcement($"Reminder · {time}", options[variant % options.Length]);
    }

    private static string Sentence(string s) =>
        s.Length == 0 ? s : s.EndsWith('.') || s.EndsWith('!') || s.EndsWith('?') ? s : s + ".";

    private static string Greeting(DateTimeOffset at) =>
        at.Hour < 12 ? "Good morning" : at.Hour < 17 ? "Good afternoon" : "Good evening";

    private static string WhenSaid(DateTimeOffset at, DateTimeOffset now)
    {
        var time = at.ToString("h:mm tt", Inv);
        var days = (now.Date - at.Date).TotalDays;
        return days <= 0 ? $"at {time}"
             : days == 1 ? $"yesterday at {time}"
             : days < 7 ? $"on {at.ToString("dddd", Inv)} at {time}"
             : $"on {at.ToString("MMMM d", Inv)} at {time}";
    }
}
