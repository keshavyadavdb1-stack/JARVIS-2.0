using JARVIS.Understanding;

namespace JARVIS.Contracts.Tests;

/// <summary>
/// Unit tests for NaturalLanguageTimeParser — pure static logic, no dependencies.
/// </summary>
public sealed class NaturalLanguageTimeParserTests
{
    private readonly DateTimeOffset _now = new(2026, 8, 22, 10, 0, 0, TimeSpan.Zero); // Saturday 10:00 UTC

    // ── Relative minutes ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("remind me in 30 minutes",   30)]
    [InlineData("remind me in 5 mins",        5)]
    [InlineData("set reminder in 15 minutes", 15)]
    [InlineData("alert me in 90 minutes",     90)]
    public void RelativeMinutes_ParsedCorrectly(string input, double expectedMinutes)
    {
        var result = NaturalLanguageTimeParser.TryParse(input, _now);

        Assert.NotNull(result);
        var delta = result.Value - _now;
        Assert.InRange(delta.TotalMinutes, expectedMinutes - 0.1, expectedMinutes + 0.1);
    }

    // ── Relative hours ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("in 2 hours",         2.0)]
    [InlineData("in 1 hour",          1.0)]
    [InlineData("after 3 hours",      3.0)]
    [InlineData("in an hour",         1.0)]
    [InlineData("in half an hour",    0.5)]
    public void RelativeHours_ParsedCorrectly(string input, double expectedHours)
    {
        var result = NaturalLanguageTimeParser.TryParse(input, _now);

        Assert.NotNull(result);
        var delta = result.Value - _now;
        Assert.InRange(delta.TotalHours, expectedHours - 0.01, expectedHours + 0.01);
    }

    // ── Absolute clock times ──────────────────────────────────────────────────

    [Theory]
    [InlineData("at 3pm",   15, 0)]
    [InlineData("at 9am",    9, 0)]
    [InlineData("at 12pm",  12, 0)]
    [InlineData("at 9:30am", 9, 30)]
    [InlineData("at noon",  12, 0)]
    public void AbsoluteTime_ParsedCorrectly(string input, int expectedHour, int expectedMinute)
    {
        var result = NaturalLanguageTimeParser.TryParse(input, _now);

        Assert.NotNull(result);
        // If the time is in the past, it rolls to tomorrow
        var expected = new DateTimeOffset(_now.Year, _now.Month, _now.Day,
            expectedHour, expectedMinute, 0, _now.Offset);
        if (expected <= _now) expected = expected.AddDays(1);

        Assert.Equal(expected.Hour,   result.Value.Hour);
        Assert.Equal(expected.Minute, result.Value.Minute);
    }

    // ── Day-relative ──────────────────────────────────────────────────────────

    [Fact]
    public void Tomorrow_ReturnsNextDay()
    {
        var result = NaturalLanguageTimeParser.TryParse("tomorrow", _now);

        Assert.NotNull(result);
        Assert.Equal(_now.AddDays(1).Day, result.Value.Day);
    }

    [Fact]
    public void TomorrowAt9am_ReturnsCorrectDateTime()
    {
        var result = NaturalLanguageTimeParser.TryParse("tomorrow at 9am", _now);

        Assert.NotNull(result);
        Assert.Equal(_now.AddDays(1).Day, result.Value.Day);
        Assert.Equal(9, result.Value.Hour);
        Assert.Equal(0, result.Value.Minute);
    }

    [Fact]
    public void NextMonday_ReturnsFollowingMonday()
    {
        var result = NaturalLanguageTimeParser.TryParse("next monday", _now);

        Assert.NotNull(result);
        Assert.Equal(DayOfWeek.Monday, result.Value.DayOfWeek);
        Assert.True(result.Value > _now);
    }

    [Fact]
    public void NextFriday_ReturnsFollowingFriday()
    {
        var result = NaturalLanguageTimeParser.TryParse("next friday at 2pm", _now);

        Assert.NotNull(result);
        Assert.Equal(DayOfWeek.Friday, result.Value.DayOfWeek);
        Assert.Equal(14, result.Value.Hour);
    }

    // ── Reminder message extraction ───────────────────────────────────────────

    [Fact]
    public void ExtractReminderTime_StripsPreamble_LeavesMessage()
    {
        var (fireAt, message, _, _) =
            NaturalLanguageTimeParser.ExtractReminderTime("remind me to call John in 30 minutes");

        Assert.NotNull(fireAt);
        Assert.Contains("call John", message);
        Assert.DoesNotContain("remind me", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExtractReminderTime_StripTimePhrase_LeavesCleanMessage()
    {
        var (_, message, _, _) =
            NaturalLanguageTimeParser.ExtractReminderTime("set a reminder to take medication at 8pm");

        Assert.DoesNotContain("set a reminder", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("medication", message);
    }

    // ── Unrecognized → null ───────────────────────────────────────────────────

    [Theory]
    [InlineData("open notepad")]
    [InlineData("what is the weather")]
    [InlineData("hello there")]
    public void Unrecognized_ReturnsNull(string input)
    {
        var result = NaturalLanguageTimeParser.TryParse(input, _now);
        Assert.Null(result);
    }

    // ── Midnight rolls to next day ────────────────────────────────────────────

    [Fact]
    public void Midnight_RollsToNextDay()
    {
        var result = NaturalLanguageTimeParser.TryParse("at midnight", _now);

        Assert.NotNull(result);
        Assert.Equal(0,  result.Value.Hour);
        Assert.Equal(0,  result.Value.Minute);
        Assert.Equal(_now.AddDays(1).Day, result.Value.Day); // always tomorrow
    }
}
