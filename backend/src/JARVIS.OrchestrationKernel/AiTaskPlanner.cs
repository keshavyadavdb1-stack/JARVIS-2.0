using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Logging;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// IFC-TP-01 — ITaskPlanner implementation using AI Gateway.
/// AI plans ONCE, then local execution takes over.
/// </summary>
internal sealed class AiTaskPlanner : ITaskPlanner
{
    private readonly IProposePlan _proposePlan;
    private readonly IExecutionPlanValidator _validator;
    private readonly ICapabilityRegistry _capabilityRegistry;
    private readonly ILogger<AiTaskPlanner> _logger;

    public AiTaskPlanner(
        IProposePlan proposePlan,
        IExecutionPlanValidator validator,
        ICapabilityRegistry capabilityRegistry,
        ILogger<AiTaskPlanner> logger)
    {
        _proposePlan = proposePlan;
        _validator = validator;
        _capabilityRegistry = capabilityRegistry;
        _logger = logger;
    }

    public async Task<PlanResult> CreatePlanAsync(
        string userRequest,
        IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
        ExecutionPlanConstraints constraints,
        CancellationToken ct = default)
    {
        _logger.LogInformation("[AiTaskPlanner] Creating plan for: {Request}", userRequest);

        try
        {
            if (constraints.Context is not { } ctx)
                return new PlanResult { Failed = true, FailureReason = "The current turn context is unavailable." };

            // Use existing AI planning
            var planResult = await _proposePlan.ProposePlanAsync(
                ctx,
                availableCapabilities,
                new ActionPlanConstraints
                {
                    MaxSteps = constraints.MaxSteps,
                    TimeBudget = constraints.TimeBudget,
                    MaxTokens = constraints.MaxTokens,
                    PlanningBudget = constraints.PlanningBudget,
                    ValidateProposal = proposed => ValidateProposal(
                        ConvertToExecutionPlan(proposed, userRequest, constraints), constraints)
                },
                nonAuthoritativeDraftSeed: null,
                ct: ct);

            if (planResult.Failed || planResult.Plan is null)
            {
                _logger.LogWarning("[AiTaskPlanner] AI planning failed: {Reason}", planResult.FailureReason);
                return new PlanResult
                {
                    Failed = true, FailureReason = planResult.FailureReason, ProviderUnavailable = planResult.ProviderUnavailable
                };
            }

            // Convert ActionPlan to ExecutionPlan
            var executionPlan = ConvertToExecutionPlan(planResult.Plan, userRequest, constraints);
            if (ValidateProposal(executionPlan, constraints) is { } reason)
                return new PlanResult { Failed = true, FailureReason = reason };
            _logger.LogInformation("[AiTaskPlanner] Plan created with {StepCount} steps", executionPlan.Steps.Count);

            return new PlanResult { Plan = executionPlan };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "[AiTaskPlanner] Plan creation failed");
            return new PlanResult { Failed = true, FailureReason = ex.Message };
        }
    }

    private string? ValidateProposal(ExecutionPlan plan, ExecutionPlanConstraints constraints)
    {
        if (!constraints.AllowHighRisk && plan.MaxRiskTier >= RiskTier.High)
            return "The proposal exceeds this request's risk ceiling.";
        var result = _validator.Validate(plan);
        return result.Outcome == ExecutionPlanValidationOutcome.Invalid
            ? string.Join("; ", result.Errors) : constraints.ValidateIntent?.Invoke(plan);
    }

    private ExecutionPlan ConvertToExecutionPlan(ActionPlan actionPlan, string userRequest, ExecutionPlanConstraints constraints)
    {
        var steps = new List<ExecutionStep>();
        var maxRisk = RiskTier.Low;

        foreach (var step in actionPlan.Steps)
        {
            // The registered risk tier is authoritative: the AI only guesses a tier, and a
            // guess below the registry is rejected by ExecutionPlanValidator. Never lower it.
            var riskTier = step.DeclaredRiskTier;
            _capabilityRegistry.TryGetMetadata(step.CapabilityId, out var meta);
            if (meta is not null && meta.RiskTier > riskTier)
                riskTier = meta.RiskTier;
            if (riskTier > maxRisk) maxRisk = riskTier;

            steps.Add(new ExecutionStep
            {
                StepIndex = step.StepIndex,
                StepId = step.StepId,
                InputBindings = step.InputBindings,
                ForEach = step.ForEach,
                CapabilityId = step.CapabilityId,
                Arguments = step.Arguments,
                DeclaredRiskTier = riskTier,
                IdempotencyClass = meta?.IdempotencyClass ?? IdempotencyClass.NonIdempotent,
                Timeout = meta?.DefaultTimeout ?? TimeSpan.FromSeconds(30),
                IdempotencyKey = step.IdempotencyKey,
                Description = $"Step {step.StepIndex}: {step.CapabilityId.Value}",
                DependsOnOutputsFrom = step.DependsOn,
                ProducesOutputs = Array.Empty<OutputReference>(),
                FailurePolicy = constraints.StopOnFailure ? StepFailurePolicy.StopOnFailure : StepFailurePolicy.ContinueOnFailure
            });
        }

        return new ExecutionPlan
        {
            PlanId = actionPlan.PlanId,
            OriginalRequest = userRequest,
            Goal = userRequest,
            Version = 1,
            Steps = steps,
            MaxStepBudget = constraints.MaxSteps,
            TimeBudget = constraints.TimeBudget,
            MaxRiskTier = maxRisk,
            // Approval is earned by risk (and, in TurnOrchestrator, by authorization and by
            // ambiguity), never by step count: a safe four-step plan runs without a prompt.
            RequiresConfirmation = maxRisk >= RiskTier.High,
            IsAiGenerated = true
        };
    }

}
