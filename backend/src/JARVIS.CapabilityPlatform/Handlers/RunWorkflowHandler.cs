using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-WFLW-001 — RunWorkflow via IFC-WF-01 (never bypasses CP).</summary>
public sealed class RunWorkflowHandler : CapabilityHandlerBase<RunWorkflowArgs>
{
    private readonly IWorkflowExecution _workflows;
    private readonly IWorkflowTriggerRecognizer? _recipes;
    private readonly IWorkflowExecutor? _recipeExecutor;

    public RunWorkflowHandler(IWorkflowExecution workflows, ILogger<RunWorkflowHandler> logger,
        IWorkflowTriggerRecognizer? recipes = null, IWorkflowExecutor? recipeExecutor = null)
        : base(logger)
    {
        _workflows = workflows;
        _recipes = recipes;
        _recipeExecutor = recipeExecutor;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(RunWorkflowArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.DefinitionId))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "RunWorkflow requires 'definitionId'.");

        try
        {
            var handle = await _workflows.StartAsync(args.DefinitionId, args.Arguments ?? new { }, CorrelationId.New(), ct);
            // StartAsync persists the run. Enumerating ResumeAsync drives its steps.
            // An accepted run outlives this turn and can be stopped with Cancel Workflow Run.
            _ = Task.Run(() => ExecuteRunAsync(handle.RunId));
            sw.Stop();
            return CapabilityResult.Success(new { handle.RunId, handle.DefinitionId, handle.StartedAt }, sw.Elapsed);
        }
        catch (InvalidOperationException ex)
        {
            // Not a durable workflow definition: the user's named workflows are recipes.
            var recipe = _recipes is null ? null : await _recipes.TryMatchAsync(args.DefinitionId);
            if (recipe is null || _recipeExecutor is null)
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    recipe is null ? $"I don't have a workflow called '{args.DefinitionId}'." : ex.Message, sw.Elapsed);
            }
            var run = await _recipeExecutor.ExecuteAsync(recipe, ct);
            sw.Stop();
            if (run.Succeeded)
                return CapabilityResult.Success(new
                {
                    recipeId = recipe.Id,
                    message = $"Ran {recipe.Name}: all {run.TotalSteps} steps done."
                }, sw.Elapsed);
            var detail = $"{recipe.Name} stopped at step {run.FailedStep}: {run.ErrorMessage ?? "the step failed"}";
            return run.CompletedSteps > 0
                ? CapabilityResult.PartialSuccess($"{detail} ({run.CompletedSteps} of {run.TotalSteps} steps done).", sw.Elapsed)
                : CapabilityResult.Failure(CapabilityFailureCause.Unknown, detail + ".", sw.Elapsed);
        }
    }

    private async Task ExecuteRunAsync(Guid runId)
    {
        try
        {
            await foreach (var progress in _workflows.ResumeAsync(runId))
            {
                if (!progress.IsTerminal) continue;
                Logger.LogInformation("Workflow run {RunId} stopped with status {Status}", runId, progress.Status);
                break;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Workflow run {RunId} could not advance. Check its persisted state before retrying.", runId);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.RunWorkflow,
        Version = SemanticVersion.V1,
        DisplayName = "Run Workflow",
        Description = "Starts a registered first-party workflow. Steps still authorize via Policy.",
        CategoryCode = "WFLW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.High,
        PermissionScope = "WFLW.Execute",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = true,
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.CancelWorkflowRun,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Experimental
    };
}

public sealed record RunWorkflowArgs
{
    public required string DefinitionId { get; init; }
    public object? Arguments { get; init; }
}
