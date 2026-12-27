using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.WorkflowRuntime;

/// <summary>
/// PHASE 2: Compensation coordinator for workflow rollback.
/// 
/// Handles compensation (undo) of completed workflow steps when a workflow fails mid-execution.
/// Compensation runs in reverse order (LIFO) and respects compensation metadata from capability contracts.
/// 
/// Per Capability Contract Specification §3, compensable capabilities define:
/// - Whether they support compensation (SupportsCompensation flag)
/// - Compensation action metadata (how to undo the operation)
/// - Compensation timeout (may be longer than original operation)
/// </summary>
public sealed class CompensationCoordinator : ICompensationCoordinator
{
    private readonly JarvisDatabase _db;
    private readonly IWorkflowDefinitionCatalog _catalog;
    private readonly IAuthorizeExecution _policy;
    private readonly IInvokeCapability _invoke;
    private readonly ICapabilityRegistry _registry;
    private readonly ILogger<CompensationCoordinator> _logger;

    public CompensationCoordinator(
        JarvisDatabase db,
        IWorkflowDefinitionCatalog catalog,
        IAuthorizeExecution policy,
        IInvokeCapability invoke,
        ICapabilityRegistry registry,
        ILogger<CompensationCoordinator> logger)
    {
        _db = db;
        _catalog = catalog;
        _policy = policy;
        _invoke = invoke;
        _registry = registry;
        _logger = logger;
    }

    /// <summary>
    /// Compensate (rollback) a failed workflow by undoing completed steps in reverse order.
    /// </summary>
    /// <param name="runId">Workflow run to compensate</param>
    /// <param name="fromStepIndex">Step index where failure occurred (compensate all prior steps)</param>
    /// <param name="reason">Reason for compensation (logged for audit)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Compensation result indicating success/partial/failure</returns>
    public async Task<object> CompensateAsync(
        Guid runId,
        int fromStepIndex,
        string reason,
        CancellationToken ct = default)
    {
        _logger.LogInformation("[COMPENSATION] Starting compensation for run {RunId} from step {StepIndex}: {Reason}",
            runId, fromStepIndex, reason);

        var state = await GetWorkflowStateAsync(runId, ct);
        if (state is null)
        {
            _logger.LogWarning("[COMPENSATION] Run {RunId} not found", runId);
            return CompensationResult.Failure($"Workflow run {runId} not found");
        }

        if (!_catalog.TryGet(state.DefinitionId, out var def) || def is null)
        {
            _logger.LogWarning("[COMPENSATION] Definition {DefId} not found", state.DefinitionId);
            return CompensationResult.Failure($"Workflow definition '{state.DefinitionId}' not found");
        }

        var compensationLog = new List<CompensationStepResult>();
        var corr = CorrelationId.New();

        // Compensate in reverse order (LIFO)
        for (int stepIndex = fromStepIndex - 1; stepIndex >= 0; stepIndex--)
        {
            if (ct.IsCancellationRequested)
            {
                _logger.LogWarning("[COMPENSATION] Compensation cancelled at step {StepIndex}", stepIndex);
                return CompensationResult.Partial(compensationLog, "Compensation cancelled");
            }

            var step = def.Steps[stepIndex];
            
            // Check if capability supports compensation
            if (!_registry.TryGetMetadata(step.CapabilityId, out var metadata))
            {
                _logger.LogWarning("[COMPENSATION] Step {StepIndex} capability {CapId} metadata not found, skipping",
                    stepIndex, step.CapabilityId.Value);
                compensationLog.Add(new CompensationStepResult
                {
                    StepIndex = stepIndex,
                    CapabilityId = step.CapabilityId,
                    Success = false,
                    Message = "Capability metadata not found",
                    Skipped = true
                });
                continue;
            }

            if (!metadata.SupportsCompensation)
            {
                _logger.LogInformation("[COMPENSATION] Step {StepIndex} capability {CapId} not compensable, skipping",
                    stepIndex, step.CapabilityId.Value);
                compensationLog.Add(new CompensationStepResult
                {
                    StepIndex = stepIndex,
                    CapabilityId = step.CapabilityId,
                    Success = true,
                    Message = "Not compensable (by design)",
                    Skipped = true
                });
                continue;
            }

            // Get compensation action for this capability
            var compensationAction = GetCompensationAction(step.CapabilityId, step.Arguments);
            if (compensationAction is null)
            {
                _logger.LogWarning("[COMPENSATION] Step {StepIndex} no compensation action available", stepIndex);
                compensationLog.Add(new CompensationStepResult
                {
                    StepIndex = stepIndex,
                    CapabilityId = step.CapabilityId,
                    Success = false,
                    Message = "No compensation action defined",
                    Skipped = true
                });
                continue;
            }

            // Authorize compensation
            var auth = _policy.Authorize(new AuthorizationRequest
            {
                CapabilityId = compensationAction.CapabilityId,
                Arguments = compensationAction.Arguments,
                RequestingModuleIdentity = ModuleIdentity.WorkflowRuntime,
                CorrelationId = corr,
                IsAttendedSession = false
            });

            if (auth.Outcome != AuthorizationOutcome.Authorized || auth.Token is null)
            {
                _logger.LogError("[COMPENSATION] Step {StepIndex} compensation not authorized: {Reason}",
                    stepIndex, auth.DenialReason);
                compensationLog.Add(new CompensationStepResult
                {
                    StepIndex = stepIndex,
                    CapabilityId = step.CapabilityId,
                    Success = false,
                    Message = $"Authorization denied: {auth.DenialReason}",
                    Skipped = false
                });
                // Continue with other compensations even if one fails authorization
                continue;
            }

            // Execute compensation
            try
            {
                _logger.LogInformation("[COMPENSATION] Executing compensation for step {StepIndex}: {CapId}",
                    stepIndex, compensationAction.CapabilityId.Value);

                var result = await _invoke.InvokeAsync(
                    compensationAction.CapabilityId,
                    compensationAction.Arguments,
                    auth.Token,
                    corr,
                    cancellationToken: ct);

                if (result.Outcome == CapabilityResultOutcome.Success)
                {
                    _logger.LogInformation("[COMPENSATION] Step {StepIndex} compensated successfully", stepIndex);
                    compensationLog.Add(new CompensationStepResult
                    {
                        StepIndex = stepIndex,
                        CapabilityId = step.CapabilityId,
                        Success = true,
                        Message = "Compensated successfully",
                        Skipped = false
                    });
                }
                else
                {
                    _logger.LogError("[COMPENSATION] Step {StepIndex} compensation failed: {Message}",
                        stepIndex, result.FailureMessage);
                    compensationLog.Add(new CompensationStepResult
                    {
                        StepIndex = stepIndex,
                        CapabilityId = step.CapabilityId,
                        Success = false,
                        Message = $"Compensation failed: {result.FailureMessage}",
                        Skipped = false
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[COMPENSATION] Step {StepIndex} compensation threw exception", stepIndex);
                compensationLog.Add(new CompensationStepResult
                {
                    StepIndex = stepIndex,
                    CapabilityId = step.CapabilityId,
                    Success = false,
                    Message = $"Exception: {ex.Message}",
                    Skipped = false
                });
            }
        }

        // Persist compensation result
        await PersistCompensationLogAsync(runId, compensationLog, reason, ct);

        // Determine overall result
        var failed = compensationLog.Where(r => !r.Success && !r.Skipped).ToList();
        if (failed.Count == 0)
        {
            _logger.LogInformation("[COMPENSATION] Run {RunId} fully compensated", runId);
            return CompensationResult.Success(compensationLog);
        }
        else
        {
            _logger.LogWarning("[COMPENSATION] Run {RunId} partial compensation: {FailCount} steps failed",
                runId, failed.Count);
            return CompensationResult.Partial(compensationLog,
                $"{failed.Count} compensation step(s) failed");
        }
    }

    /// <summary>
    /// Get compensation action for a given capability and original arguments.
    /// Maps original operation to its undo operation.
    /// </summary>
    private CompensationAction? GetCompensationAction(CapabilityId capabilityId, object arguments)
    {
        // Map each compensable capability to its compensation action
        // This uses the capability taxonomy to determine the inverse operation

        return capabilityId.Value switch
        {
            // FILE operations
            "CAP-FILE-003" => CompensateMoveFile(arguments),      // MoveFile -> Move back
            "CAP-FILE-004" => CompensateDeleteFile(arguments),    // DeleteFile -> Restore (if backed up)
            "CAP-FILE-005" => CompensateCreateFolder(arguments),  // CreateFolder -> Delete folder
            "CAP-FILE-006" => CompensateDeleteFolder(arguments),  // DeleteFolder -> Restore (if backed up)
            "CAP-FILE-009" => CompensateCreateFile(arguments),    // CreateFile -> Delete file
            "CAP-FILE-010" => CompensateRenameFile(arguments),    // RenameFile -> Rename back

            // Add more compensable capabilities as needed
            _ => null
        };
    }

    private CompensationAction CompensateMoveFile(object arguments)
    {
        // MoveFile compensation: Move back to original location
        var args = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(arguments)) ?? new();
        
        var sourcePath = args.GetValueOrDefault("sourcePath")?.ToString();
        var destinationPath = args.GetValueOrDefault("destinationPath")?.ToString();

        return new CompensationAction
        {
            CapabilityId = CapabilityId.MoveFile,
            Arguments = new Dictionary<string, object>
            {
                ["sourcePath"] = destinationPath ?? "",
                ["destinationPath"] = sourcePath ?? ""
            }
        };
    }

    private CompensationAction CompensateCreateFolder(object arguments)
    {
        // CreateFolder compensation: Delete the created folder
        var args = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(arguments)) ?? new();
        
        var path = args.GetValueOrDefault("path")?.ToString() ?? "";

        return new CompensationAction
        {
            CapabilityId = CapabilityId.DeleteFolder,
            Arguments = new Dictionary<string, object>
            {
                ["path"] = path,
                ["recursive"] = true
            }
        };
    }

    private CompensationAction CompensateCreateFile(object arguments)
    {
        // CreateFile compensation: Delete the created file
        var args = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(arguments)) ?? new();
        
        var path = args.GetValueOrDefault("path")?.ToString() ?? "";

        return new CompensationAction
        {
            CapabilityId = CapabilityId.DeleteFile,
            Arguments = new Dictionary<string, object>
            {
                ["path"] = path
            }
        };
    }

    private CompensationAction CompensateRenameFile(object arguments)
    {
        // RenameFile compensation: Rename back to original name
        var args = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(arguments)) ?? new();
        
        var oldPath = args.GetValueOrDefault("oldPath")?.ToString();
        var newPath = args.GetValueOrDefault("newPath")?.ToString();

        return new CompensationAction
        {
            CapabilityId = CapabilityId.RenameFile,
            Arguments = new Dictionary<string, object>
            {
                ["oldPath"] = newPath ?? "",
                ["newPath"] = oldPath ?? ""
            }
        };
    }

    private CompensationAction? CompensateDeleteFile(object arguments)
    {
        // DeleteFile compensation: Restore from backup/trash (if available)
        // This requires a backup system which is not yet implemented
        // For now, mark as not compensable
        return null;
    }

    private CompensationAction? CompensateDeleteFolder(object arguments)
    {
        // DeleteFolder compensation: Restore from backup (if available)
        // This requires a backup system which is not yet implemented
        // For now, mark as not compensable
        return null;
    }

    private async Task<WorkflowRunState?> GetWorkflowStateAsync(Guid runId, CancellationToken ct)
    {
        WorkflowRunState? result = null;
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT definition_id, status, current_step_index, suspension_reason, completed_at
                FROM workflow_runs WHERE id=@id
                """;
            cmd.Parameters.AddWithValue("@id", runId.ToString());
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                result = new WorkflowRunState
                {
                    RunId = runId,
                    DefinitionId = reader.GetString(0),
                    Status = Enum.Parse<WorkflowRunStatus>(reader.GetString(1)),
                    CurrentStepIndex = reader.GetInt32(2),
                    SuspensionReason = reader.IsDBNull(3) ? null : reader.GetString(3),
                    CompletedAt = reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4))
                };
            }
        }, ct);
        return result;
    }

    private async Task PersistCompensationLogAsync(
        Guid runId,
        List<CompensationStepResult> log,
        string reason,
        CancellationToken ct)
    {
        var logJson = JsonSerializer.Serialize(log);
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO workflow_compensation_log
                    (run_id, compensation_reason, compensation_log_json, compensated_at)
                VALUES
                    (@runId, @reason, @log, @at)
                """;
            cmd.Parameters.AddWithValue("@runId", runId.ToString());
            cmd.Parameters.AddWithValue("@reason", reason);
            cmd.Parameters.AddWithValue("@log", logJson);
            cmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }
}

/// <summary>
/// Compensation action representing the inverse of an original capability invocation.
/// </summary>
public sealed record CompensationAction
{
    public required CapabilityId CapabilityId { get; init; }
    public required object Arguments { get; init; }
}

/// <summary>
/// Result of compensating a single workflow step.
/// </summary>
public sealed record CompensationStepResult
{
    public required int StepIndex { get; init; }
    public required CapabilityId CapabilityId { get; init; }
    public required bool Success { get; init; }
    public required string Message { get; init; }
    public required bool Skipped { get; init; }
}

/// <summary>
/// Overall result of workflow compensation.
/// </summary>
public sealed record CompensationResult
{
    public required CompensationOutcome Outcome { get; init; }
    public required List<CompensationStepResult> StepResults { get; init; }
    public required string Message { get; init; }

    public static CompensationResult Success(List<CompensationStepResult> steps) => new()
    {
        Outcome = CompensationOutcome.Success,
        StepResults = steps,
        Message = "All steps compensated successfully"
    };

    public static CompensationResult Partial(List<CompensationStepResult> steps, string message) => new()
    {
        Outcome = CompensationOutcome.Partial,
        StepResults = steps,
        Message = message
    };

    public static CompensationResult Failure(string message) => new()
    {
        Outcome = CompensationOutcome.Failure,
        StepResults = new List<CompensationStepResult>(),
        Message = message
    };
}

public enum CompensationOutcome
{
    Success,   // All compensations succeeded
    Partial,   // Some compensations failed
    Failure    // Compensation could not be attempted
}
