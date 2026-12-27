using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-CP-01 — IInvokeCapability
/// THE SOLE execution entry point for any registered capability.
/// Nothing executes a real-world action except through this interface.
/// ADR-013, Interface Spec §2.7.
///
/// Precondition: A valid, non-expired AuthorizationToken passing all 5 §2.6.1 checks
/// must be present. The platform validates independently of caller behavior.
/// </summary>
public interface IInvokeCapability
{
    /// <summary>
    /// Invoke a registered capability.
    /// Returns Indeterminate for non-idempotent capabilities interrupted mid-execution —
    /// callers MUST NOT auto-retry Indeterminate results (Interface Spec CRIT-02).
    /// </summary>
    Task<CapabilityResult> InvokeAsync(
        CapabilityId capabilityId,
        object arguments,
        AuthorizationToken authorizationToken,
        CorrelationId correlationId,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// IFC-CP-02 — ICapabilityRegistry
/// Discovery and metadata lookup. Read-only. Safe for all modules.
/// </summary>
public interface ICapabilityRegistry
{
    /// <summary>Returns capability metadata. Throws CapabilityNotFoundException if not registered.</summary>
    CapabilityMetadata GetMetadata(CapabilityId capabilityId);

    bool TryGetMetadata(CapabilityId capabilityId,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? metadata);

    /// <summary>Discover capabilities by category code, permission scope, or visibility filter.</summary>
    IReadOnlyList<CapabilityMetadata> Discover(
        string? categoryCode = null,
        CapabilityVisibility? visibility = null,
        bool includeDeprecated = false);

    /// <summary>
    /// Register a capability. Called at startup or by Plugin Platform on plugin load.
    /// Validates schema consistency (risk tier vs confirmation/audit fields).
    /// High/Critical tier registrations are flagged for governance review.
    /// </summary>
    void Register(CapabilityMetadata metadata);
}

/// <summary>
/// Runtime availability of capabilities whose backing integration can be disabled by configuration.
/// </summary>
public interface ICapabilityAvailability
{
    bool IsAvailable(CapabilityId capabilityId);
    string? UnavailableReason(CapabilityId capabilityId);
}

/// <summary>
/// IFC-CP-03 — ICapabilityCompensation
/// Invokes a capability's declared compensating action.
/// Compensation itself requires a fresh IFC-PT-01 authorization — it is NOT a bypass.
/// Interface Spec §2.7.
/// </summary>
public interface ICapabilityCompensation
{
    Task<CompensationResult> CompensateAsync(
        CapabilityId originalCapabilityId,
        CorrelationId originalCorrelationId,
        AuthorizationToken compensationToken,
        string compensationReason,
        CancellationToken cancellationToken = default);
}

public sealed class CompensationResult
{
    public bool Succeeded { get; init; }
    public string? FailureReason { get; init; }
    public bool IsNotCompensable { get; init; }

    public static CompensationResult Success() => new() { Succeeded = true };
    public static CompensationResult NotCompensable() => new() { IsNotCompensable = true };
    public static CompensationResult Failure(string reason) => new() { FailureReason = reason };
}

/// <summary>
/// IFC-CP-04 — ICapabilityHealth
/// Health/degradation/quarantine status for first-party in-process capabilities.
/// Interface Spec §2.7 (added per Engineering Review Board finding MED-01).
/// </summary>
public interface ICapabilityHealth
{
    /// <summary>Returns health for one capability or all if capabilityId is null.</summary>
    IReadOnlyList<CapabilityHealthState> GetHealth(CapabilityId? capabilityId = null);
}

public sealed record CapabilityHealthState
{
    public required CapabilityId CapabilityId { get; init; }
    public required HealthStatus Status { get; init; }
    public required DateTimeOffset AsOf { get; init; }
    public double? RecentFailureRate { get; init; }
    public string? StatusDetail { get; init; }
}

public enum HealthStatus { Healthy, Degraded, Quarantined }
