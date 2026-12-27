using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-IS-01 — ISessionManager
/// Create / resume / close a conversation session.
/// Interface Spec §2.2.
/// </summary>
public interface ISessionManager
{
    Task<SessionHandle> CreateSessionAsync(InputModality modality, CancellationToken ct = default);
    Task<SessionHandle> ResumeSessionAsync(Guid priorSessionId, CancellationToken ct = default);
    Task CloseSessionAsync(Guid sessionId, SessionCloseReason reason, CancellationToken ct = default);
    SessionState? GetSessionState(Guid sessionId);
}

/// <summary>
/// IFC-IS-02 — ITurnLifecycle
/// Drives the turn state machine for one user input.
/// States: Received → Understood → Routed → ... → Presented → Archived
/// Interface Spec §2.2, State Machine §6.1.
/// </summary>
public interface ITurnLifecycle
{
    /// <summary>
    /// Submit a normalized interaction and receive streamed state updates + final outcome.
    /// A session may only have one in-flight turn at a time; a second call returns TurnInProgress.
    /// The ingress entry point decides whether the turn is attended (a human is present to approve
    /// actions); turn data itself can never assert attendance (A12 / AUD-015).
    /// </summary>
    IAsyncEnumerable<TurnStateUpdate> ExecuteTurnAsync(
        TurnInput input,
        TurnIngress ingress,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// IFC-IS-03 — ITurnCancellation
/// Cooperative cancellation of an in-flight turn.
/// Signals all downstream modules within ≤200ms (voice interruption budget).
/// </summary>
public interface ITurnCancellation
{
    Task RequestCancellationAsync(CorrelationId turnCorrelationId, CancellationSource source);
}

// --- Supporting types ---

public sealed record SessionHandle(Guid SessionId, InputModality Modality, DateTimeOffset CreatedAt);

public enum InputModality { Text, Voice, System, Scheduled }

/// <summary>
/// Where a turn entered the system. Attendance (a human present to approve actions) is derived
/// from this ingress identity inside the turn lifecycle — never from the TurnInput payload,
/// which untrusted code can construct freely.
/// </summary>
public enum TurnIngress { TrustedInteractive, Programmatic }

public enum SessionCloseReason { UserInitiated, Timeout, CrashRecovery }

public sealed record SessionState(Guid SessionId, bool IsActive, CorrelationId? ActiveTurnCorrelationId);

public sealed record TurnInput
{
    public required Guid SessionId { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required string Text { get; init; }
    public required InputModality Modality { get; init; }
    public required DateTimeOffset SubmittedAt { get; init; }
}

public sealed record TurnStateUpdate
{
    public required CorrelationId CorrelationId { get; init; }
    public required TurnState State { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public string? AssistantTextFragment { get; init; }  // streaming tokens
    public string? StatusMessage { get; init; }
    public TurnOutcome? FinalOutcome { get; init; }
}

/// <summary>Turn state machine states. Interface Spec §6.1.</summary>
public enum TurnState
{
    Received,
    Understood,
    Routed,
    ContextGathering,
    PlanProposed,
    Validated,
    Authorized,
    Executing,
    Composing,
    Clarifying,
    Presented,
    Archived,

    // Terminal error/control states
    Denied,
    Failed,
    Cancelled,
    Stalled,
    PartialSuccess,
    Unsupported,
    Indeterminate
}

public sealed class TurnOutcome
{
    public required TurnOutcomeKind Kind { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public string? AssistantText { get; init; }
    public string? DenialReason { get; init; }
    public string? FailureCause { get; init; }
    public TurnCompletion Completion { get; init; }
    public IReadOnlyList<SegmentOutcome>? Segments { get; init; }

    public static string ResolveResponseText(string? streamedText, TurnOutcome? outcome, bool cancelled = false)
    {
        if (!string.IsNullOrWhiteSpace(streamedText)) return streamedText;
        if (!string.IsNullOrWhiteSpace(outcome?.AssistantText)) return outcome.AssistantText;
        return outcome?.Kind switch
        {
            TurnOutcomeKind.Success => "The turn finished without a response.",
            TurnOutcomeKind.Clarify => "I need more detail before I can continue.",
            TurnOutcomeKind.Denied => "The request was denied.",
            TurnOutcomeKind.Failed => "I couldn't complete the request.",
            TurnOutcomeKind.Cancelled => "The request was canceled.",
            TurnOutcomeKind.PartialSuccess => "Only part of the request completed.",
            TurnOutcomeKind.Unsupported => "This request isn't supported.",
            TurnOutcomeKind.Indeterminate => "I couldn't confirm the outcome.",
            _ => cancelled ? "The request was canceled." : "I didn't receive a final result."
        };
    }
}

public enum TurnOutcomeKind { Success, Clarify, Denied, Failed, Cancelled, PartialSuccess, Unsupported, Indeterminate }

public enum TurnCompletion { None, Conversation, CapabilityCompleted }

public enum CancellationSource { UserExplicit, BargIn, System }
