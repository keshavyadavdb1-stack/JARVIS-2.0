using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Tasks;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// Authorization gate for high-risk plans.
/// Returns granted/denied with reason.
/// </summary>
public interface IAuthorizationGate
{
    Task<AuthorizationResult> RequestAsync(PlanAuthorizationRequest request, CancellationToken ct = default);
}

public sealed record PlanAuthorizationRequest
{
    public required string PlanId { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required Guid SessionId { get; init; }
    public required RiskTier RiskTier { get; init; }
    public required IReadOnlyList<CapabilityAuthorizationStep> Steps { get; init; }
    public required bool IsAttended { get; init; }
    /// <summary>
    /// True if the plan was already approved at plan-level (e.g., via user prompt in TurnOrchestrator).
    /// When true, the authorization gate should grant without re-prompting.
    /// </summary>
    public bool PlanPreApproved { get; init; }
    /// <summary>
    /// Cryptographic fingerprint of the exact plan approved by the user.
    /// Recomputed and verified before execution to prevent plan modification after approval.
    /// </summary>
    public string? ApprovedPlanFingerprint { get; init; }
    /// <summary>
    /// The full execution plan, required for fingerprint verification.
    /// </summary>
    public required ExecutionPlan Plan { get; init; }
}

public sealed record CapabilityAuthorizationStep
{
    public required CapabilityId CapabilityId { get; init; }
    public required RiskTier RiskTier { get; init; }
    public required object Arguments { get; init; }
}

public sealed record AuthorizationResult
{
    public required bool Granted { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<string>? GrantedSteps { get; init; }
    public IReadOnlyList<string>? DeniedSteps { get; init; }
}

/// <summary>
/// Persistence for execution plan diagnostics and step metadata.
/// Persistence is non-gating and retains only allowlisted metadata.
/// </summary>
public interface IPlanPersistence
{
    Task SaveAsync(ExecutionPlan plan, PlanExecutionState state, CancellationToken ct = default);
    Task SaveStepResultAsync(string planId, StepExecutionResult result, CancellationToken ct = default);
    Task<ExecutionPlan?> LoadAsync(string planId, CancellationToken ct = default);
    Task<IReadOnlyList<StepExecutionResult>> LoadStepResultsAsync(string planId, CancellationToken ct = default);
}

/// <summary>
/// Verification engine for post-execution validation.
/// </summary>
public interface IVerificationEngine
{
    Task<VerificationResult> VerifyAsync(ExecutionStep step, StepExecutionResult result, IReadOnlyDictionary<string, object> context, CancellationToken ct = default);
}

public sealed record VerificationResult
{
    public required StepVerificationStatus Status { get; init; }
    public string? FailureReason { get; init; }
    public IReadOnlyList<string>? Warnings { get; init; }

}
