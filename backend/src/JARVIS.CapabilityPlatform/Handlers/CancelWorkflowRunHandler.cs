using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-WFLW-002 — CancelWorkflowRun via IFC-WF-01.</summary>
public sealed class CancelWorkflowRunHandler : CapabilityHandlerBase<CancelWorkflowRunArgs>
{
    private readonly IWorkflowExecution _workflows;

    public CancelWorkflowRunHandler(IWorkflowExecution workflows, ILogger<CancelWorkflowRunHandler> logger)
        : base(logger) => _workflows = workflows;

    protected override async Task<CapabilityResult> ExecuteAsync(CancelWorkflowRunArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!Guid.TryParse(args.RunId, out var id))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "CancelWorkflowRun requires a valid 'runId'.");

        var before = await _workflows.GetStateAsync(id, ct);
        if (before is null)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound, "There's no workflow run with that id.", sw.Elapsed);
        if (before.Status is WorkflowRunStatus.Completed or WorkflowRunStatus.Failed or WorkflowRunStatus.Cancelled)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"That workflow run already ended ({before.Status.ToString().ToLowerInvariant()}).", sw.Elapsed);

        await _workflows.CancelAsync(id, ct);
        var after = await _workflows.GetStateAsync(id, ct);
        sw.Stop();
        // A run can finish while the cancel is in flight; only a recorded cancel is a cancel.
        return after?.Status == WorkflowRunStatus.Cancelled
            ? CapabilityResult.Success(new { runId = id, cancelled = true }, sw.Elapsed)
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                $"The workflow run wasn't cancelled; it is {after?.Status.ToString().ToLowerInvariant() ?? "gone"}.", sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CancelWorkflowRun,
        Version = SemanticVersion.V1,
        DisplayName = "Cancel Workflow Run",
        Description = "Cancels an in-flight workflow run. Compensation for RunWorkflow.",
        CategoryCode = "WFLW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "WFLW.Execute",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record CancelWorkflowRunArgs
{
    public required string RunId { get; init; }
}
