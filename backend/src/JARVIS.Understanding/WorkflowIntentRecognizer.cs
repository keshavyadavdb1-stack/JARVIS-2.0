using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Workflows;

namespace JARVIS.Understanding;

/// <summary>
/// Phase 1 Workflow Engine: Recognizes workflow intents from natural language.
/// Parses sequential multi-step commands like "do X, then Y, then Z".
/// 
/// Patterns:
/// - Sequential: "backup files, then shut down"
/// - Scheduled: "every Friday at 5pm, backup files"
/// - Conditional: "if CPU > 80%, alert me" (Phase 2)
/// </summary>
public sealed class WorkflowIntentRecognizer
{
    // Coordination keywords that split steps
    private static readonly string[] StepSeparators =
    [
        " and then ",
        " then ",
        " after that ",
        " followed by ",
        " next ",
        ", then ",
        ", and then ",
        ", after that "
    ];

    // Schedule pattern keywords
    private static readonly Dictionary<string, SchedulePattern> ScheduleKeywords = new()
    {
        { "every day", new SchedulePattern { Type = ScheduleType.Daily } },
        { "daily", new SchedulePattern { Type = ScheduleType.Daily } },
        { "every hour", new SchedulePattern { Type = ScheduleType.Hourly } },
        { "hourly", new SchedulePattern { Type = ScheduleType.Hourly } },
        { "every week", new SchedulePattern { Type = ScheduleType.Weekly } },
        { "weekly", new SchedulePattern { Type = ScheduleType.Weekly } },
        { "every monday", new SchedulePattern { Type = ScheduleType.Weekly, DayOfWeek = DayOfWeek.Monday } },
        { "every tuesday", new SchedulePattern { Type = ScheduleType.Weekly, DayOfWeek = DayOfWeek.Tuesday } },
        { "every wednesday", new SchedulePattern { Type = ScheduleType.Weekly, DayOfWeek = DayOfWeek.Wednesday } },
        { "every thursday", new SchedulePattern { Type = ScheduleType.Weekly, DayOfWeek = DayOfWeek.Thursday } },
        { "every friday", new SchedulePattern { Type = ScheduleType.Weekly, DayOfWeek = DayOfWeek.Friday } },
        { "every saturday", new SchedulePattern { Type = ScheduleType.Weekly, DayOfWeek = DayOfWeek.Saturday } },
        { "every sunday", new SchedulePattern { Type = ScheduleType.Weekly, DayOfWeek = DayOfWeek.Sunday } }
    };

    // Time pattern: "at 5pm", "at 17:30", "at 9:00 AM"
    private static readonly Regex TimePattern = new(
        @"\bat\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm|AM|PM)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    // Interval pattern: "every 10 minutes", "every 2 hours"
    private static readonly Regex IntervalPattern = new(
        @"\bevery\s+(\d+)\s+(minute|minutes|hour|hours)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    /// <summary>
    /// Attempts to recognize a workflow intent from user input.
    /// Returns null if input doesn't look like a workflow.
    /// </summary>
    public WorkflowIntent? TryRecognize(string userInput)
    {
        if (string.IsNullOrWhiteSpace(userInput))
            return null;

        var normalized = userInput.Trim().ToLowerInvariant();

        // Check for workflow indicators:
        // 1. Multiple coordination keywords (e.g., "then", "after that")
        // 2. Schedule keywords (e.g., "every", "daily")
        
        var hasMultipleSteps = HasMultipleSteps(normalized);
        var scheduleInfo = ExtractSchedule(normalized);

        // Must have either multiple steps OR a schedule to be a workflow
        if (!hasMultipleSteps && scheduleInfo == null)
            return null;

        // Extract steps
        var steps = ExtractSteps(normalized);
        if (steps.Count == 0)
            return null;

        return new WorkflowIntent
        {
            Steps = steps,
            Schedule = scheduleInfo,
            OriginalInput = userInput
        };
    }

    private bool HasMultipleSteps(string input)
    {
        // Check if input contains step separators
        return StepSeparators.Any(sep => input.Contains(sep, StringComparison.Ordinal));
    }

    private ScheduleInfo? ExtractSchedule(string input)
    {
        // Check for schedule keywords
        foreach (var (keyword, pattern) in ScheduleKeywords)
        {
            if (input.Contains(keyword, StringComparison.Ordinal))
            {
                // Extract time if present
                var timeMatch = TimePattern.Match(input);
                TimeOnly? timeOfDay = timeMatch.Success ? ParseTime(timeMatch) : null;

                var schedule = new ScheduleInfo
                {
                    Type = pattern.Type,
                    DayOfWeek = pattern.DayOfWeek,
                    TimeOfDay = timeOfDay
                };

                return schedule;
            }
        }

        // Check for interval pattern
        var intervalMatch = IntervalPattern.Match(input);
        if (intervalMatch.Success)
        {
            var count = int.Parse(intervalMatch.Groups[1].Value);
            var unit = intervalMatch.Groups[2].Value.ToLowerInvariant();

            var intervalMinutes = unit.StartsWith("hour") ? count * 60 : count;

            return new ScheduleInfo
            {
                Type = ScheduleType.Interval,
                IntervalMinutes = intervalMinutes
            };
        }

        return null;
    }

    private TimeOnly? ParseTime(Match timeMatch)
    {
        var hourStr = timeMatch.Groups[1].Value;
        var minuteStr = timeMatch.Groups[2].Success ? timeMatch.Groups[2].Value : "0";
        var ampm = timeMatch.Groups[3].Success ? timeMatch.Groups[3].Value.ToUpperInvariant() : null;

        var hour = int.Parse(hourStr);
        var minute = int.Parse(minuteStr);

        // Convert to 24-hour format
        if (ampm == "PM" && hour < 12)
            hour += 12;
        else if (ampm == "AM" && hour == 12)
            hour = 0;

        // If no AM/PM specified and hour <= 12, assume PM for common times (5 = 5pm)
        if (ampm == null && hour <= 12 && hour >= 1)
            hour += 12;

        return new TimeOnly(hour, minute);
    }

    private List<WorkflowStepIntent> ExtractSteps(string input)
    {
        var steps = new List<WorkflowStepIntent>();

        // Split by coordination keywords
        var segments = SplitByCoordination(input);

        foreach (var segment in segments)
        {
            var step = RecognizeStep(segment);
            if (step != null)
                steps.Add(step);
        }

        return steps;
    }

    private List<string> SplitByCoordination(string input)
    {
        // Remove schedule prefix if present
        var workingInput = input;
        foreach (var (keyword, _) in ScheduleKeywords)
        {
            if (workingInput.StartsWith(keyword, StringComparison.Ordinal))
            {
                // Remove schedule keyword and everything before first comma/step
                var commaIndex = workingInput.IndexOf(',');
                if (commaIndex > 0)
                {
                    workingInput = workingInput.Substring(commaIndex + 1).Trim();
                }
                break;
            }
        }

        // Remove time pattern (e.g., "at 5pm")
        workingInput = TimePattern.Replace(workingInput, "").Trim();

        // Remove interval pattern (e.g., "every 10 minutes")
        workingInput = IntervalPattern.Replace(workingInput, "").Trim();

        // Split by separators (longest first to avoid partial matches)
        var segments = new List<string>();
        var orderedSeparators = StepSeparators.OrderByDescending(s => s.Length).ToArray();

        var remaining = workingInput;
        while (remaining.Length > 0)
        {
            var foundSeparator = false;
            
            foreach (var separator in orderedSeparators)
            {
                var index = remaining.IndexOf(separator, StringComparison.Ordinal);
                if (index > 0)
                {
                    // Found a separator
                    segments.Add(remaining.Substring(0, index).Trim());
                    remaining = remaining.Substring(index + separator.Length).Trim();
                    foundSeparator = true;
                    break;
                }
            }

            if (!foundSeparator)
            {
                // No more separators, add remaining as last segment
                segments.Add(remaining.Trim());
                break;
            }
        }

        return segments.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
    }

    private WorkflowStepIntent? RecognizeStep(string stepText)
    {
        // Use static DeterministicCommandMatcher to recognize capabilities
        var match = DeterministicCommandMatcher.Match(stepText);

        if (match == null)
            return null; // Unknown capability

        return new WorkflowStepIntent
        {
            UserDescription = stepText,
            CapabilityId = match.CapabilityId,
            Arguments = match.Entities ?? new Dictionary<string, object>()
        };
    }

    private sealed record SchedulePattern
    {
        public required ScheduleType Type { get; init; }
        public DayOfWeek? DayOfWeek { get; init; }
    }
}
