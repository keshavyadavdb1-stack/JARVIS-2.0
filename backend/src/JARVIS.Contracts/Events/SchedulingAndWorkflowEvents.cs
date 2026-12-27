namespace JARVIS.Contracts.Events;

/// <summary>
/// EVT-12 — Published by Scheduling when a due-time is reached.
/// Scheduling NEVER directly invokes a capability — publishes this event only (ADR-029).
/// Handler is responsible for its own idempotency at catch-up boundaries.
/// </summary>
public sealed record ScheduleTriggered : JarvisEventBase
{
    public required Guid ScheduleId { get; init; }
    public required DateTimeOffset ScheduledTime { get; init; }
    public required DateTimeOffset ActualFireTime { get; init; }
    public required bool IsMisfire { get; init; }
    public required string HandlerReference { get; init; }

    /// <summary>
    /// Optional display name for user-facing surfaces (e.g. the Shell's reminder
    /// notification). Additive field per Interface Spec §9 event versioning —
    /// subscribers that predate it simply ignore it.
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>Optional schedule category (e.g. "nag": repeats until the user says "done"). Additive, like DisplayName.</summary>
    public string? Category { get; init; }
}

// EVT-13 — Strictly ordered per RunId
public sealed record WorkflowRunStateChanged : JarvisEventBase
{
    public required Guid RunId { get; init; }
    public required string WorkflowDefinitionId { get; init; }
    public required string PriorStatus { get; init; }
    public required string NewStatus { get; init; }
}
