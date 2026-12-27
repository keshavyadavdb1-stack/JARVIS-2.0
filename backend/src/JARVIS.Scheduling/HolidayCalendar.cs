using System.Text.Json;
using System.Text.Json.Serialization;

namespace JARVIS.Scheduling;

/// <summary>
/// PHASE 3: Holiday calendar for schedule skipping.
/// Allows schedules to skip execution on specified holidays.
/// 
/// Calendars can be:
/// - Predefined (US, UK, EU holidays)
/// - User-defined (company-specific holidays, personal days)
/// - Combined (multiple calendars merged)
/// </summary>
public sealed class HolidayCalendar
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("country")]
    public string? Country { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("holidays")]
    public required IReadOnlyList<Holiday> Holidays { get; init; }

    [JsonPropertyName("yearRange")]
    public YearRange? YearRange { get; init; }

    /// <summary>
    /// Check if a given date is a holiday.
    /// </summary>
    public bool IsHoliday(DateTimeOffset date)
    {
        var dateOnly = DateOnly.FromDateTime(date.Date);
        return Holidays.Any(h => h.Matches(dateOnly, date.Year));
    }

    /// <summary>
    /// Get the next non-holiday date after the given date.
    /// </summary>
    public DateTimeOffset GetNextWorkday(DateTimeOffset date)
    {
        var current = date.AddDays(1);
        int safeguard = 0;
        
        // Max 365 iterations to prevent infinite loop
        while (IsHoliday(current) && safeguard++ < 365)
        {
            current = current.AddDays(1);
        }

        return current;
    }

    /// <summary>
    /// Combine multiple calendars into one.
    /// </summary>
    public static HolidayCalendar Combine(string name, params HolidayCalendar[] calendars)
    {
        var allHolidays = calendars.SelectMany(c => c.Holidays).Distinct().ToList();
        return new HolidayCalendar
        {
            Name = name,
            Description = $"Combined calendar: {string.Join(", ", calendars.Select(c => c.Name))}",
            Holidays = allHolidays
        };
    }

    /// <summary>
    /// Load calendar from JSON file.
    /// </summary>
    public static HolidayCalendar LoadFromFile(string filePath)
    {
        var json = File.ReadAllText(filePath);
        return JsonSerializer.Deserialize<HolidayCalendar>(json)
            ?? throw new InvalidDataException($"Invalid holiday calendar file: {filePath}");
    }

    /// <summary>
    /// Create an empty calendar (no holidays).
    /// </summary>
    public static HolidayCalendar Empty { get; } = new HolidayCalendar
    {
        Name = "Empty",
        Description = "No holidays",
        Holidays = Array.Empty<Holiday>()
    };
}

/// <summary>
/// Represents a single holiday entry.
/// Can be fixed date (e.g., December 25) or floating (e.g., "first Monday of September").
/// </summary>
public sealed record Holiday
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("month")]
    public int? Month { get; init; }

    [JsonPropertyName("day")]
    public int? Day { get; init; }

    [JsonPropertyName("type")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public HolidayType Type { get; init; } = HolidayType.Fixed;

    [JsonPropertyName("observance")]
    public string? Observance { get; init; }

    /// <summary>
    /// Check if this holiday matches the given date.
    /// </summary>
    public bool Matches(DateOnly date, int year)
    {
        if (Type == HolidayType.Fixed && Month.HasValue && Day.HasValue)
        {
            return date.Month == Month.Value && date.Day == Day.Value;
        }

        if (Type == HolidayType.Floating && !string.IsNullOrEmpty(Observance))
        {
            // Parse observance like "first Monday of September"
            var computed = ComputeFloatingHoliday(Observance, year);
            return computed.HasValue && date == computed.Value;
        }

        return false;
    }

    private static DateOnly? ComputeFloatingHoliday(string observance, int year)
    {
        // Simple parser for common patterns:
        // "first Monday of September"
        // "last Thursday of November"
        // "third Friday of January"
        
        var parts = observance.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4)
            return null;

        var ordinal = parts[0]; // first, second, third, fourth, last
        var dayOfWeek = parts[1]; // monday, tuesday, etc.
        var month = parts[3]; // january, february, etc.

        var monthNum = month switch
        {
            "january" => 1, "february" => 2, "march" => 3, "april" => 4,
            "may" => 5, "june" => 6, "july" => 7, "august" => 8,
            "september" => 9, "october" => 10, "november" => 11, "december" => 12,
            _ => 0
        };

        if (monthNum == 0)
            return null;

        var targetDayOfWeek = dayOfWeek switch
        {
            "sunday" => DayOfWeek.Sunday,
            "monday" => DayOfWeek.Monday,
            "tuesday" => DayOfWeek.Tuesday,
            "wednesday" => DayOfWeek.Wednesday,
            "thursday" => DayOfWeek.Thursday,
            "friday" => DayOfWeek.Friday,
            "saturday" => DayOfWeek.Saturday,
            _ => (DayOfWeek?)null
        };

        if (!targetDayOfWeek.HasValue)
            return null;

        // Find all occurrences of target day of week in the month
        var firstDay = new DateOnly(year, monthNum, 1);
        var occurrences = new List<DateOnly>();

        for (int day = 1; day <= DateTime.DaysInMonth(year, monthNum); day++)
        {
            var date = new DateOnly(year, monthNum, day);
            if (date.DayOfWeek == targetDayOfWeek.Value)
                occurrences.Add(date);
        }

        if (occurrences.Count == 0)
            return null;

        return ordinal switch
        {
            "first" => occurrences[0],
            "second" => occurrences.Count > 1 ? occurrences[1] : null,
            "third" => occurrences.Count > 2 ? occurrences[2] : null,
            "fourth" => occurrences.Count > 3 ? occurrences[3] : null,
            "last" => occurrences[^1],
            _ => null
        };
    }

    public override string ToString() => Name;
}

public enum HolidayType
{
    /// <summary>Fixed date every year (e.g., December 25).</summary>
    Fixed,

    /// <summary>Floating date based on rules (e.g., first Monday of September).</summary>
    Floating
}

public sealed record YearRange(int StartYear, int EndYear)
{
    public bool IsValid(int year) => year >= StartYear && year <= EndYear;
}
