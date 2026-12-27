using JARVIS.Contracts.Capabilities;

namespace JARVIS.Contracts.Workflows;

/// <summary>
/// Recognized workflow intent from natural language.
/// Output of WorkflowIntentRecognizer, input to WorkflowIntentConverter.
/// </summary>
public sealed record WorkflowIntent
{
    public required List<WorkflowStepIntent> Steps { get; init; }
    public ScheduleInfo? Schedule { get; init; }
    public required string OriginalInput { get; init; }
}

/// <summary>
/// Single step within a workflow.
/// </summary>
public sealed record WorkflowStepIntent
{
    public required string UserDescription { get; init; }
    public required CapabilityId CapabilityId { get; init; }
    public required object Arguments { get; init; }
}

/// <summary>
/// Schedule information for time-triggered workflows.
/// </summary>
public sealed record ScheduleInfo
{
    public required ScheduleType Type { get; init; }
    public TimeOnly? TimeOfDay { get; init; }
    public DayOfWeek? DayOfWeek { get; init; }
    public int? IntervalMinutes { get; init; }
}

public enum ScheduleType
{
    None,
    Daily,
    Weekly,
    Hourly,
    Interval
}
