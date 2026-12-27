namespace JARVIS.Contracts.Events;

/// <summary>
/// EVT-16 — Dynamic-safe configuration value changed.
/// Restart-required changes are QUEUED (not published here) and applied on next startup.
/// Subscribers apply idempotently — re-applying the same value is a no-op.
/// ADR-035.
/// </summary>
public sealed record ConfigurationChanged : JarvisEventBase
{
    public required IReadOnlyList<string> ChangedKeys { get; init; }
    public required bool AnyRestartRequiredChangesQueued { get; init; }
}

/// <summary>
/// EVT-17 — Update atomic activation complete.
/// EXACTLY-ONCE EFFECT: unique EventId + subscriber deduplication.
/// </summary>
public sealed record UpdateActivated : JarvisEventBase
{
    public required string Channel { get; init; }   // "core" | "plugin" | "model-asset"
    public required string PriorVersion { get; init; }
    public required string NewVersion { get; init; }
}

/// <summary>
/// EVT-18 — Post-activation health validation failed; automatic rollback triggered.
/// EXACTLY-ONCE EFFECT.
/// Repeated rollbacks for the same version ESCALATE to a support-visible alert.
/// ADR-036.
/// </summary>
public sealed record UpdateRolledBack : JarvisEventBase
{
    public required string Channel { get; init; }
    public required string RolledBackFromVersion { get; init; }
    public required string RestoredToVersion { get; init; }
    public required string FailureReason { get; init; }
}

/// <summary>
/// EVT-19 — Permission grant recorded or revoked.
/// EXACTLY-ONCE EFFECT. Sensitivity: Sensitive. Unconditional Audit sink.
/// </summary>
public sealed record PermissionGrantChanged : JarvisEventBase
{
    public required string CapabilityId { get; init; }
    public required string PermissionScope { get; init; }
    public required string PriorDecision { get; init; }
    public required string NewDecision { get; init; }
}

/// <summary>
/// EVT-20 — Startup integrity check completed after unclean prior shutdown.
/// EXACTLY-ONCE EFFECT. Published BEFORE AppReady signal.
/// ADR-019.
/// </summary>
public sealed record CrashRecoveryCompleted : JarvisEventBase
{
    public required IReadOnlyList<string> RecoveryActionsTaken { get; init; }
    public required int ReconciledTurnCount { get; init; }
    public required int IncompleteTurnCount { get; init; }
    public required bool DatabaseIntegrityPassed { get; init; }
}

/// <summary>
/// EVT-22 — Pre-activation update staging progress.
/// Added per Engineering Review Board finding MED-04.
/// At-least-once (NOT audit-critical). Product Shell tolerates duplicate/out-of-order delivery.
/// </summary>
public sealed record UpdateStagingProgress : JarvisEventBase
{
    public required string Channel { get; init; }
    public required string CurrentStage { get; init; }  // "downloading" | "verifying" | "migrating"
    public required int PercentComplete { get; init; }
}
