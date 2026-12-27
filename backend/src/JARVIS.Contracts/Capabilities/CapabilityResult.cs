using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Capabilities;

/// <summary>
/// Discriminated result returned by IInvokeCapability (IFC-CP-01).
///
/// Interface Spec §2.7 Module Profile — Error contract:
///   Success / Failure(typed) / PartialSuccess / Indeterminate
///
/// CRITICAL: Indeterminate must never be coerced into Failure or Success.
/// Non-idempotent capabilities interrupted mid-execution return Indeterminate.
/// Callers must NOT auto-retry an Indeterminate result. Flag for reconciliation.
/// Interface Spec CRIT-02.
/// </summary>
public sealed class CapabilityResult
{
    private CapabilityResult() { }

    public CapabilityResultOutcome Outcome { get; private init; }

    /// <summary>Present when Outcome = Success. Capability-specific output object.</summary>
    public object? OutputPayload { get; private init; }

    /// <summary>Typed failure cause. Present when Outcome = Failure.</summary>
    public CapabilityFailureCause? FailureCause { get; private init; }

    /// <summary>Human-readable failure description for UX and diagnostics.</summary>
    public string? FailureMessage { get; private init; }

    /// <summary>
    /// Present when Outcome = Indeterminate.
    /// The capability-specific reconciliation instructions (e.g. "query if shutdown occurred").
    /// </summary>
    public string? ReconciliationGuidance { get; private init; }

    /// <summary>
    /// Present when Outcome = PartialSuccess.
    /// Describes what succeeded and what needs compensation.
    /// </summary>
    public string? CompensationRequired { get; private init; }

    /// <summary>Duration of the capability's own execution (excluding dispatch overhead).</summary>
    public TimeSpan ExecutionDuration { get; private init; }

    // --- Factory methods ---

    public static CapabilityResult Success(object? output = null, TimeSpan duration = default) => new()
    {
        Outcome = CapabilityResultOutcome.Success,
        OutputPayload = output,
        ExecutionDuration = duration
    };

    public static CapabilityResult Failure(CapabilityFailureCause cause, string message, TimeSpan duration = default) => new()
    {
        Outcome = CapabilityResultOutcome.Failure,
        FailureCause = cause,
        FailureMessage = message,
        ExecutionDuration = duration
    };

    public static CapabilityResult PartialSuccess(string compensationRequired, TimeSpan duration = default) => new()
    {
        Outcome = CapabilityResultOutcome.PartialSuccess,
        CompensationRequired = compensationRequired,
        ExecutionDuration = duration
    };

    /// <summary>
    /// Use ONLY when a non-idempotent capability's outcome cannot be confirmed after a
    /// worker crash or IPC failure. Never coerce into Failure. Never auto-retry.
    /// Interface Spec CRIT-02.
    /// </summary>
    public static CapabilityResult Indeterminate(string reconciliationGuidance, TimeSpan duration = default) => new()
    {
        Outcome = CapabilityResultOutcome.Indeterminate,
        ReconciliationGuidance = reconciliationGuidance,
        ExecutionDuration = duration
    };
}

public enum CapabilityResultOutcome
{
    Success,
    Failure,
    PartialSuccess,

    /// <summary>
    /// Non-idempotent capability interrupted mid-execution — outcome unknown.
    /// Callers MUST NOT auto-retry. Route to reconciliation flow.
    /// </summary>
    Indeterminate
}

public enum CapabilityFailureCause
{
    Unauthorized,           // Missing or invalid AuthorizationToken
    Throttled,              // Concurrency ceiling hit
    NotFound,               // Target resource not found
    DeviceUnavailable,      // Hardware target not present
    Unsupported,            // Platform doesn't support this operation
    InsufficientPrivilege,  // OS access denied
    InsufficientSpace,      // Disk / memory full
    SourceLocked,           // File/resource locked by another process
    FileLocked,
    ClientUnavailable,      // External app/service not running
    SessionExpired,         // Browser or other session expired
    InvalidSchedule,        // Bad time spec
    NoAuthorizedScope,      // No paths/domains in grant
    BlockedByOpenApplicationations,
    InvalidValue,           // Config schema validation fail
    AIUnavailable,          // All AI providers down
    PlanSchemaInvalid,      // AI returned malformed plan
    Unknown,
    ClarificationRequired
}
