using JARVIS.Scheduling;
using Xunit;

namespace JARVIS.Integration.Tests;

/// <summary>
/// Integration tests: DST (Daylight Saving Time) transition edge cases.
/// Tests real timezone behaviour without needing a live runtime.
/// </summary>
public class DstTransitionTests
{
    private static readonly TimeZoneInfo EasternTz =
        TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    // ─── Spring Forward (US): March 9, 2025 ──────────────────────────────────
    // At 2:00 AM clocks jump to 3:00 AM — 2 AM does NOT exist on that day.

    [Fact]
    public void SpringForward_ScheduleAt2AM_SkipsNonExistentHour()
    {
        var cron  = CronExpression.Parse("0 2 * * *", "America/New_York");
        var start = new DateTimeOffset(2025, 3, 8, 0, 0, 0, TimeSpan.Zero);

        var occurrences = cron.GetOccurrences(start, start.AddDays(3));

        // 2:00 AM on March 9 cannot exist in Eastern time — must not appear
        var bad = occurrences.Where(o =>
        {
            var local = TimeZoneInfo.ConvertTime(o, EasternTz);
            return local.Day == 9 && local.Hour == 2;
        });
        Assert.Empty(bad);
    }

    [Fact]
    public void SpringForward_ScheduleAt3AM_FiresOnTransitionDay()
    {
        var cron  = CronExpression.Parse("0 3 * * *", "America/New_York");
        var start = new DateTimeOffset(2025, 3, 8, 0, 0, 0, TimeSpan.Zero);

        var occurrences = cron.GetOccurrences(start, start.AddDays(2));

        // 3 AM on March 9 must fire (first valid moment after spring-forward)
        Assert.Contains(occurrences, o =>
        {
            var local = TimeZoneInfo.ConvertTime(o, EasternTz);
            return local.Day == 9 && local.Hour == 3;
        });
    }

    // ─── Fall Back (US): November 2, 2025 ────────────────────────────────────
    // At 2:00 AM EDT clocks fall back to 1:00 AM EST — that clock hour repeats.

    [Fact]
    public void FallBack_ScheduleAt2AM_FiresExactlyOnce()
    {
        var cron  = CronExpression.Parse("0 2 * * *", "America/New_York");
        var start = new DateTimeOffset(2025, 11, 1, 0, 0, 0, TimeSpan.Zero);

        var occurrences = cron.GetOccurrences(start, start.AddDays(2));

        var nov2At2Am = occurrences.Where(o =>
        {
            var local = TimeZoneInfo.ConvertTime(o, EasternTz);
            return local.Day == 2 && local.Hour == 2;
        }).ToList();

        Assert.Single(nov2At2Am);
    }

    // ─── Cross-timezone ordering ──────────────────────────────────────────────

    [Fact]
    public void CrossTimezone_TokyoNineAM_IsBeforeNewYorkNineAM_InUtc()
    {
        // Tokyo UTC+9: 9 AM = 00:00 UTC.  New York EST UTC-5: 9 AM = 14:00 UTC.
        // Starting from Jan 6 midnight UTC ensures both timezones' Jan 7 fires are captured.
        var tokyoCron = CronExpression.Parse("0 9 * * *", "Asia/Tokyo");
        var nyCron    = CronExpression.Parse("0 9 * * *", "America/New_York");

        var start     = new DateTimeOffset(2025, 1, 6, 0, 0, 0, TimeSpan.Zero);

        var tokyoNext = tokyoCron.GetNextOccurrence(start);
        var nyNext    = nyCron.GetNextOccurrence(start);

        Assert.NotNull(tokyoNext);
        Assert.NotNull(nyNext);
        // Tokyo 9 AM Jan 7 = Jan 7 00:00 UTC; NY 9 AM Jan 6 = Jan 6 14:00 UTC
        // Both are after the start, but within the same calendar day pair
        // — key assertion: Tokyo's UTC timestamp < NY's on the same calendar day
        // We compare Jan 7 Tokyo vs Jan 7 NY:
        var tokyoJan7 = tokyoCron.GetOccurrences(
            new DateTimeOffset(2025, 1, 6, 23, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2025, 1, 8, 0, 0, 0, TimeSpan.Zero)).First();
        var nyJan7 = nyCron.GetOccurrences(
            new DateTimeOffset(2025, 1, 6, 23, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2025, 1, 8, 0, 0, 0, TimeSpan.Zero)).First();

        Assert.True(tokyoJan7 < nyJan7,
            $"Tokyo 9 AM Jan 7 ({tokyoJan7}) should precede NY 9 AM Jan 7 ({nyJan7}) in UTC");
    }

    // ─── High-frequency generation ────────────────────────────────────────────

    [Fact]
    public void Every15Minutes_OneFullDay_Returns96Occurrences()
    {
        var cron  = CronExpression.ParseUtc("*/15 * * * *");
        // Start at 00:01 so the 00:00 slot isn't on the boundary edge.
        // GetOccurrences is exclusive of fromUtc, so starting at 23:45 +1 sec
        // gives all 96 slots: 00:00, 00:15 … 23:45.
        var start = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(-1);

        var occurrences = cron.GetOccurrences(start, start.AddHours(24));

        // 24 h × 4 per hour = 96
        Assert.Equal(96, occurrences.Count);
    }

    [Fact]
    public void Occurrences_AreStrictlyAscending_AcrossUkDstBoundary()
    {
        // UK clocks spring forward March 30, 2025
        var cron  = CronExpression.Parse("0 */2 * * *", "Europe/London");
        var start = new DateTimeOffset(2025, 3, 29, 0, 0, 0, TimeSpan.Zero);

        var occurrences = cron.GetOccurrences(start, start.AddDays(3));

        Assert.NotEmpty(occurrences);
        for (int i = 1; i < occurrences.Count; i++)
        {
            Assert.True(occurrences[i] > occurrences[i - 1],
                $"Occurrence {i} ({occurrences[i]}) is not strictly after {i - 1} ({occurrences[i - 1]})");
        }
    }
}
