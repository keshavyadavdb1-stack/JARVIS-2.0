using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-OK-01 — IOrchestrateTurn
/// Drives one classified request through context/plan/authorize/execute/compose.
/// Called by Interaction and Session's turn lifecycle.
/// Interface Spec §2.5.
///
/// INVARIANT: Every capability invocation on this path was preceded by IFC-PT-01.
/// No exceptions. No cached bypasses.
/// </summary>
public interface IOrchestrateTurn
{
    IAsyncEnumerable<TurnStateUpdate> OrchestrateAsync(
        ClassifiedRequest classifiedRequest,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// IFC-OK-02 — IActionPlanValidation
/// Validates a plan (from AI Gateway or Workflow Runtime) against capability schemas
/// and risk policy BEFORE any execution is attempted.
///
/// Schema validation → risk analysis → execution (fixed, non-reorderable sequence).
/// Interface Spec §2.5.
/// </summary>
public interface IActionPlanValidation
{
    ActionPlanValidationResult Validate(ActionPlan plan);
}

// --- Supporting types ---

public sealed record ClassifiedRequest
{
    public TaskPlanningBudget? PlanningBudget { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required RequestClassification Classification { get; init; }
    public required string OriginalText { get; init; }
    public required Guid SessionId { get; init; }
    public required bool IsAttendedSession { get; init; }
}

public sealed record RequestClassification
{
    public required RequestType Type { get; init; }
    public string? IntentName { get; init; }
    public CapabilityId? CapabilityId { get; init; }
    public IReadOnlyDictionary<string, object>? Entities { get; init; }
    public double Confidence { get; init; }
    public bool IsAiClassified { get; init; }
    public ActionPlan? DraftPlan { get; init; }  // Non-authoritative seed from Understanding
}

public enum RequestType
{
    DeterministicCommand,   // Never routes through AI
    Conversational,
    ActionableAmbiguous,    // Needs AI planning
    Ambiguous
}

public sealed record ActionPlan
{
    public required string PlanId { get; init; }
    public required IReadOnlyList<ActionPlanStep> Steps { get; init; }
    public required bool IsNonAuthoritative { get; init; }  // Must never be stripped
    public required int MaxStepBudget { get; init; }
    public required TimeSpan TimeBudget { get; init; }
}

public sealed record ActionPlanStep
{
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    public required int StepIndex { get; init; }
    public string? StepId { get; init; }
    public IReadOnlyList<JARVIS.Contracts.Tasks.StepInputBinding> InputBindings { get; init; } = [];
    public JARVIS.Contracts.Tasks.StepInputBinding? ForEach { get; init; }
    public required CapabilityId CapabilityId { get; init; }
    public required object Arguments { get; init; }
    public required RiskTier DeclaredRiskTier { get; init; }
    public string? IdempotencyKey { get; init; }
}

public sealed class ActionPlanValidationResult
{
    public required ActionPlanValidationOutcome Outcome { get; init; }
    public IReadOnlyList<string> ValidationErrors { get; init; } = [];
    public ActionPlanStep? OffendingStep { get; init; }
    public bool RequiresUserConfirmation { get; init; }
}

public enum ActionPlanValidationOutcome
{
    Valid,
    Invalid,
    RequiresConfirmation
}
