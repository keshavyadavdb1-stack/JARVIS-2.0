using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-WFLW-003 — ListWorkflows. Names the workflows that "run workflow ..." can start.</summary>
public sealed class ListWorkflowsHandler : CapabilityHandlerBase<ListWorkflowsArgs>
{
    private readonly IWorkflowRecipeStore _store;

    public ListWorkflowsHandler(IWorkflowRecipeStore store, ILogger<ListWorkflowsHandler> logger)
        : base(logger) => _store = store;

    protected override async Task<CapabilityResult> ExecuteAsync(ListWorkflowsArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var workflows = (await _store.GetAllAsync())
            .Where(r => r.IsEnabled)
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        sw.Stop();

        var message = workflows.Count == 0
            ? "You don't have any workflows turned on, sir."
            : $"You have {workflows.Count} workflow{(workflows.Count == 1 ? "" : "s")}, sir:\n"
              + string.Join("\n", workflows.Select(r =>
                  $"• {r.Name}: {string.Join(", ", r.Steps.OrderBy(s => s.Order).Select(s => s.Description ?? s.CapabilityId))}"));

        return CapabilityResult.Success(new { count = workflows.Count, message }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ListWorkflows,
        Version = SemanticVersion.V1,
        DisplayName = "List Workflows",
        Description = "Lists the user's named workflows and their steps.",
        CategoryCode = "WFLW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "WFLW.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record ListWorkflowsArgs;
