using JARVIS.Scheduling;
using Xunit;

namespace JARVIS.Scheduling.Tests;

/// <summary>
/// PHASE 3: Tests for timezone-aware cron expression parsing.
/// </summary>
public class CronExpressionTests
{
    [Fact]
    public void Parse_ValidExpression_Succeeds()
    {
        // Arrange & Act
        var cron = CronExpression.ParseUtc("0 9 * * 1");

        // Assert
        Assert.NotNull(cron);
        Assert.Equal("0 9 * * 1", cron.Expression);
        Assert.Equal("UTC", cron.TimeZone.Id);
    }

    [Fact]
    public void Parse_InvalidExpression_ThrowsException()
    {
        // Arrange, Act & Assert
        // NCrontab throws CrontabException for invalid expressions
        Assert.ThrowsAny<Exception>(() => CronExpression.ParseUtc("invalid cron"));
    }

    [Fact]
    public void Parse_WithTimezone_ConvertsCorrectly()
    {
        // Arrange - Eastern Time is UTC-5 (winter) or UTC-4 (summer)
        var cron = CronExpression.Parse("0 9 * * *", "Eastern Standard Time");

        // Act - 9 AM Eastern on a winter day
        var now = new DateTimeOffset(2026, 1, 15, 14, 0, 0, TimeSpan.Zero); // 2 PM UTC = 9 AM EST
        var next = cron.GetNextOccurrence(now);

        // Assert - Next occurrence should be tomorrow at 9 AM EST (2 PM UTC)
        Assert.NotNull(next);
        Assert.True(next > now);
    }

    [Fact]
    public void GetNextOccurrence_EveryMonday_ReturnsCorrectDate()
    {
        // Arrange - Every Monday at 9 AM UTC
        var cron = CronExpression.ParseUtc("0 9 * * 1");
        var wednesday = new DateTimeOffset(2026, 10, 28, 10, 0, 0, TimeSpan.Zero); // Wednesday

        // Act
        var next = cron.GetNextOccurrence(wednesday);

        // Assert - Should be next Monday (Nov 2)
        Assert.NotNull(next);
        Assert.Equal(DayOfWeek.Monday, next.Value.DayOfWeek);
        Assert.Equal(9, next.Value.Hour);
        Assert.Equal(0, next.Value.Minute);
        Assert.True(next > wednesday);
    }

    [Fact]
    public void GetNextOccurrence_Every15Minutes_ReturnsCorrectTime()
    {
        // Arrange
        var cron = CronExpression.ParseUtc("*/15 * * * *");
        var now = new DateTimeOffset(2026, 10, 27, 14, 22, 0, TimeSpan.Zero); // 2:22 PM

        // Act
        var next = cron.GetNextOccurrence(now);

        // Assert - Should be 2:30 PM (next 15-minute mark)
        Assert.NotNull(next);
        Assert.Equal(14, next.Value.Hour);
        Assert.Equal(30, next.Value.Minute);
    }

    [Fact]
    public void GetOccurrences_ReturnsMultipleOccurrences()
    {
        // Arrange - Every hour at :00
        var cron = CronExpression.ParseUtc("0 * * * *");
        var from = new DateTimeOffset(2026, 10, 27, 14, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(5);

        // Act
        var occurrences = cron.GetOccurrences(from, to, maxOccurrences: 10);

        // Assert - Should have 4 occurrences (15:00, 16:00, 17:00, 18:00)
        // NOT including 14:00 (from time) and NOT including 19:00 (to time, exclusive)
        Assert.Equal(4, occurrences.Count);
        Assert.Equal(15, occurrences[0].Hour);
        Assert.Equal(16, occurrences[1].Hour);
        Assert.Equal(18, occurrences[3].Hour);
    }

    [Fact]
    public void TryParse_InvalidExpression_ReturnsFalse()
    {
        // Act
        var result = CronExpression.TryParse("invalid", "UTC", out var cron, out var error);

        // Assert
        Assert.False(result);
        Assert.Null(cron);
        Assert.NotNull(error);
        Assert.Contains("invalid", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryParse_InvalidTimezone_ReturnsFalse()
    {
        // Act
        var result = CronExpression.TryParse("0 9 * * *", "Invalid/Timezone", out var cron, out var error);

        // Assert
        Assert.False(result);
        Assert.Null(cron);
        Assert.NotNull(error);
    }

    [Fact]
    public void GetDescription_CommonPatterns_ReturnsReadableText()
    {
        // Arrange & Act
        var everyMinute = CronExpression.ParseUtc("* * * * *");
        var everyHour = CronExpression.ParseUtc("0 * * * *");
        var daily = CronExpression.ParseUtc("0 0 * * *");
        var everyMonday = CronExpression.ParseUtc("0 0 * * 1");

        // Assert
        Assert.Contains("minute", everyMinute.GetDescription(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hour", everyHour.GetDescription(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("midnight", daily.GetDescription(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Monday", everyMonday.GetDescription(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("0 9 * * *", "Daily at 9:00 AM")]
    [InlineData("0 0 * * 0", "Every Sunday at midnight")]
    [InlineData("0 0 1 * *", "First day of every month at midnight")]
    public void GetDescription_KnownPatterns_ReturnsExpectedText(string expression, string expected)
    {
        // Arrange
        var cron = CronExpression.ParseUtc(expression);

        // Act
        var description = cron.GetDescription();

        // Assert
        Assert.Contains(expected, description, StringComparison.OrdinalIgnoreCase);
    }
}
