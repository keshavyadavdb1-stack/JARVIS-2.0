using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Parses natural language time expressions into absolute DateTimeOffset values.
/// Used by the DeterministicCommandMatcher to extract reminder fire times.
///
/// Supports:
///   Relative:  "in 30 minutes", "in 2 hours", "in an hour", "in 3 days"
///   Time-of-day: "at 3pm", "at 9:30am", "at 14:00", "at noon", "at midnight"
///   Day-relative: "tomorrow", "tomorrow at 9am", "next Monday", "next week"
///   Combined: "in 30 mins", "after 2 hours", "2 hours from now"
///   Recurring: "every day", "daily", "every Monday", "weekly", "monthly", "weekdays", "weekends"
///
/// Returns null if the input cannot be parsed — callers fall back to asking the AI.
/// All returned times are in UTC.
/// </summary>
public static class NaturalLanguageTimeParser
{
    // — Relative delay patterns —

    private static readonly Regex _relativeSeconds = new(
        @"\b(?:in\s+|after\s+)?(\d+(?:\.\d+)?)\s*s(?:ec(?:ond)?s?)?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _relativeMinutes = new(
        @"\b(?:in\s+|after\s+)?(\d+(?:\.\d+)?)\s*(?:min(?:ute)?s?|mins?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _relativeHours = new(
        @"\b(?:in\s+|after\s+)?(\d+(?:\.\d+)?)\s*h(?:ours?|rs?)?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _relativeDays = new(
        @"\b(?:in\s+|after\s+)?(\d+)\s*days?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _relativeWeeks = new(
        @"\b(?:in\s+|after\s+)?(\d+)\s*weeks?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _relativeMonths = new(
        @"\b(?:in\s+|after\s+)?(\d+)\s*months?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _relativeYears = new(
        @"\b(?:in\s+|after\s+)?(\d+)\s*years?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _anHour = new(
        @"\b(?:in\s+an?\s+hour|an?\s+hour\s+from\s+now)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _halfHour = new(
        @"\b(?:in\s+half\s+an?\s+hour|30\s+(?:min(?:ute)?s?|mins?))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Compound: "1 hour and 30 minutes", "2 hours 15 minutes"
    private static readonly Regex _compoundHourMin = new(
        @"\b(?:in\s+)?(\d+)\s*h(?:ours?|rs?)\s+(?:and\s+)?(\d+)\s*(?:min(?:ute)?s?|mins?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // — Absolute time patterns —

    private static readonly Regex _clockTime = new(
        @"\bat\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _clock24 = new(
        @"\bat\s+(\d{2}):(\d{2})\b(?!\s*(?:am|pm|a\.m\.|p\.m\.))",  // "at 11:30 pm" is 12h, not 24h
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // — Day-relative patterns —

    private static readonly Regex _tomorrow = new(
        @"\btomorrow\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _nextWeekday = new(
        @"\bnext\s+(monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _nextWeek = new(
        @"\bnext\s+week\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // — Recurring patterns —

    private static readonly Regex _everyDay = new(
        @"\b(?:every\s+day|daily|each\s+day)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _everyWeekday = new(
        @"\b(?:every\s+weekday|weekdays|mon(?:day)?\s*(?:to|-)\s*fri(?:day)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _everyWeekend = new(
        @"\b(?:every\s+weekend|weekends|sat(?:urday)?\s*(?:and|&)\s*sun(?:day)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _weekly = new(
        @"\b(?:weekly|every\s+week)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _monthly = new(
        @"\b(?:monthly|every\s+month)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex _everySpecificDay = new(
        @"\bevery\s+(monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Attempt to parse a time expression from the input text.
    /// Returns the resolved UTC DateTimeOffset, or null if unrecognized.
    /// </summary>
    public static DateTimeOffset? TryParse(string text, DateTimeOffset? relativeTo = null)
    {
        // Local time: clock times ("at 7 am", "tomorrow at 9") are the user's wall clock.
        // Relative offsets are unaffected; the result carries the local offset, so it
        // is still an exact instant.
        var now = relativeTo ?? DateTimeOffset.Now;
        var lower = text.ToLowerInvariant();

        // — Named times —
        if (lower.Contains("noon"))
            return ApplyTimeToday(now, 12, 0);

        if (lower.Contains("midnight"))
            return ApplyTimeToday(now, 0, 0).AddDays(1); // next midnight

        if (lower.Contains("end of day") || lower.Contains("eod"))
            return ApplyTimeToday(now, 17, 0);

        // — Relative: an hour / half an hour —
        if (_anHour.IsMatch(lower))
            return now.AddHours(1);

        if (_halfHour.IsMatch(lower))
            return now.AddMinutes(30);

        // — Relative: compound "X hours and Y minutes" —
        var mCompound = _compoundHourMin.Match(lower);
        if (mCompound.Success &&
            int.TryParse(mCompound.Groups[1].Value, out var cHrs) &&
            int.TryParse(mCompound.Groups[2].Value, out var cMins))
            return now.AddHours(cHrs).AddMinutes(cMins);

        // — Relative: N seconds —
        var mSec = _relativeSeconds.Match(lower);
        if (mSec.Success && double.TryParse(mSec.Groups[1].Value, out var secs))
            return now.AddSeconds(secs);

        // — Relative: N minutes —
        var mMin = _relativeMinutes.Match(lower);
        if (mMin.Success && double.TryParse(mMin.Groups[1].Value, out var mins))
        {
            var t = now.AddMinutes(mins);
            return TryApplyClockTime(lower, t) ?? t;
        }

        // — Relative: N hours —
        var mHour = _relativeHours.Match(lower);
        if (mHour.Success && double.TryParse(mHour.Groups[1].Value, out var hrs))
        {
            var t = now.AddHours(hrs);
            return TryApplyClockTime(lower, t) ?? t;
        }

        // — Relative: N days —
        var mDay = _relativeDays.Match(lower);
        if (mDay.Success && int.TryParse(mDay.Groups[1].Value, out var days))
        {
            var t = now.AddDays(days);
            return TryApplyClockTime(lower, t) ?? t;
        }

        // — Relative: N weeks —
        var mWeek = _relativeWeeks.Match(lower);
        if (mWeek.Success && int.TryParse(mWeek.Groups[1].Value, out var weeks))
        {
            var t = now.AddDays(weeks * 7);
            return TryApplyClockTime(lower, t) ?? t;
        }

        // — Relative: N months —
        var mMonth = _relativeMonths.Match(lower);
        if (mMonth.Success && int.TryParse(mMonth.Groups[1].Value, out var months))
        {
            var t = now.AddMonths(months);
            return TryApplyClockTime(lower, t) ?? t;
        }

        // — Relative: N years —
        var mYear = _relativeYears.Match(lower);
        if (mYear.Success && int.TryParse(mYear.Groups[1].Value, out var years))
        {
            var t = now.AddYears(years);
            return TryApplyClockTime(lower, t) ?? t;
        }

        // — Day-relative: tomorrow —
        if (_tomorrow.IsMatch(lower))
        {
            var tomorrow = now.AddDays(1);
            return TryApplyClockTime(lower, tomorrow)
                   ?? ApplyTimeToday(tomorrow, 9, 0);  // default 9am if no time given
        }

        // — Day-relative: next weekday —
        var mWeekday = _nextWeekday.Match(lower);
        if (mWeekday.Success)
        {
            var targetDay = ParseDayOfWeek(mWeekday.Groups[1].Value);
            var nextOccurrence = GetNextWeekday(now, targetDay);
            return TryApplyClockTime(lower, nextOccurrence)
                   ?? ApplyTimeToday(nextOccurrence, 9, 0);
        }

        // — Next week —
        if (_nextWeek.IsMatch(lower))
        {
            var nextMonday = GetNextWeekday(now, DayOfWeek.Monday);
            return TryApplyClockTime(lower, nextMonday)
                   ?? ApplyTimeToday(nextMonday, 9, 0);
        }

        // — Next month —
        if (lower.Contains("next month"))
        {
            var t = now.AddMonths(1);
            return TryApplyClockTime(lower, t) ?? ApplyTimeToday(t, 9, 0);
        }

        // — Next year —
        if (lower.Contains("next year"))
        {
            var t = now.AddYears(1);
            return TryApplyClockTime(lower, t) ?? ApplyTimeToday(t, 9, 0);
        }

        // — Absolute clock time only (today or tomorrow if already past) —
        var clockOnly = TryApplyClockTime(lower, now);
        if (clockOnly.HasValue)
        {
            // If the time is in the past today, roll to tomorrow
            return clockOnly.Value <= now ? clockOnly.Value.AddDays(1) : clockOnly.Value;
        }

        return null;
    }

    /// <summary>
    /// Parse and extract a reminder fire time plus the clean message text.
    /// Returns (fireAt, cleanMessage, recurrenceType, recurrenceCron) where cleanMessage has time phrases stripped.
    /// </summary>
    public static (DateTimeOffset? FireAt, string CleanMessage, string? RecurrenceType, string? RecurrenceCron) ExtractReminderTime(
        string rawText, DateTimeOffset? relativeTo = null)
    {
        // "set a reminder for 5 pm" = "at 5 pm" (it fell back to "in 10 minutes" with the message
        // "for 5 pm"). Only before a clock time: "for 5 minutes" / "for the meeting" are unchanged.
        rawText = Regex.Replace(rawText,
            @"\bfor\s+(?=\d{1,2}(?::\d{2})?\s*(?:am|pm|a\.m\.|p\.m\.)(?!\w)|\d{1,2}:\d{2}\b)", "at ",
            RegexOptions.IgnoreCase);
        var fireAt  = TryParse(rawText, relativeTo);
        var lower = rawText.ToLowerInvariant();

        // Check for recurring patterns
        string? recurrenceType = null;
        string? recurrenceCron = null;

        if (_everyDay.IsMatch(lower))
        {
            recurrenceType = "daily";
            recurrenceCron = "0 9 * * *";
        }
        else if (_everyWeekday.IsMatch(lower))
        {
            recurrenceType = "weekdays";
            recurrenceCron = "0 9 * * 1-5";
        }
        else if (_everyWeekend.IsMatch(lower))
        {
            recurrenceType = "weekends";
            recurrenceCron = "0 9 * * 0,6";
        }
        else if (_weekly.IsMatch(lower))
        {
            recurrenceType = "weekly";
            recurrenceCron = "0 9 * * 1";
        }
        else if (_monthly.IsMatch(lower))
        {
            recurrenceType = "monthly";
            recurrenceCron = "0 9 1 * *";
        }
        else
        {
            var mSpecificDay = _everySpecificDay.Match(lower);
            if (mSpecificDay.Success)
            {
                var day = mSpecificDay.Groups[1].Value;
                var dayOfWeek = ParseDayOfWeek(day);
                recurrenceType = "weekly"; // Use weekly preset but with specific day
                recurrenceCron = "0 9 * * " + (int)dayOfWeek;
            }
        }

        var message = StripTimePhrase(rawText, recurrenceType is not null);
        return (fireAt, message, recurrenceType, recurrenceCron);
    }

    // — Private helpers —

    private static DateTimeOffset? TryApplyClockTime(string lower, DateTimeOffset baseDate)
    {
        // 24h format: "at 14:30"
        var m24 = _clock24.Match(lower);
        if (m24.Success &&
            int.TryParse(m24.Groups[1].Value, out var h24) &&
            int.TryParse(m24.Groups[2].Value, out var m24m))
            return ApplyTimeToday(baseDate, h24, m24m);

        // 12h format: "at 3pm", "at 9:30am"
        var mClock = _clockTime.Match(lower);
        if (!mClock.Success) return null;

        int hour   = int.Parse(mClock.Groups[1].Value);
        int minute = mClock.Groups[2].Success ? int.Parse(mClock.Groups[2].Value) : 0;
        string ampm = mClock.Groups[3].Value.ToLower();

        if (ampm == "pm" && hour < 12)  hour += 12;
        if (ampm == "am" && hour == 12) hour  = 0;
        // No am/pm: assume pm if hour <= 8 (9am ambiguous but 3 → 3pm is more natural)
        if (ampm == "" && hour > 0 && hour <= 8) hour += 12;

        return ApplyTimeToday(baseDate, hour, minute);
    }

    private static DateTimeOffset ApplyTimeToday(DateTimeOffset baseDate, int hour, int minute) =>
        new(baseDate.Year, baseDate.Month, baseDate.Day, hour, minute, 0, baseDate.Offset);

    private static DateTimeOffset GetNextWeekday(DateTimeOffset from, DayOfWeek target)
    {
        int daysUntil = ((int)target - (int)from.DayOfWeek + 7) % 7;
        if (daysUntil == 0) daysUntil = 7;
        return from.AddDays(daysUntil);
    }

    private static DayOfWeek ParseDayOfWeek(string name) => name.ToLower() switch
    {
        "monday"    => DayOfWeek.Monday,
        "tuesday"   => DayOfWeek.Tuesday,
        "wednesday" => DayOfWeek.Wednesday,
        "thursday"  => DayOfWeek.Thursday,
        "friday"    => DayOfWeek.Friday,
        "saturday"  => DayOfWeek.Saturday,
        "sunday"    => DayOfWeek.Sunday,
        _ => DayOfWeek.Monday
    };

    private static readonly Regex[] _timePhrases =
    [
        // Compound: "1 hour and 30 minutes" — must be before individual hour/minute patterns
        new(@"\bin\s+\d+\s*h(?:ours?|rs?)\s+(?:and\s+)?\d+\s*(?:min(?:ute)?s?|mins?)\b", RegexOptions.IgnoreCase),
        // Relative: seconds, minutes, hours, days, weeks, months, years
        new(@"\bin\s+\d+(?:\.\d+)?\s*(?:sec(?:ond)?s?|secs?)\b",           RegexOptions.IgnoreCase),
        new(@"\bin\s+\d+(?:\.\d+)?\s*(?:min(?:ute)?s?|mins?)\b",           RegexOptions.IgnoreCase),
        new(@"\bin\s+\d+(?:\.\d+)?\s*h(?:ours?|rs?)?\b",                   RegexOptions.IgnoreCase),
        new(@"\bin\s+\d+\s*days?\b",                                        RegexOptions.IgnoreCase),
        new(@"\bin\s+\d+\s*weeks?\b",                                       RegexOptions.IgnoreCase),
        new(@"\bin\s+\d+\s*months?\b",                                      RegexOptions.IgnoreCase),
        new(@"\bin\s+\d+\s*years?\b",                                       RegexOptions.IgnoreCase),
        new(@"\bafter\s+\d+(?:\.\d+)?\s*(?:sec(?:ond)?s?|min(?:ute)?s?|hours?|days?|weeks?|months?|years?)\b", RegexOptions.IgnoreCase),
        new(@"\bat\s+\d{1,2}(?::\d{2})?\s*(?:am|pm)?\b",                   RegexOptions.IgnoreCase),
        new(@"\btomorrow(?:\s+at\s+\d{1,2}(?::\d{2})?\s*(?:am|pm)?)?\b",   RegexOptions.IgnoreCase),
        new(@"\bnext\s+(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday|week|month|year)\b", RegexOptions.IgnoreCase),
        new(@"\b(?:noon|midnight|end\s+of\s+day|eod)\b",                    RegexOptions.IgnoreCase),
        new(@"\ban?\s+hour\b",                                              RegexOptions.IgnoreCase),
        new(@"\bhalf\s+an?\s+hour\b",                                       RegexOptions.IgnoreCase),
    ];

    private static readonly Regex[] _recurrencePhrases =
    [
        new(@"\b(?:every\s+day|daily|each\s+day)\b",                RegexOptions.IgnoreCase),
        new(@"\b(?:every\s+weekday|weekdays|mon(?:day)?\s*(?:to|-)\s*fri(?:day)?)\b", RegexOptions.IgnoreCase),
        new(@"\b(?:every\s+weekend|weekends|sat(?:urday)?\s*(?:and|&)\s*sun(?:day)?)\b", RegexOptions.IgnoreCase),
        new(@"\b(?:weekly|every\s+week)\b",                         RegexOptions.IgnoreCase),
        new(@"\b(?:monthly|every\s+month)\b",                       RegexOptions.IgnoreCase),
        new(@"\bevery\s+(monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b", RegexOptions.IgnoreCase),
    ];

    private static string StripTimePhrase(string text, bool stripRecurrence = false)
    {
        // Remove leading "remind me", "set a reminder", etc.
        var clean = Regex.Replace(text,
            @"^(?:remind\s+me\s+(?:to\s+)?|set\s+(?:a\s+)?reminder\s+(?:to\s+)?|remind\s+me\s+)",
            string.Empty, RegexOptions.IgnoreCase).Trim();

        // Remove time phrases
        foreach (var pattern in _timePhrases)
            clean = pattern.Replace(clean, string.Empty);

        // Remove recurrence phrases if requested
        if (stripRecurrence)
        {
            foreach (var pattern in _recurrencePhrases)
                clean = pattern.Replace(clean, string.Empty);
        }

        // Clean up residual prepositions
        clean = Regex.Replace(clean, @"\s+(?:to|that|about|for|on|and)\s*$", string.Empty,
            RegexOptions.IgnoreCase);
        // "remind me at 5 pm to call mom" left "to call mom".
        clean = Regex.Replace(clean.Trim(), @"^(?:to|that|about)\s+", string.Empty, RegexOptions.IgnoreCase);

        return Regex.Replace(clean, @"\s{2,}", " ").Trim();
    }
}