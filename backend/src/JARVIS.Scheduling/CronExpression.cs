using System;
using System.Globalization;

namespace JARVIS.Scheduling;

/// <summary>
/// PHASE 3: Enhanced cron expression parser with timezone support.
/// Wraps NCrontab with additional validation and timezone conversion.
/// 
/// Supports 5-field cron format: minute hour day month weekday
/// Examples:
///   "0 9 * * 1"      = Every Monday at 9:00 AM
///   "*/15 * * * *"   = Every 15 minutes
///   "0 0 1 1 *"      = Every January 1st at midnight
///   "30 14 * * 1-5"  = Every weekday at 2:30 PM
/// </summary>
public sealed class CronExpression
{
    private readonly NCrontab.CrontabSchedule _schedule;
    private readonly TimeZoneInfo _timeZone;

    public string Expression { get; }
    public TimeZoneInfo TimeZone { get; }

    private CronExpression(string expression, TimeZoneInfo timeZone)
    {
        Expression = expression;
        TimeZone = timeZone;
        
        // Validate and parse cron expression
        _schedule = NCrontab.CrontabSchedule.Parse(expression);
        _timeZone = timeZone;
    }

    /// <summary>
    /// Parse a cron expression with timezone support.
    /// </summary>
    /// <param name="expression">5-field cron expression</param>
    /// <param name="timeZoneId">IANA timezone ID (e.g., "America/New_York", "UTC")</param>
    /// <returns>Parsed cron expression</returns>
    /// <exception cref="FormatException">Invalid cron expression</exception>
    /// <exception cref="TimeZoneNotFoundException">Invalid timezone ID</exception>
    public static CronExpression Parse(string expression, string timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(expression))
            throw new ArgumentException("Cron expression cannot be empty", nameof(expression));

        if (string.IsNullOrWhiteSpace(timeZoneId))
            throw new ArgumentException("TimeZone ID cannot be empty", nameof(timeZoneId));

        // Convert IANA timezone to TimeZoneInfo
        // Windows uses different IDs, so we need to handle both
        TimeZoneInfo tz;
        try
        {
            tz = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            // Try common IANA to Windows mappings
            tz = timeZoneId switch
            {
                "America/New_York" => TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"),
                "America/Chicago" => TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time"),
                "America/Denver" => TimeZoneInfo.FindSystemTimeZoneById("Mountain Standard Time"),
                "America/Los_Angeles" => TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"),
                "Europe/London" => TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time"),
                "Europe/Paris" => TimeZoneInfo.FindSystemTimeZoneById("Romance Standard Time"),
                "Asia/Tokyo" => TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time"),
                "Australia/Sydney" => TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time"),
                _ => throw new TimeZoneNotFoundException($"Timezone '{timeZoneId}' not found. Use Windows timezone IDs or common IANA names.")
            };
        }

        return new CronExpression(expression, tz);
    }

    /// <summary>
    /// Parse a cron expression with UTC timezone.
    /// </summary>
    public static CronExpression ParseUtc(string expression)
    {
        return Parse(expression, "UTC");
    }

    /// <summary>
    /// Calculate the next occurrence after the given time in UTC.
    /// Handles DST transitions gracefully:
    ///   - Spring forward: invalid local times (skipped hour) are advanced past.
    ///   - Fall back:      ambiguous local times (repeated hour) use the first (pre-DST) offset.
    /// </summary>
    /// <param name="fromUtc">Starting point in UTC</param>
    /// <returns>Next occurrence in UTC, or null if no future occurrence</returns>
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset fromUtc)
    {
        // Convert from UTC to target timezone
        var fromLocal = TimeZoneInfo.ConvertTime(fromUtc, _timeZone);

        // Get next occurrence in target timezone (DateTime, unspecified kind)
        var nextLocal = _schedule.GetNextOccurrence(fromLocal.DateTime);

        // Guard: if the resulting local time falls inside a DST spring-forward gap
        // (an invalid time that doesn't exist), advance it by one minute until valid.
        const int maxRetries = 90; // at most 90 minutes of forward-stepping
        int retries = 0;
        while (_timeZone.IsInvalidTime(nextLocal) && retries++ < maxRetries)
            nextLocal = nextLocal.AddMinutes(1);

        // Convert back to UTC.
        // For ambiguous times (fall-back), ConvertTimeToUtc picks the first occurrence
        // (standard-time offset) which gives consistent, non-duplicate firing.
        try
        {
            var nextUtc = TimeZoneInfo.ConvertTimeToUtc(nextLocal, _timeZone);
            return new DateTimeOffset(nextUtc, TimeSpan.Zero);
        }
        catch (ArgumentException)
        {
            // Should not reach here after the IsInvalidTime loop, but be defensive.
            return null;
        }
    }

    /// <summary>
    /// Calculate all occurrences within a time range.
    /// </summary>
    /// <param name="fromUtc">Start of range (UTC)</param>
    /// <param name="toUtc">End of range (UTC)</param>
    /// <param name="maxOccurrences">Maximum occurrences to return (safety limit)</param>
    /// <returns>List of occurrences in UTC</returns>
    public IReadOnlyList<DateTimeOffset> GetOccurrences(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        int maxOccurrences = 1000)
    {
        if (fromUtc >= toUtc)
            return Array.Empty<DateTimeOffset>();

        var result = new List<DateTimeOffset>();
        var current = fromUtc;

        for (int i = 0; i < maxOccurrences; i++)
        {
            var next = GetNextOccurrence(current);
            if (next is null || next >= toUtc)
                break;

            result.Add(next.Value);
            current = next.Value.AddSeconds(1); // Move past this occurrence
        }

        return result;
    }

    /// <summary>
    /// Validate if the cron expression is valid.
    /// </summary>
    public static bool TryParse(string expression, string timeZoneId, out CronExpression? result, out string? error)
    {
        try
        {
            result = Parse(expression, timeZoneId);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            result = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Get a human-readable description of the cron expression.
    /// </summary>
    public string GetDescription()
    {
        // Simple description for common patterns
        return Expression switch
        {
            "* * * * *" => "Every minute",
            "0 * * * *" => "Every hour",
            "0 0 * * *" => "Daily at midnight",
            "0 9 * * *" => "Daily at 9:00 AM",
            "0 0 * * 0" => "Every Sunday at midnight",
            "0 0 * * 1" => "Every Monday at midnight",
            "0 0 1 * *" => "First day of every month at midnight",
            "0 0 1 1 *" => "Every January 1st at midnight",
            _ => $"Cron: {Expression}"
        };
    }

    public override string ToString() => $"{GetDescription()} ({TimeZone.Id})";
}
