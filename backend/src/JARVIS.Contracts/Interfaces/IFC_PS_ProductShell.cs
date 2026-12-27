using JARVIS.Contracts.Authorization;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-PS-01 — IShellStatusSink
/// Any module can publish user-facing status without coupling to Shell internals.
/// Fire-and-forget; never blocks the caller beyond ≤10ms enqueue time.
/// Interface Spec §2.1.
/// </summary>
public interface IShellStatusSink
{
    /// <summary>Critical statuses are never dropped even when the queue is full.</summary>
    void PublishStatus(ShellStatus status);
}

public sealed record ShellStatus
{
    public required StatusCategory Category { get; init; }
    public required StatusSeverity Severity { get; init; }
    public required string Summary { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

public enum StatusCategory { NetworkState, AIProvider, PluginHealth, VoiceState, UpdateAvailable, General }
public enum StatusSeverity { Info, Warning, Critical }

/// <summary>
/// IFC-PS-02 — IPermissionPromptSurface
/// Renders a permission/confirmation request and returns the user's decision.
/// Interface Spec §2.1.
///
/// INVARIANT: Shell NEVER auto-approves. Absence of user input = Deny.
/// INVARIANT: Prompt dispatched with elevated priority — never queued behind ordinary UI work.
/// Interface Spec MED-02 correction.
/// </summary>
public interface IPermissionPromptSurface
{
    /// <summary>
    /// Show the confirmation prompt and return the user's grant decision.
    /// Callers treat this as a genuinely async operation with its own sub-deadline.
    /// </summary>
    Task<PermissionGrantScope> ShowPromptAsync(
        ConfirmationPromptSpec promptSpec,
        CancellationToken cancellationToken = default);
}
