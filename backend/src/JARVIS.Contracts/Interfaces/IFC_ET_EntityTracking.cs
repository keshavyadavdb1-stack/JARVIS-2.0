using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-ET-01 — IEntityContextTracker
/// Tracks recently-referenced entities (applications, windows, files, folders)
/// for pronoun resolution across turns within a session.
///
/// INVARIANT: Session-scoped — entities tracked for one session never leak to another.
/// INVARIANT: Privacy-aware — tracked entities respect PrivacyTier classification.
/// INVARIANT: Thread-safe — multiple concurrent sessions can track entities simultaneously.
/// INVARIANT: Staleness — entities older than AgingThreshold are filtered during query, not execution.
/// </summary>
public interface IEntityContextTracker
{
    /// <summary>
    /// Extract and track entities from a successful capability result.
    /// Called by TurnOrchestrator after capability execution.
    /// </summary>
    Task TrackEntityAsync(
        Guid sessionId,
        CapabilityId capabilityId,
        object? outputPayload,
        CorrelationId correlationId,
        CancellationToken ct = default);
    
    /// <summary>
    /// Query recent entities for pronoun resolution.
    /// Returns most recent entities first, filtered by type (if specified) and staleness.
    /// </summary>
    IReadOnlyList<EntityReference> Query(
        Guid sessionId,
        EntityType? typeFilter = null,
        int limit = 5);
    
    /// <summary>
    /// Clear all entities for a session (called on session end).
    /// </summary>
    void ClearSession(Guid sessionId);
}

/// <summary>
/// Optional extension for trackers that can report entries whose context has aged out,
/// so an expired reference can be told apart from no prior reference at all.
/// </summary>
public interface IEntityContextAging
{
    IReadOnlyList<EntityReference> QueryIncludingStale(
        Guid sessionId,
        EntityType? typeFilter = null,
        int limit = 5);
}

/// <summary>
/// Reference to an entity tracked for pronoun resolution.
/// </summary>
public sealed record EntityReference
{
    public required Guid SessionId { get; init; }
    public required EntityType Type { get; init; }
    
    /// <summary>
    /// Entity identifier — varies by type:
    /// - Application/Process: process name (e.g., "notepad.exe")
    /// - Window: window handle or process name
    /// - File/Folder: absolute path
    /// - Browser: URL
    /// </summary>
    public required string Identifier { get; init; }
    
    /// <summary>Capability that created/referenced this entity (for audit trail).</summary>
    public required CapabilityId CapabilityId { get; init; }
    
    /// <summary>Privacy tier for this entity reference (affects cloud transmission).</summary>
    public required PrivacyTier PrivacyTier { get; init; }
    
    /// <summary>Timestamp of entity creation/reference (for staleness filtering).</summary>
    public required DateTimeOffset TrackedAt { get; init; }
    
    /// <summary>Correlation ID of the turn that established this entity.</summary>
    public required CorrelationId CorrelationId { get; init; }
}

/// <summary>
/// Type of entity tracked for pronoun resolution.
/// </summary>
public enum EntityType
{
    Application,  // Launched application (tracked by process name)
    Process,      // Running process (tracked by PID or name)
    Window,       // Window handle
    File,         // File path
    Folder,       // Directory path
    Browser,      // Browser window/tab (tracked by window or process)
    Reminder      // Reminder/schedule (tracked by schedule ID)
}
