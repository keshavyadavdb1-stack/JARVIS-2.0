namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// A single turn in a conversation between the user and JARVIS.
/// </summary>
/// <param name="Id">Unique identifier (UUID).</param>
/// <param name="SessionId">Session this turn belongs to.</param>
/// <param name="Role">Speaker: "user" or "assistant".</param>
/// <param name="Content">The text content of the turn.</param>
/// <param name="Timestamp">ISO-8601 UTC timestamp of when the turn was recorded.</param>
/// <param name="TurnIndex">Zero-based ordered position within the session.</param>
public sealed record ConversationTurn(
    string Id,
    string SessionId,
    string Role,
    string Content,
    string Timestamp,
    int    TurnIndex);

/// <summary>
/// IFC-CM-01 — IConversationHistory
/// Persistent, session-scoped store for individual conversation turns.
/// Implementations must be safe for concurrent reads; all writes go through
/// the database write lock (ADR-024).
/// </summary>
public interface IConversationHistory
{
    /// <summary>
    /// Appends a new turn to the session's history.
    /// The turn index is computed atomically as MAX(turn_index)+1 for the session.
    /// </summary>
    Task AddTurnAsync(
        string sessionId,
        string role,
        string content,
        CancellationToken ct = default);

    Task AddLinkedTurnAsync(string sessionId, string role, string content, Guid memoryRecordId,
        CancellationToken ct = default) => AddTurnAsync(sessionId, role, content, ct);

    /// <summary>
    /// Returns up to <paramref name="limit"/> recent turns, oldest-first.
    /// Returns an empty list when no turns exist for the session.
    /// </summary>
    Task<IReadOnlyList<ConversationTurn>> GetRecentAsync(
        string sessionId,
        int    limit = 10,
        CancellationToken ct = default);

    /// <summary>
    /// Removes all turns belonging to the given session.
    /// </summary>
    Task ClearSessionAsync(string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Returns a brief summary of the session's three most recent turns,
    /// formatted as "[User]: ..." or "[JARVIS]: ..." lines joined by newlines.
    /// Returns an empty string when no turns exist.
    /// </summary>
    Task<string> GetSessionSummaryAsync(string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Returns up to <paramref name="limit"/> session IDs ordered by most-recent
    /// activity (MAX timestamp DESC).
    /// </summary>
    Task<IReadOnlyList<string>> GetRecentSessionIdsAsync(
        int    limit = 5,
        CancellationToken ct = default);
}

/// <summary>
/// IFC-CM-02 — IEntityMemory
/// Key-value store for named facts remembered within (and isolated to) a session.
/// A key such as "user_name" remembers the user's stated name for the duration of
/// the session and can be recalled at any later turn.
/// </summary>
public interface IEntityMemory
{
    /// <summary>
    /// Stores or updates the <paramref name="value"/> for <paramref name="key"/>
    /// within <paramref name="sessionId"/>.
    /// Uses an upsert so repeated calls with the same key overwrite the previous value.
    /// </summary>
    Task RememberAsync(
        string key,
        string value,
        string sessionId,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the stored value for <paramref name="key"/> in the given session,
    /// or <c>null</c> if the key has never been stored in that session.
    /// </summary>
    Task<string?> RecallAsync(string key, string sessionId);

    /// <summary>
    /// Returns all key/value pairs stored for the given session.
    /// Returns an empty dictionary when nothing has been stored.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(string sessionId);
}

/// <summary>
/// IFC-CM-03 — IConversationContextBuilder
/// Assembles a human-readable conversation history string suitable for
/// inclusion in an AI context package.
/// </summary>
public interface IConversationContextBuilder
{
    /// <summary>
    /// Builds a context string from the most recent turns in the session.
    /// Each turn is formatted as "[User]: {content}" or "[JARVIS]: {content}".
    /// Turns are joined by newlines and, if the result exceeds
    /// <paramref name="maxChars"/>, the oldest turns are removed one by one
    /// until the string fits within the budget.
    /// Returns an empty string when no turns exist.
    /// </summary>
    Task<string> BuildContextAsync(
        string sessionId,
        int    maxTurns  = 10,
        int    maxChars  = 2000,
        CancellationToken ct = default);
}
