using System.Diagnostics;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.WorkflowRuntime.UserWorkflows;

/// <summary>
/// Executes a <see cref="WorkflowRecipe"/> step by step, authorising each
/// capability call via <see cref="IAuthorizeExecution"/> then dispatching
/// through <see cref="IInvokeCapability"/>.
/// Publishes <see cref="WorkflowExecutionCompletedEvent"/> on completion.
/// </summary>
public sealed class WorkflowExecutor : IWorkflowExecutor
{
    private static readonly IReadOnlyDictionary<string, CapabilityId> IntentToCapabilityId = new Dictionary<string, CapabilityId>
    {
        // Window management (intent names that differ from CapabilityId names)
        ["FocusWindow"]     = CapabilityId.FocusWindow,
        ["MinimizeWindow"]  = CapabilityId.MinimizeWindow,
        ["MaximizeWindow"]  = CapabilityId.MaximizeWindow,
        ["RestoreWindow"]   = CapabilityId.RestoreWindow,
        ["CloseWindow"]     = CapabilityId.CloseWindow,
        ["ShowDesktop"]     = CapabilityId.ShowDesktop,
        ["ListOpenWindows"] = CapabilityId.ListOpenWindows,
        ["ArrangeWindows"]  = CapabilityId.ArrangeWindows,

        // Input / keystrokes
        ["SendKeystrokes"]  = CapabilityId.SendKeystrokes,
        ["TypeText"]        = CapabilityId.TypeText,

        // Composite desktop control
        ["TakeDesktopControl"] = CapabilityId.TakeDesktopControl,

        // File operations
        ["CreateFile"]      = CapabilityId.CreateFile,
        ["ReadFileContent"] = CapabilityId.ReadFileContent,
        ["VerifyContent"]   = CapabilityId.VerifyContent,
        ["OpenFile"]        = CapabilityId.OpenFile,
        ["DeleteFile"]      = CapabilityId.DeleteFile,
        ["CopyFile"]        = CapabilityId.CopyFile,
        ["MoveFile"]        = CapabilityId.MoveFile,
        ["RenameFile"]      = CapabilityId.RenameFile,
        ["GetFileInfo"]     = CapabilityId.GetFileInfo,
        ["CreateFolder"]    = CapabilityId.CreateFolder,
        ["DeleteFolder"]    = CapabilityId.DeleteFolder,
        ["SearchFiles"]     = CapabilityId.SearchFiles,
    };

    // A recipe names a capability by its id ("CAP-SYS-001") or by its name ("SetSystemVolume").
    internal static CapabilityId? ResolveCapability(string name)
    {
        if (name.StartsWith("CAP-", StringComparison.OrdinalIgnoreCase)) return new CapabilityId(name);
        if (IntentToCapabilityId.TryGetValue(name, out var mapped)) return mapped;
        return typeof(CapabilityId).GetField(name,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            ?.GetValue(null) as CapabilityId?;
    }

    private readonly IInvokeCapability   _capabilities;
    private readonly IAuthorizeExecution _policy;
    private readonly IEventBus           _eventBus;
    private readonly ILogger<WorkflowExecutor> _logger;

    public WorkflowExecutor(
        IInvokeCapability   capabilities,
        IAuthorizeExecution policy,
        IEventBus           eventBus,
        ILogger<WorkflowExecutor> logger)
    {
        _capabilities = capabilities;
        _policy       = policy;
        _eventBus     = eventBus;
        _logger       = logger;
    }

    /// <inheritdoc/>
    public async Task<WorkflowExecutionResult> ExecuteAsync(
        WorkflowRecipe recipe, CancellationToken ct = default)
    {
        _logger.LogInformation(
            "[WorkflowExecutor] Starting recipe '{Name}' ({Steps} steps)",
            recipe.Name, recipe.Steps.Count);

        var sw          = Stopwatch.StartNew();
        int completed   = 0;
        int? failedStep = null;
        string? errMsg  = null;
        var corr        = CorrelationId.New();

        foreach (var step in recipe.Steps.OrderBy(s => s.Order))
        {
            ct.ThrowIfCancellationRequested();

            _logger.LogDebug(
                "[WorkflowExecutor] Step {Order}: {Cap} — {Desc}",
                step.Order, step.CapabilityId, step.Description ?? "");

            try
            {
                // Resolve CapabilityId: support both intent names (e.g., "FocusWindow") and raw CapabilityIds (e.g., "CAP-WIN-001")
                // If the input starts with "CAP-", treat it as an already-resolved CapabilityId value
                var capId = ResolveCapability(step.CapabilityId)
                    ?? throw new InvalidOperationException($"'{step.CapabilityId}' is not a capability.");
                
                // Build arguments dictionary, preserving original object values for complex types
                var args = step.Parameters
                                .ToDictionary(kv => kv.Key,
                                              kv => kv.Value);

                // For TakeDesktopControl, pass authorization context to preserve caller's identity
                // and attended-session status for child capability authorization
                if (capId == CapabilityId.TakeDesktopControl)
                {
                    args["authorizationContext"] = new Dictionary<string, object>
                    {
                        ["requestingModuleIdentity"] = ModuleIdentity.WorkflowRuntime,
                        ["isAttendedSession"] = false,
                        ["correlationId"] = corr.Value
                    };
                }

                // Authorise through policy (same path as TurnOrchestrator / WorkflowExecutionEngine)
                var authDecision = _policy.Authorize(new AuthorizationRequest
                {
                    CapabilityId             = capId,
                    Arguments                = args,
                    RequestingModuleIdentity = ModuleIdentity.WorkflowRuntime,
                    CorrelationId            = corr,
                    IsAttendedSession        = false,   // recipes run unattended
                });

                if (authDecision.Outcome != AuthorizationOutcome.Authorized)
                {
                    _logger.LogWarning(
                        "[WorkflowExecutor] Step {Order} auth denied: {Kind}",
                        step.Order, authDecision.Outcome);

                    if (!step.ContinueOnFailure)
                    {
                        failedStep = step.Order;
                        errMsg     = $"Authorization denied ({authDecision.Outcome})";
                        break;
                    }
                    completed++;
                    continue;
                }

                var result = await _capabilities.InvokeAsync(
                    capId, args, authDecision.Token!, corr,
                    idempotencyKey: null, cancellationToken: ct);

                if (result.Outcome == CapabilityResultOutcome.Failure)
                {
                    _logger.LogWarning(
                        "[WorkflowExecutor] Step {Order} ({Cap}) capability failure: {Msg}",
                        step.Order, step.CapabilityId, result.FailureMessage);

                    if (!step.ContinueOnFailure)
                    {
                        failedStep = step.Order;
                        errMsg     = result.FailureMessage;
                        break;
                    }
                }

                completed++;

                if (step.DelayAfterMs > 0)
                    await Task.Delay(step.DelayAfterMs, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[WorkflowExecutor] Step {Order} ({Cap}) threw",
                    step.Order, step.CapabilityId);

                if (!step.ContinueOnFailure)
                {
                    failedStep = step.Order;
                    errMsg     = ex.Message;
                    break;
                }
                completed++;
            }
        }

        sw.Stop();
        bool succeeded = failedStep is null;

        _eventBus.Publish(new WorkflowExecutionCompletedEvent
        {
            RecipeId       = recipe.Id,
            RecipeName     = recipe.Name,
            Succeeded      = succeeded,
            CompletedSteps = completed,
            TotalSteps     = recipe.Steps.Count,
        });

        _logger.LogInformation(
            "[WorkflowExecutor] '{Name}' done ok={Ok} {Done}/{Total} {Ms}ms",
            recipe.Name, succeeded, completed, recipe.Steps.Count, sw.ElapsedMilliseconds);

        return new WorkflowExecutionResult
        {
            Succeeded      = succeeded,
            CompletedSteps = completed,
            TotalSteps     = recipe.Steps.Count,
            FailedStep     = failedStep,
            ErrorMessage   = errMsg,
            Duration       = sw.Elapsed,
        };
    }
}
