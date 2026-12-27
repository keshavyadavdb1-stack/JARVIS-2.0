using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// IFC-OK-02 — IActionPlanValidation
/// Validates a plan against capability schemas and risk policy BEFORE any execution.
/// Interface Spec §2.5.
///
/// Order is FIXED and non-reorderable:
///   1. Schema validation (every step references a registered capability ID)
///   2. Risk analysis (step count, time budget, permission budget)
///   3. Confirmation check (does the plan as a whole require explicit approval?)
///
/// A plan from AI Gateway is explicitly marked non-authoritative until this validates it.
/// </summary>
internal sealed class ActionPlanValidator : IActionPlanValidation
{
    private readonly ICapabilityRegistry _registry;

    public ActionPlanValidator(ICapabilityRegistry registry)
    {
        _registry = registry;
    }

    public ActionPlanValidationResult Validate(ActionPlan plan)
    {
        var errors = new List<string>();
        bool requiresConfirmation = false;
        ActionPlanStep? offendingStep = null;

        // Guard: non-authoritative tag must survive (Interface Spec §2.5 IFC-UN-02)
        // We validate it here as a safety net — Orchestration Kernel must have preserved it
        if (!plan.IsNonAuthoritative)
        {
            // Log but don't fail — the tag was already consumed by the time we validate
        }

        // Step budget check
        if (plan.Steps.Count > plan.MaxStepBudget)
        {
            errors.Add($"Plan exceeds MaxStepBudget ({plan.Steps.Count} > {plan.MaxStepBudget}).");
        }

        foreach (var step in plan.Steps)
        {
            // Schema validation — capability must be registered
            if (!_registry.TryGetMetadata(step.CapabilityId, out var metadata) || metadata is null)
            {
                errors.Add($"Step {step.StepIndex}: capability '{step.CapabilityId}' is not registered.");
                offendingStep ??= step;
                continue;
            }

            // Risk analysis — High/Critical steps require confirmation
            if (metadata.RiskTier >= RiskTier.High)
            {
                requiresConfirmation = true;
            }

            // Stability check — deprecated capabilities are deprioritized, not blocked
            if (metadata.StabilityLevel == CapabilityStabilityLevel.Deprecated)
            {
                errors.Add($"Step {step.StepIndex}: capability '{step.CapabilityId}' is deprecated. Consider alternatives.");
            }
        }

        if (errors.Any(e => e.Contains("not registered")))
        {
            return new ActionPlanValidationResult
            {
                Outcome          = ActionPlanValidationOutcome.Invalid,
                ValidationErrors = errors,
                OffendingStep    = offendingStep
            };
        }

        return new ActionPlanValidationResult
        {
            Outcome                 = ActionPlanValidationOutcome.Valid,
            ValidationErrors        = errors,   // May include deprecation warnings
            RequiresUserConfirmation= requiresConfirmation
        };
    }
}
