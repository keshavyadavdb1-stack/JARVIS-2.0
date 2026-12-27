namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-PP-01 — IPluginLifecycle
/// Install/enable/disable/update/remove a plugin.
/// Version 1: built-in trusted and signed first-party tiers ONLY.
/// Interface Spec §2.13.
///
/// INVARIANT: Manifest signature verified. Declared trust tier must be active in current Version.
/// INVARIANT: A plugin declaring any dormant tier (verified partner, community, developer-mode)
///            is REJECTED at install — not silently downgraded.
/// INVARIANT: Permissions NEVER silently expand on update without renewed consent (ADR-015).
/// </summary>
public interface IPluginLifecycle
{
    Task<PluginLifecycleResult> InstallAsync(PluginPackage package, CancellationToken ct = default);
    Task<PluginLifecycleResult> EnableAsync(string pluginId, CancellationToken ct = default);
    Task<PluginLifecycleResult> DisableAsync(string pluginId, CancellationToken ct = default);
    Task<PluginLifecycleResult> RemoveAsync(string pluginId, CancellationToken ct = default);
}

/// <summary>
/// IFC-PP-02 — IPluginHealth
/// Reports current health/quarantine status for installed plugins.
/// Interface Spec §2.13.
///
/// INVARIANT: Quarantine, once entered, requires EXPLICIT user/admin action to exit — never silently self-clears.
/// </summary>
public interface IPluginHealth
{
    IReadOnlyList<PluginHealthState> GetAllPluginHealth();
    PluginHealthState? GetPluginHealth(string pluginId);
}

public sealed record PluginPackage
{
    public required string PluginId { get; init; }
    public required string Version { get; init; }
    public required PluginTrustTier DeclaredTrustTier { get; init; }
    public required string ManifestJson { get; init; }
    public required string AuthenticodeSignature { get; init; }
    /// <summary>
    /// File system path to the plugin binary (DLL/EXE) for Authenticode verification.
    /// Nullable because BuiltInTrusted plugins may not have a separate binary file path.
    /// </summary>
    public string? BinaryPath { get; init; }
}

/// <summary>
/// Five-tier trust model (ADR-016).
/// Version 1: Only BuiltInTrusted and SignedFirstParty are active.
/// </summary>
public enum PluginTrustTier
{
    BuiltInTrusted   = 0,  // Active in V1
    SignedFirstParty = 1,  // Active in V1
    VerifiedPartner  = 2,  // Dormant until activated in future version
    Community        = 3,  // Dormant
    DeveloperMode    = 4   // Dormant
}

public sealed record PluginLifecycleResult
{
    public required bool Succeeded { get; init; }
    public PluginLifecycleFailureReason? FailureReason { get; init; }
    public string? FailureDetail { get; init; }

    public static PluginLifecycleResult Success() => new() { Succeeded = true };
    public static PluginLifecycleResult Failure(PluginLifecycleFailureReason reason, string detail) =>
        new() { Succeeded = false, FailureReason = reason, FailureDetail = detail };
}

public enum PluginLifecycleFailureReason
{
    SignatureInvalid,
    ManifestSchemaInvalid,
    DormantTrustTierDeclared,  // Rejected because tier not active in V1
    IncompatibleHostVersion,
    InvalidPermissionScope,
    InstallationFailed
}

public sealed record PluginHealthState
{
    public required string PluginId { get; init; }
    public required PluginStatus Status { get; init; }
    public required int FaultCount { get; init; }
    public required DateTimeOffset AsOf { get; init; }
    public string? StatusDetail { get; init; }
}

public enum PluginStatus { Healthy, Unresponsive, Crashed, Quarantined }
