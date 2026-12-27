using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-IP-01 — ISecretsAdapter
/// Stores/retrieves secrets via OS-native secure storage (Windows Credential Manager / DPAPI).
/// Threat Model §9 — sole access path to secrets.
///
/// INVARIANT: Secret values NEVER appear in any log sink at any verbosity.
/// INVARIANT: A plugin can never retrieve a raw provider API key — only brokered, scoped secrets.
/// </summary>
public interface ISecretsAdapter
{
    /// <summary>
    /// Returns the secret value or throws:
    ///   SecretNotFoundException — key not registered
    ///   SecretAccessDeniedException — caller identity not authorized for this key
    /// Both failure modes are logged to Audit sink as security-relevant events.
    /// </summary>
    Task<string> GetSecretAsync(string secretKey, string requestingModuleIdentity, CancellationToken ct = default);

    Task SetSecretAsync(string secretKey, string value, string owningModuleIdentity, CancellationToken ct = default);

    Task DeleteSecretAsync(string secretKey, string owningModuleIdentity, CancellationToken ct = default);
}

/// <summary>
/// IFC-IP-02 — IConfigurationSnapshot
/// Provides the current immutable, schema-validated effective configuration.
/// Layered precedence: Defaults → Machine Policy → User Config → Deployment Overrides → Session Overrides.
/// ADR-035, Interface Spec §2.14.
/// </summary>
public interface IConfigurationSnapshot
{
    /// <summary>
    /// Returns the current value for the given key.
    /// Never returns a secret-classified value — use ISecretsAdapter for those.
    /// </summary>
    T? Get<T>(string key);

    bool TryGet<T>(string key, out T? value);

    /// <summary>
    /// Returns true if the key is classified as restart-required (vs dynamic-safe).
    /// Dynamic-safe changes propagate immediately via EVT-16 ConfigurationChanged.
    /// Restart-required changes are queued and applied on next startup.
    /// </summary>
    bool IsRestartRequired(string key);
}

/// <summary>
/// User-overlay configuration mutation (ADR-035). Secrets are rejected.
/// Dynamic-safe keys apply immediately and publish EVT-16.
/// Restart-required keys are queued and reported as such.
/// </summary>
public interface IConfigurationMutation
{
    Task<ConfigurationMutationResult> SetAsync(string key, string value, CancellationToken ct = default);
}

public sealed record ConfigurationMutationResult
{
    public required bool Succeeded { get; init; }
    public required bool RestartRequired { get; init; }
    public string? FailureDetail { get; init; }
}

/// <summary>
/// IFC-IP-03 — IUpdateStaging
/// Stages, verifies, and activates updates per the custom updater strategy (ADR-036).
/// Interface Spec §2.14.
/// </summary>
public interface IUpdateStaging
{
    Task StageUpdateAsync(UpdateManifest manifest, IProgress<UpdateStagingProgress> progress, CancellationToken ct = default);
    Task<UpdateActivationResult> ActivateAsync(string channel, CancellationToken ct = default);
    Task RollbackAsync(string channel, CancellationToken ct = default);
}

public sealed record UpdateManifest
{
    public required string Channel { get; init; }
    public required string Version { get; init; }
    public required string DownloadUrl { get; init; }
    public required string AuthenticodeThumbprint { get; init; }
    public required string Sha256Hash { get; init; }
}

public sealed record UpdateStagingProgress(string Stage, int PercentComplete);

public sealed record UpdateActivationResult(bool Committed, string? FailureReason = null);

/// <summary>
/// IFC-IP-Logging — IJarvisLogger
/// Structured three-sink logging facade.
/// ADR-034 — Diagnostics / User Activity / Audit sinks.
/// Every call automatically fans out to the appropriate sinks.
/// NEVER call this with secret values in any parameter.
/// </summary>
public interface IJarvisLogger
{
    void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null);
    void LogUserActivity(string message, CorrelationId correlationId, object? data = null);

    /// <summary>
    /// Audit log — unconditional, append-only, tamper-evident.
    /// Used for: every capability invocation, every auth decision, every grant change,
    /// every memory deletion, every plugin lifecycle event.
    /// </summary>
    void LogAudit(AuditEntry entry);
}

public sealed record AuditEntry
{
    public required string EventCode { get; init; }       // e.g. "CAP-INVOKED", "AUTH-DENIED"
    public required CorrelationId CorrelationId { get; init; }
    public required string ActorModuleIdentity { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public string? CapabilityId { get; init; }
    public string? Outcome { get; init; }
    public string? Detail { get; init; }
    public bool IsSecurityRelevant { get; init; }

    /// <summary>
    /// Optional unique event ID (from the event that announced this record).
    /// When set, the Audit sink applies exactly-once-effect deduplication on it
    /// (Interface Spec §3 delivery-guarantee note, HIGH-01): a re-delivered event
    /// with the same ID must not produce a second audit row.
    /// </summary>
    public Guid? EventDedupId { get; init; }
}

/// <summary>
/// Thrown by <see cref="ISecretsAdapter"/> when the requested secret key is not registered.
/// The attempt is logged to the Audit sink as a security-relevant event.
/// </summary>
public sealed class SecretNotFoundException : Exception
{
    public string SecretKey { get; }

    public SecretNotFoundException(string secretKey, string? detail = null)
        : base($"Secret '{secretKey}' is not registered.")
    {
        SecretKey = secretKey;
        if (detail is not null) Data[nameof(detail)] = detail;
    }
}

/// <summary>
/// Thrown by <see cref="ISecretsAdapter"/> when the requesting module identity is not
/// authorized for the requested secret key. The attempt is logged to the Audit sink
/// as a security-relevant event (IFC-IP-01).
/// </summary>
public sealed class SecretAccessDeniedException : Exception
{
    public string SecretKey { get; }
    public string RequestingModuleIdentity { get; }

    public SecretAccessDeniedException(string secretKey, string requestingModuleIdentity)
        : base($"Module '{requestingModuleIdentity}' is not authorized to read secret '{secretKey}'.")
    {
        SecretKey = secretKey;
        RequestingModuleIdentity = requestingModuleIdentity;
    }
}
