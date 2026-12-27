using System.Globalization;
using System.Text.RegularExpressions;

namespace JARVIS.Contracts.Common;

/// <summary>
/// How reminders are put into words for the user: local clock times and plain-language repeats, never ISO
/// strings or cron. Shared by the reminder capabilities (replies), the reminder announcement (when one goes
/// off) and the Shell's reminder list, so all three say the same thing.
/// </summary>
public static class ReminderFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ── The reminder's text ──────────────────────────────────────────────────

    /// <summary>"Reminder: call mom [key]" → "call mom".</summary>
    public static string Message(string displayName)
    {
        var m = displayName.StartsWith("Reminder: ", StringComparison.OrdinalIgnoreCase) ? displayName["Reminder: ".Length..] : displayName;
        var bracket = m.LastIndexOf('[');
        if (bracket > 0 && m.EndsWith(']')) m = m[..bracket];
        return m.Trim();
    }

    /// <summary>An alarm is a reminder whose message starts with "Alarm" or says it is time to wake up.</summary>
    public static bool IsAlarm(string message) =>
        message.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase) || message.Equals("Time to wake up", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex TimerMessage = new(@"^Your (?<len>.+?) timer is up$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A timer ("set a timer for 5 minutes") is stored as the reminder "Your 5-minute timer is up".</summary>
    public static bool IsTimer(string message, out string length)
    {
        var m = TimerMessage.Match(message.Trim());
        length = m.Success ? m.Groups["len"].Value : "";
        return m.Success;
    }

    // First words after which "remind you to …" reads naturally; anything else is "remind you about …".
    private static readonly HashSet<string> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "call", "phone", "ring", "text", "message", "email", "mail", "send", "reply", "write", "read", "check", "review",
        "take", "drink", "eat", "cook", "make", "prepare", "buy", "order", "pay", "book", "renew", "cancel", "submit",
        "finish", "start", "stop", "go", "leave", "come", "get", "pick", "drop", "bring", "return", "collect", "visit",
        "meet", "join", "attend", "watch", "listen", "study", "learn", "practice", "practise", "exercise", "stretch",
        "walk", "run", "jog", "meditate", "sleep", "rest", "wake", "water", "feed", "clean", "wash", "charge", "plug",
        "turn", "switch", "open", "close", "lock", "unlock", "backup", "back", "save", "update", "install", "print",
        "sign", "file", "fill", "post", "upload", "download", "share", "plan", "schedule", "wish", "thank", "ask",
        "tell", "remind", "log", "record", "note", "do", "put", "move", "shift", "clear", "tidy", "fix", "repair",
        "pack", "unpack", "prep", "stand", "sit", "breathe", "blink", "look", "see", "find", "help", "give",
        "transfer", "deposit", "withdraw", "apply", "complete", "follow", "contact", "confirm", "pray", "rinse",
        "brush", "shower", "bathe", "shave", "dress", "iron", "fold", "empty", "throw", "recycle", "sweep", "vacuum",
        "mop", "dust", "refill", "top", "unplug", "lower", "raise", "increase", "reduce", "measure", "weigh", "count",
        "submit", "prepare", "rehearse", "revise", "memorize", "memorise", "pick", "grab", "fetch", "deliver", "ship"
    };

    /// <summary>Does the reminder read as something to do ("call mom") rather than a thing ("the dentist")?</summary>
    public static bool IsAction(string message)
    {
        var first = Regex.Match(message.Trim(), @"^[A-Za-z'-]+").Value;
        return first.Length > 0 && Verbs.Contains(first);
    }

    /// <summary>"call mom" → "to call mom"; "the dentist appointment" → "about the dentist appointment".</summary>
    public static string About(string message)
    {
        var m = LowerFirst(Regex.Replace(message.Trim(), @"^to\s+", "", RegexOptions.IgnoreCase));
        return IsAction(m) ? "to " + m : "about " + m;
    }

    /// <summary>"Call Mom" → "call Mom"; leaves acronyms ("NASA …") and single letters alone.</summary>
    public static string LowerFirst(string s) =>
        s.Length > 1 && char.IsUpper(s[0]) && char.IsLower(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;

    // ── When ─────────────────────────────────────────────────────────────────

    /// <summary>"today at 5:00 PM", "tomorrow at 9:00 AM", "on Friday at 3:00 PM", "on Friday, December 25 at 10:00 AM".</summary>
    public static string When(DateTimeOffset at, DateTimeOffset? now = null)
    {
        var n = (now ?? DateTimeOffset.Now).ToLocalTime();
        var l = at.ToLocalTime();
        var days = (l.Date - n.Date).TotalDays;
        var day = days == 0 ? "today"
                : days == 1 ? "tomorrow"
                : days == -1 ? "yesterday"
                : days > 1 && days < 7 ? "on " + l.ToString("dddd", Inv)
                : "on " + l.ToString("dddd, MMMM d", Inv) + (l.Year != n.Year ? ", " + l.Year.ToString(Inv) : "");
        return $"{day} at {l.ToString("h:mm tt", Inv)}";
    }

    /// <summary>"until today at 6:00 PM", "until Friday at 5:00 PM"; a whole day reads "until the end of Friday".</summary>
    public static string Until(DateTimeOffset at, DateTimeOffset? now = null)
    {
        var l = at.ToLocalTime();
        var when = When(at, now);
        var day = when[..when.LastIndexOf(" at ", StringComparison.Ordinal)];
        if (day.StartsWith("on ", StringComparison.Ordinal)) day = day[3..];
        return l.Hour == 23 && l.Minute == 59
            ? $"until the end of {day}"
            : $"until {(when.StartsWith("on ", StringComparison.Ordinal) ? when[3..] : when)}";
    }

    /// <summary>"in 20 minutes", "in 2 hours 5 minutes", "in 3 days".</summary>
    public static string In(DateTimeOffset at, DateTimeOffset? now = null)
    {
        var d = at - (now ?? DateTimeOffset.UtcNow);
        // Rounded to the minute: "in 1 minute" set a moment ago is 59.9 seconds away, not "less than a minute".
        var minutes = (int)Math.Round(d.TotalMinutes);
        if (minutes < 1) return "in less than a minute";
        if (minutes < 60) return $"in {Plural(minutes, "minute")}";
        if (minutes < 24 * 60)
            return minutes % 60 == 0 ? $"in {Plural(minutes / 60, "hour")}" : $"in {Plural(minutes / 60, "hour")} {Plural(minutes % 60, "minute")}";
        // "tomorrow at 9:00 AM. That's in about a day" rather than "in 1 day" (25 hours away).
        if (minutes < 36 * 60) return "in about a day";
        return $"in {Plural((int)Math.Round(d.TotalDays), "day")}";
    }

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";

    private static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    /// <summary>"every day at 8:00 AM", "every weekday at 9:30 AM", "every Monday and Wednesday at 7:00 AM", "every 30 minutes".</summary>
    public static string Repeat(string cron)
    {
        var f = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 5) return "on a repeating schedule";
        if (cron == "* * * * *") return "every minute";
        var everyMin = Regex.Match(cron, @"^\*/(\d+) \* \* \* \*$");
        if (everyMin.Success) return $"every {everyMin.Groups[1].Value} minutes";
        if (Regex.IsMatch(cron, @"^\d+ \* \* \* \*$")) return "every hour";
        var everyHour = Regex.Match(cron, @"^\d+ \*/(\d+) \* \* \*$");
        if (everyHour.Success) return $"every {everyHour.Groups[1].Value} hours";
        if (!int.TryParse(f[0], out var mi) || !int.TryParse(f[1], out var h)) return "on a repeating schedule";
        var time = DateTime.Today.AddHours(h).AddMinutes(mi).ToString("h:mm tt", Inv);
        if (f[2] != "*" && f[3] == "*" && f[4] == "*" && int.TryParse(f[2], out var dom))
            return $"every month on the {dom}{Suffix(dom)} at {time}";
        if (f[2] != "*" || f[3] != "*") return $"on a repeating schedule at {time}";
        return f[4] switch
        {
            "*" => $"every day at {time}",
            "1-5" => $"every weekday at {time}",
            "0,6" or "6,0" => $"every weekend at {time}",
            _ when Regex.IsMatch(f[4], @"^[0-6](,[0-6])*$") =>
                $"every {Join(f[4].Split(',').Select(d => DayNames[int.Parse(d, Inv)]).ToList())} at {time}",
            _ => $"on a repeating schedule at {time}"
        };
    }

    private static string Join(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    private static string Suffix(int n) =>
        n % 100 is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
}
