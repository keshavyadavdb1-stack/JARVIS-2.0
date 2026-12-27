namespace JARVIS.Contracts.Events;

// EVT-01
public sealed record SessionOpened : JarvisEventBase
{
    public required Guid SessionId { get; init; }
    public required string Modality { get; init; }
}

// EVT-02 — Must be delivered after all TurnFinalized events for the session
public sealed record SessionClosed : JarvisEventBase
{
    public required Guid SessionId { get; init; }
    public required string CloseReason { get; init; }
    public required TimeSpan Duration { get; init; }
}

// LOW-7: Session archive events
public sealed record SessionArchived : JarvisEventBase
{
    public required Guid SessionId { get; init; }
    public required TimeSpan Age { get; init; }
}

public sealed record SessionExpired : JarvisEventBase
{
    public required Guid SessionId { get; init; }
    public required TimeSpan Age { get; init; }
}

// EVT-03 — Strictly ordered per turn correlation ID
public sealed record TurnStateChanged : JarvisEventBase
{
    public required string PriorState { get; init; }
    public required string NewState { get; init; }
}

// EVT-04 — Immediate, not batched
public sealed record TurnCancellationRequested : JarvisEventBase
{
    public required string Source { get; init; }  // "user" | "barge-in" | "system"
}
