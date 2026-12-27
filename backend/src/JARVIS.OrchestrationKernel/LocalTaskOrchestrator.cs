using System.Globalization;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// IFC-TP-03 — ITaskOrchestrator implementation.
/// Single sequential execution engine for ALL plan types (AI-generated, deterministic, compound).
/// AI planning has ENDED — this runs entirely locally with no further AI calls.
/// </summary>
internal sealed class LocalTaskOrchestrator : ITaskOrchestrator
{
    private readonly IInvokeCapability _capabilityDispatcher;
    private readonly IExecutionPlanValidator _planValidator;
    private readonly IAuthorizationGate _authorizationGate;
    private readonly IAuthorizeExecution _policy;
    private readonly ICapabilityRegistry _capabilityRegistry;
    private readonly IPlanPersistence _planPersistence;
    private readonly IVerificationEngine _verificationEngine;
    private readonly ILogger<LocalTaskOrchestrator> _logger;

    public LocalTaskOrchestrator(
        IInvokeCapability capabilityDispatcher,
        IExecutionPlanValidator planValidator,
        IAuthorizationGate authorizationGate,
        IAuthorizeExecution policy,
        ICapabilityRegistry capabilityRegistry,
        IPlanPersistence planPersistence,
        IVerificationEngine verificationEngine,
        ILogger<LocalTaskOrchestrator> logger)
    {
        _capabilityDispatcher = capabilityDispatcher;
        _planValidator = planValidator;
        _authorizationGate = authorizationGate;
        _policy = policy;
        _capabilityRegistry = capabilityRegistry;
        _planPersistence = planPersistence;
        _verificationEngine = verificationEngine;
        _logger = logger;
    }

    /// <summary>Reads / brings forward the window in front (replaced in tests).</summary>
    internal IForegroundWindow ForegroundWindow { get; set; } = new Win32ForegroundWindow();

    /// <summary>How long to wait for a launched app's window before typing into it.</summary>
    internal TimeSpan LaunchedWindowTimeout { get; set; } = TimeSpan.FromSeconds(6);

    public IAsyncEnumerable<PlanExecutionUpdate> ExecuteAsync(
        ExecutionPlan plan,
        Guid sessionId,
        CorrelationId correlationId,
        bool isAttendedSession,
        bool planPreApproved = false,
        string? approvedPlanFingerprint = null,
        CancellationToken ct = default) =>
        ExecutePlanAsync(plan, sessionId, correlationId, isAttendedSession, planPreApproved, approvedPlanFingerprint, null, ct);

    internal async IAsyncEnumerable<PlanExecutionUpdate> ExecutePlanAsync(
        ExecutionPlan plan, Guid sessionId, CorrelationId correlationId, bool isAttendedSession,
        bool planPreApproved, string? approvedPlanFingerprint,
        Func<AuthorizationRequest, AuthorizationDecision, CancellationToken, Task<AuthorizationDecision>>? confirm,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var planId = plan.PlanId; // Capture for closures
        var stepResults = new List<StepExecutionResult>();
        var run = new ExecutionRun(new ExecutionTargets(ForegroundWindow, LaunchedWindowTimeout));

        if (planPreApproved)
            plan = PlanFingerprint.Snapshot(plan);
        _logger.LogInformation("[LocalTaskOrchestrator] Starting execution of plan {PlanId}", plan.PlanId);

        // Persist initial plan state. Persistence records execution; it never gates it.
        await SaveAsyncSafely(plan, PlanExecutionState.Validating, ct);

        // 1. VALIDATION PHASE
        yield return new PlanExecutionUpdate
        {
            CorrelationId = correlationId,
            State = PlanExecutionState.Validating,
            Timestamp = DateTimeOffset.UtcNow,
            StatusMessage = "Validating execution plan..."
        };

        var validationResult = _planValidator.Validate(plan);
        if (validationResult.Outcome == ExecutionPlanValidationOutcome.Invalid)
        {
            yield return CreateFailureUpdate(correlationId, plan, stepResults, startedAt, 
                $"Plan validation failed: {string.Join("; ", validationResult.Errors)}");
            yield break;
        }

        // A plan the user already approved (TurnOrchestrator's plan prompt) must not stop
        // here a second time; the approval is enforced via the fingerprint check below.
        if (validationResult.Outcome == ExecutionPlanValidationOutcome.RequiresConfirmation && (!isAttendedSession || !planPreApproved))
        {
            yield return new PlanExecutionUpdate
            {
                CorrelationId = correlationId,
                State = PlanExecutionState.Authorizing,
                Timestamp = DateTimeOffset.UtcNow,
                StatusMessage = "Plan requires confirmation",
                FinalResult = new ExecutionPlanResult
                {
                    PlanId = plan.PlanId,
                    Status = ExecutionPlanStatus.RequiresReconciliation,
                    StepResults = stepResults,
                    StartedAt = startedAt,
                    CompletedAt = DateTimeOffset.UtcNow,
                    TerminationReason = "Requires user confirmation",
                    // A terminal update must carry its own reply: StepResults is empty here,
                    // so any composer that falls back on it would otherwise announce success.
                    FinalResponse = "I didn't run the plan: it still needs your approval."
                }
            };
            yield break;
        }

        // 2. AUTHORIZATION PHASE — always runs. The gate no longer makes its own risk decision;
        // it asks the canonical policy, so skipping it when its own copy of the rules would have
        // granted (Low/Medium plans) would skip the one policy that actually governs steps.
        var grantedStepIndices = new HashSet<int>();

        {
            yield return new PlanExecutionUpdate
            {
                CorrelationId = correlationId,
                State = PlanExecutionState.Authorizing,
                Timestamp = DateTimeOffset.UtcNow,
                StatusMessage = "Requesting authorization..."
            };

            var authResult = await _authorizationGate.RequestAsync(
                new PlanAuthorizationRequest
                {
                    PlanId = plan.PlanId,
                    CorrelationId = correlationId,
                    SessionId = sessionId,
                    RiskTier = plan.MaxRiskTier,
                    Steps = plan.Steps.Select(s => new CapabilityAuthorizationStep
                    {
                        CapabilityId = s.CapabilityId,
                        // Registered risk is authoritative; the declared tier is only what the plan
                        // claims and is already cross-checked by ExecutionPlanValidator.
                        RiskTier = RegisteredRisk(s.CapabilityId),
                        Arguments = s.Arguments
                    }).ToList(),
                    IsAttended = isAttendedSession,
                    PlanPreApproved = planPreApproved,
                    ApprovedPlanFingerprint = approvedPlanFingerprint,
                    Plan = plan
                }, ct);

            if (!authResult.Granted)
            {
                yield return CreateFailureUpdate(correlationId, plan, stepResults, startedAt, 
                    $"Authorization denied: {authResult.Reason}");
                yield break;
            }

            // Track granted steps by index — a capability id shared by two steps must not
            // make approving one step approve the other.
            if (authResult.GrantedSteps != null)
            {
                foreach (var granted in authResult.GrantedSteps)
                {
                    if (int.TryParse(granted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var grantedIndex))
                        grantedStepIndices.Add(grantedIndex);
                }
            }
        }

        // 3. EXECUTION PHASE
        yield return new PlanExecutionUpdate
        {
            CorrelationId = correlationId,
            State = PlanExecutionState.Executing,
            Timestamp = DateTimeOffset.UtcNow,
            StatusMessage = "Executing plan..."
        };

        await SaveAsyncSafely(plan, PlanExecutionState.Executing, ct);

        for (int stepIndex = 0; stepIndex < plan.Steps.Count; stepIndex++)
        {
            ct.ThrowIfCancellationRequested();

            var step = plan.Steps[stepIndex];
            
            // Check if we should skip this step due to previous failure
            if (TaskOutputBindings.Dependencies(step).Any(id => !run.CompletedOutputs.Contains(id)))
            {
                yield return CreateSkippedUpdate(correlationId, stepIndex, step, stepResults, startedAt, 
                    "A required earlier step did not complete.");
                continue;
            }

            // Resolve arguments from previous step outputs
            var resolved = TaskOutputBindings.TryBind(step, run.Outputs, out var resolvedArgs, out var bindingError);

            if (resolved && plan.IsAiGenerated && step.CapabilityId == CapabilityId.CancelSchedule &&
                (step.ForEach is not null || !JARVIS.Understanding.ReminderCommandParser.IsCancellationScopePreserved(plan.OriginalRequest, resolvedArgs)))
            {
                resolved = false;
                bindingError = "I couldn't verify which reminders you asked to cancel.";
            }
            if (resolved && plan.IsAiGenerated && IsMemoryWrite(step.CapabilityId) &&
                JARVIS.Understanding.DeterministicCommandMatcher.HasRestrictedMemoryLifetime(plan.OriginalRequest))
            {
                resolved = false;
                bindingError = "Temporary storage needs a directly scoped memory request.";
            }
            var stepResult = resolved
                ? await ExecuteBoundStepAsync(step, stepIndex, resolvedArgs, run.Outputs, correlationId, sessionId, planId, isAttendedSession,
                    planPreApproved && grantedStepIndices.Contains(stepIndex), confirm, run.Targets, ct)
                : StepResult(step, resolvedArgs, CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    bindingError ?? "Unable to resolve step arguments."), DateTimeOffset.UtcNow);
            stepResults.Add(stepResult);
            run.Record(step, stepResult, _logger);

            // Yield step completion update
            yield return new PlanExecutionUpdate
            {
                CorrelationId = correlationId,
                State = stepResult.Status == StepExecutionStatus.Completed 
                    ? PlanExecutionState.StepCompleted 
                    : PlanExecutionState.StepFailed,
                Timestamp = DateTimeOffset.UtcNow,
                CurrentStepIndex = stepIndex,
                StatusMessage = stepResult.Status == StepExecutionStatus.Completed
                    ? $"Step {stepIndex + 1}/{plan.Steps.Count} completed"
                    : $"Step {stepIndex + 1}/{plan.Steps.Count} failed: {stepResult.ErrorMessage}",
                StepResult = stepResult
            };

            // Persist progress
            try
            {
                await _planPersistence.SaveStepResultAsync(plan.PlanId, stepResult, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Persistence is a record of execution; it must never abort the plan itself.
                _logger.LogWarning("[LocalTaskOrchestrator] Could not persist result of step {StepIndex}: {ErrorType}",
                    stepIndex, ex.GetType().Name);
            }

            // Handle failure
            if (stepResult.Status == StepExecutionStatus.Failed)
            {
                var shouldContinue = step.FailurePolicy == StepFailurePolicy.ContinueOnFailure;
                if (!shouldContinue)
                {
                    yield return CreateFailureUpdate(correlationId, plan, stepResults, startedAt, 
                        $"Step {stepIndex + 1} failed: {stepResult.ErrorMessage}");
                    yield break;
                }
            }

        }

        // 4. COMPOSITION PHASE
        yield return new PlanExecutionUpdate
        {
            CorrelationId = correlationId,
            State = PlanExecutionState.Composing,
            Timestamp = DateTimeOffset.UtcNow,
            StatusMessage = "Composing final response..."
        };

        var finalResult = BuildFinalResult(plan, stepResults, startedAt);
        await SaveAsyncSafely(plan, MapToPlanExecutionState(finalResult.Status), ct);

        yield return new PlanExecutionUpdate
        {
            CorrelationId = correlationId,
            State = MapToPlanExecutionState(finalResult.Status),
            Timestamp = DateTimeOffset.UtcNow,
            FinalResult = finalResult,
            AssistantTextFragment = finalResult.FinalResponse
        };
    }

    /// <summary>Verified outputs and the input target are scoped to one execution plan.</summary>
    internal sealed class ExecutionRun(ExecutionTargets? targets)
    {
        public ExecutionTargets? Targets { get; } = targets;
        public Dictionary<string, object> Outputs { get; } = new(StringComparer.Ordinal);
        public HashSet<string> CompletedOutputs { get; } = new(StringComparer.Ordinal);

        public void Record(ExecutionStep step, StepExecutionResult result, ILogger logger)
        {
            if (result.Status != StepExecutionStatus.Completed) return;
            var id = TaskOutputBindings.Id(step);
            CompletedOutputs.Add(id);
            if (result.CapabilityResult?.OutputPayload is { } payload)
            {
                try { Outputs[id] = JsonSerializer.SerializeToElement(payload); }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    logger.LogWarning("Output of step {StepId} could not be bound to later arguments", id);
                }
            }
            foreach (var output in step.ProducesOutputs)
                if (TaskOutputBindings.TrySelect(Outputs, new StepInputBinding(output.Name, id, output.Name), out _))
                    CompletedOutputs.Add(output.Name);
        }
    }

    internal sealed class ExecutionTargets(IForegroundWindow foreground, TimeSpan timeout)
    {
        private (DateTime Started, string[] Names, int? ProcessId, bool FileAssociation)? _launched;
        private IntPtr _inputWindow;
        public bool InputTargetStillCurrent => _inputWindow == IntPtr.Zero || foreground.Current().Handle == _inputWindow;
        private bool _launchRequested;
        private bool _launchedWindowSeen;
        public TimeSpan WaitTime { get; private set; }

        public void PrepareLaunch(CapabilityId id)
        {
            if (id != CapabilityId.LaunchApplication && id != CapabilityId.OpenFile) return;
            _launchRequested = true;
            _launchedWindowSeen = false;
            _launched = null;
        }

        public async Task<bool> WaitForInputTargetAsync(CapabilityId id, CancellationToken ct)
        {
            _inputWindow = IntPtr.Zero;
            if (StepReferences.IsWindowCommand(id) || id == CapabilityId.TakeScreenshot)
            {
                await WaitForLaunchedWindowAsync(ct);
                return true;
            }
            if (!_launchRequested || (id != CapabilityId.TypeText && id != CapabilityId.SendKeyboardShortcut &&
                id != CapabilityId.SendKeystrokes))
                return true;

            if (_launched is not { } launch) return false;
            var started = DateTimeOffset.UtcNow;
            try
            {
                _inputWindow = await LaunchedWindowWaiter.WaitAsync(foreground, launch.Started, launch.Names, timeout,
                    ct, launch.ProcessId, launch.FileAssociation);
                _launchedWindowSeen |= _inputWindow != IntPtr.Zero;
                return _inputWindow != IntPtr.Zero;
            }
            finally
            {
                WaitTime += DateTimeOffset.UtcNow - started;
            }
        }

        /// <summary>
        /// Before the first window command after a launch: waits until that app's window is there. If it
        /// never shows, the command still runs and reports for itself that it found no such window.
        /// </summary>
        private async Task WaitForLaunchedWindowAsync(CancellationToken ct)
        {
            if (_launchedWindowSeen || _launched is not { } launch) return;
            var started = DateTimeOffset.UtcNow;
            try
            {
                await LaunchedWindowWaiter.WaitAsync(foreground, launch.Started, launch.Names, timeout,
                    ct, launch.ProcessId, launch.FileAssociation);
                _launchedWindowSeen = true;
            }
            finally
            {
                WaitTime += DateTimeOffset.UtcNow - started;
            }
        }

        public void Record(CapabilityId id, IReadOnlyDictionary<string, object> arguments, object? output, DateTime started)
        {
            if (id != CapabilityId.LaunchApplication && id != CapabilityId.OpenFile) return;
            _launched = (started, new[]
            {
                PayloadValue(output, "target"), PayloadValue(output, "path"),
                arguments.TryGetValue("appIdentifier", out var app) ? app?.ToString() : null
            }.OfType<string>().ToArray(),
                output?.GetType().GetProperty("pid")?.GetValue(output) as int?, id == CapabilityId.OpenFile);
        }
    }

    /// <summary>Risk tier the registry declares for a capability; unknown capabilities are Critical.</summary>
    private RiskTier RegisteredRisk(CapabilityId capabilityId) =>
        _capabilityRegistry.TryGetMetadata(capabilityId, out var metadata) && metadata is not null
            ? metadata.RiskTier
            : RiskTier.Critical;

    /// <summary>A text value from a capability payload (dictionary or object), or null.</summary>
    private static string? PayloadValue(object? payload, string name)
    {
        if (payload is null || payload is string) return null;
        if (payload is IDictionary<string, object> dict)
            return dict.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value as string;
        try
        {
            return payload.GetType().GetProperty(name,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.IgnoreCase)?.GetValue(payload) as string;
        }
        catch { return null; }
    }

    private async Task<StepExecutionResult> ExecuteBoundStepAsync(
        ExecutionStep step, int stepIndex, Dictionary<string, object> arguments, IReadOnlyDictionary<string, object> outputs,
        CorrelationId correlationId, Guid sessionId, string planId, bool attended, bool approved,
        Func<AuthorizationRequest, AuthorizationDecision, CancellationToken, Task<AuthorizationDecision>>? confirm,
        ExecutionTargets? targets, CancellationToken ct)
    {
        Task<AuthorizationDecision> Authorize(AuthorizationRequest request, CancellationToken token)
        {
            var decision = _policy.Authorize(request);
            // A pre-approved step only skips the CONFIRMATION the user already gave at plan level.
            // It must never turn a policy denial into an authorization, and never grant a step the
            // gate did not mark granted by index. Bound values still need their own decision
            // because their concrete contents were unknown at approval time, and so do clicks.
            if (approved && attended && decision.Outcome == AuthorizationOutcome.RequiresConfirmation &&
                step.InputBindings.Count == 0 && step.ForEach is null &&
                !(_capabilityRegistry.TryGetMetadata(step.CapabilityId, out var metadata) &&
                  (metadata?.ConfirmEachUse == true || metadata?.RiskTier == RiskTier.Critical)))
                decision = AuthorizationDecision.Authorized(_policy.IssuePreApprovedToken(
                    request.CapabilityId, request.Arguments, request.RequestingModuleIdentity, request.CorrelationId));
            return attended && decision.Outcome == AuthorizationOutcome.RequiresConfirmation && confirm is not null
                ? confirm(request, decision, token)
                : Task.FromResult(decision);
        }

        var key = step.IdempotencyKey ?? $"{planId}-{TaskOutputBindings.Id(step)}";
        if (step.ForEach is not { } each)
            return await ExecuteResolvedStepAsync(step, arguments, correlationId, attended, _capabilityDispatcher,
                Authorize, _verificationEngine, ct, key, outputs, targets: targets, sessionId: sessionId);

        if (!TaskOutputBindings.TrySelect(outputs, each, out var collection) || collection.ValueKind != JsonValueKind.Array)
            return StepResult(step, arguments, CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"Step '{each.SourceStepId}' did not produce an array at '{each.OutputPath}'."), DateTimeOffset.UtcNow);

        // File search exposes at most 100 results. Reject a larger bound collection
        // before authorizing or dispatching any item, rather than silently truncating it.
        if (collection.GetArrayLength() > 100)
            return StepResult(step, arguments, CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "The collection exceeds the 100-item limit. Narrow the selection and try again."), DateTimeOffset.UtcNow);

        var started = DateTimeOffset.UtcNow;
        var iterations = new List<StepExecutionResult>();
        var itemBindings = step.InputBindings.Where(binding => binding.UseCurrentItem).ToArray();
        try
        {
            foreach (var item in collection.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var itemArguments = new Dictionary<string, object>(arguments, StringComparer.OrdinalIgnoreCase)
                {
                    [each.Argument] = TaskOutputBindings.ArgumentValue(item)
                };
                foreach (var binding in itemBindings)
                {
                    if (TaskOutputBindings.TryAssign(binding, item, outputs, itemArguments, out var error))
                        continue;
                    var failure = StepResult(step, itemArguments,
                        CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, error!), started);
                    iterations.Add(failure);
                    return failure with { Iterations = iterations };
                }
                var result = await ExecuteResolvedStepAsync(step, itemArguments, correlationId, attended, _capabilityDispatcher,
                    Authorize, _verificationEngine, ct, $"{key}-{iterations.Count}", outputs, targets: targets, sessionId: sessionId);
                iterations.Add(result);
                if (result.Status != StepExecutionStatus.Completed)
                    return result with { Iterations = iterations };
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested && iterations.Count > 0)
        {
            var note = $"Cancelled after completing {iterations.Count} of {collection.GetArrayLength()} collection items.";
            if (ex is StartedActionCanceledException) note += " " + ex.Message;
            throw new StartedActionCanceledException(note, ct);
        }

        return StepResult(step, arguments,
            CapabilityResult.Success(iterations.Select(item => item.CapabilityResult!.OutputPayload).ToArray()),
            started) with
        {
            Iterations = iterations,
            VerificationStatus = iterations.Count > 0 && iterations.All(item =>
                item.VerificationStatus == StepVerificationStatus.IndependentlyVerified)
                ? StepVerificationStatus.IndependentlyVerified : StepVerificationStatus.HandlerReported
        };
    }

    internal static async Task<StepExecutionResult> ExecuteInteractiveStepAsync(
        ExecutionPlan plan, ExecutionRun run, CorrelationId correlationId, Guid sessionId, bool attended,
        IInvokeCapability dispatcher, Func<AuthorizationRequest, CancellationToken, Task<AuthorizationDecision>> authorize,
        IVerificationEngine? verifier, ILogger logger, Func<CancellationToken, Task> beforeDispatch, CancellationToken ct,
        string? sourceClause = null)
    {
        // The interactive producer appends the next classified step after seeing prior outcomes.
        var step = plan.Steps[^1];
        if (!TaskOutputBindings.TryBind(step, run.Outputs, out var arguments, out var error))
            return StepResult(step, arguments, CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                error ?? "Unable to resolve step arguments."), DateTimeOffset.UtcNow);

        if (IsMemoryWrite(step.CapabilityId) &&
            JARVIS.Understanding.DeterministicCommandMatcher.HasRestrictedMemoryLifetime(sourceClause ?? plan.OriginalRequest) &&
            (step.CapabilityId != CapabilityId.CreateQuickNote ||
             !arguments.Any(arg => arg.Key.Equals("sessionOnly", StringComparison.OrdinalIgnoreCase) && arg.Value is true)))
            return StepResult(step, arguments, CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                "I couldn't verify temporary storage for that note."), DateTimeOffset.UtcNow);

        var result = await ExecuteResolvedStepAsync(step, arguments, correlationId, attended, dispatcher, authorize,
            verifier, ct, outputs: run.Outputs, beforeDispatch: beforeDispatch, targets: run.Targets, sessionId: sessionId);
        run.Record(step, result, logger);
        return result;
    }

    private static bool IsMemoryWrite(CapabilityId capability) =>
        capability == CapabilityId.CreateQuickNote || capability == CapabilityId.CaptureClipboardNote;

    // Session notes are reachable only through the session that wrote them: every memory
    // capability that can show, write, delete or correct one needs the turn's session.
    internal static IReadOnlyDictionary<string, object> ScopeToSession(
        CapabilityId capability, IReadOnlyDictionary<string, object> arguments, Guid sessionId)
    {
        if (capability != CapabilityId.RecallMemory && capability != CapabilityId.CreateQuickNote &&
            capability != CapabilityId.DeleteMemory && capability != CapabilityId.CorrectMemory)
            return arguments;
        var scoped = new Dictionary<string, object>(arguments, StringComparer.OrdinalIgnoreCase)
        {
            ["sessionId"] = sessionId
        };
        return scoped;
    }

    private static async Task<StepExecutionResult> ExecuteResolvedStepAsync(
        ExecutionStep step, IReadOnlyDictionary<string, object> arguments, CorrelationId correlationId, bool attended,
        IInvokeCapability dispatcher, Func<AuthorizationRequest, CancellationToken, Task<AuthorizationDecision>> authorize,
        IVerificationEngine? verifier, CancellationToken ct, string? idempotencyKey = null,
        IReadOnlyDictionary<string, object>? outputs = null, Func<CancellationToken, Task>? beforeDispatch = null,
        ExecutionTargets? targets = null, Guid sessionId = default)
    {
        var started = DateTimeOffset.UtcNow;
        ct.ThrowIfCancellationRequested();
        arguments = ScopeToSession(step.CapabilityId, arguments, sessionId);
        // Checked on the final values (literals, bound outputs, the current item) before the user is asked
        // to approve anything. The dispatcher checks again, whoever the caller is.
        if ((dispatcher as ICapabilityArgumentValidation)?.ValidateArguments(step.CapabilityId, arguments) is { } invalid)
            return StepResult(step, arguments, invalid, started);
        targets?.PrepareLaunch(step.CapabilityId);
        var decision = await authorize(new AuthorizationRequest
        {
            CapabilityId = step.CapabilityId,
            Arguments = arguments,
            RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
            CorrelationId = correlationId,
            IsAttendedSession = attended,
            SessionId = sessionId
        }, ct);
        ct.ThrowIfCancellationRequested();

        if (decision.Outcome != AuthorizationOutcome.Authorized || decision.Token is null)
            return StepResult(step, arguments, CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                decision.DenialReason ?? "Authorization denied"), started);

        if (targets is not null && !await targets.WaitForInputTargetAsync(step.CapabilityId, ct))
            return StepResult(step, arguments, CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                "The requested window did not come to the front. I stopped before sending input."), started);

        var launchedAt = DateTime.Now;
        if (beforeDispatch is not null)
            await beforeDispatch(ct);
        if (targets?.InputTargetStillCurrent == false)
            return StepResult(step, arguments, CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                "The active window changed. I stopped before sending input."), started);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(step.Timeout);
        CapabilityResult result;
        try
        {
            result = await dispatcher.InvokeAsync(step.CapabilityId, arguments, decision.Token,
                correlationId, idempotencyKey, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            result = CapabilityResult.Failure(CapabilityFailureCause.Unknown, "The capability timed out.");
        }
        // F35: the user's cancel can arrive after the action began. Say so instead of a bare "cancelled".
        if (ct.IsCancellationRequested && result.Outcome == CapabilityResultOutcome.Indeterminate)
            throw new StartedActionCanceledException(
                "Cancelled, but the action had already started and part of it may have happened. Check before trying again.", ct);
        if (ct.IsCancellationRequested && step.IdempotencyClass == IdempotencyClass.NonIdempotent &&
            result.Outcome is CapabilityResultOutcome.Success or CapabilityResultOutcome.PartialSuccess)
            throw new StartedActionCanceledException("You cancelled, but the action had already been carried out.", ct);
        ct.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested && result.Outcome == CapabilityResultOutcome.Failure)
            result = step.IdempotencyClass == IdempotencyClass.NonIdempotent
                ? CapabilityResult.Indeterminate("The capability timed out. Check whether the action took effect before retrying.")
                : CapabilityResult.Failure(CapabilityFailureCause.Unknown, "The capability timed out.");
        var completed = StepResult(step, arguments, result, started);

        if (completed.Status == StepExecutionStatus.Completed && verifier is not null)
        {
            var verification = await verifier.VerifyAsync(step, completed, outputs ?? new Dictionary<string, object>(), ct);
            if (verification.Status == StepVerificationStatus.Unverified)
                return completed with
                {
                    Status = StepExecutionStatus.Failed,
                    VerificationStatus = StepVerificationStatus.Unverified,
                    ErrorMessage = verification.FailureReason ?? "The result could not be verified."
                };
            if (verification.Status == StepVerificationStatus.IndependentlyVerified)
                completed = completed with { VerificationStatus = verification.Status };
        }
        if (completed.Status == StepExecutionStatus.Completed)
            targets?.Record(step.CapabilityId, arguments, result.OutputPayload, launchedAt);
        return completed;
    }

    private static StepExecutionResult StepResult(ExecutionStep step, IReadOnlyDictionary<string, object> arguments,
        CapabilityResult result, DateTimeOffset started)
    {
        var finished = DateTimeOffset.UtcNow;
        return new StepExecutionResult
        {
            StepIndex = step.StepIndex,
            StepId = TaskOutputBindings.Id(step),
            CapabilityId = step.CapabilityId,
            Status = result.Outcome == CapabilityResultOutcome.Success ? StepExecutionStatus.Completed : StepExecutionStatus.Failed,
            CapabilityResult = result,
            VerificationStatus = result.Outcome switch
            {
                CapabilityResultOutcome.Success => StepVerificationStatus.HandlerReported,
                CapabilityResultOutcome.Indeterminate => StepVerificationStatus.Unverified,
                _ => StepVerificationStatus.NotAssessed
            },
            ErrorMessage = result.Outcome switch
            {
                CapabilityResultOutcome.Indeterminate => $"The result needs reconciliation. {result.ReconciliationGuidance}",
                CapabilityResultOutcome.PartialSuccess => result.CompensationRequired ?? "Only part of the action completed.",
                _ => result.FailureMessage
            },
            Duration = finished - started,
            StartedAt = started,
            CompletedAt = finished,
            ResolvedArguments = arguments
        };
    }

    /// <summary>Persists without letting a storage failure abort the plan it is recording.</summary>
    private async Task SaveAsyncSafely(ExecutionPlan plan, PlanExecutionState state, CancellationToken ct)
    {
        try
        {
            await _planPersistence.SaveAsync(plan, state, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("[LocalTaskOrchestrator] Could not persist plan {PlanId} state {State}: {ErrorType}",
                plan.PlanId, state, ex.GetType().Name);
        }
    }

    private ExecutionPlanResult BuildFinalResult(
        ExecutionPlan plan,
        List<StepExecutionResult> stepResults,
        DateTimeOffset startedAt)
    {
        var completedAt = DateTimeOffset.UtcNow;
        var completedCount = stepResults.Count(r => r.Status == StepExecutionStatus.Completed);
        var failedCount = stepResults.Count(r => r.Status == StepExecutionStatus.Failed);

        // Skipped and unrecorded steps are not completions: a plan is Completed only when
        // every step it declares was recorded as completed. Any other shortfall is a failure,
        // not a partial success, unless some work actually landed.
        var status = stepResults.Count == plan.Steps.Count && completedCount == plan.Steps.Count
            ? ExecutionPlanStatus.Completed
            : HasCompletedWork(stepResults) ? ExecutionPlanStatus.PartialSuccess
            : ExecutionPlanStatus.Failed;

        var result = new ExecutionPlanResult
        {
            PlanId = plan.PlanId,
            Status = status,
            StepResults = stepResults,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            CompletedStepCount = completedCount,
            FailedStepCount = failedCount,
            TerminationReason = status == ExecutionPlanStatus.Completed ? null 
                : $"Failed at step {stepResults.FindIndex(r => r.Status == StepExecutionStatus.Failed) + 1}",
            FinalResponse = string.Empty
        };
        return result with { FinalResponse = TurnOrchestrator.WithStepReplies(result, "I couldn't confirm a result.") };
    }

    private PlanExecutionUpdate CreateFailureUpdate(
        CorrelationId correlationId,
        ExecutionPlan plan,
        List<StepExecutionResult> stepResults,
        DateTimeOffset startedAt,
        string reason)
    {
        var status = HasCompletedWork(stepResults) ? ExecutionPlanStatus.PartialSuccess : ExecutionPlanStatus.Failed;
        var result = new ExecutionPlanResult
        {
            PlanId = plan.PlanId,
            Status = status,
            StepResults = stepResults,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            CompletedStepCount = stepResults.Count(r => r.Status == StepExecutionStatus.Completed),
            FailedStepCount = stepResults.Count(r => r.Status == StepExecutionStatus.Failed),
            TerminationReason = reason,
            FinalResponse = $"Failed: {reason}"
        };

        // F39: when the plan stops after some steps already ran, the user must still hear what
        // those steps did (e.g. the answer to "what time is it"), not only the failure.
        if (HasCompletedWork(stepResults))
        {
            var notRun = plan.Steps.Count - stepResults.Count;
            var stopped = notRun > 0
                ? $" I stopped there and didn't run the remaining {notRun} step{(notRun == 1 ? "" : "s")}."
                : string.Empty;
            result = result with { FinalResponse = TurnOrchestrator.WithStepReplies(result, result.FinalResponse) + stopped };
        }

        return new PlanExecutionUpdate
        {
            CorrelationId = correlationId,
            State = MapToPlanExecutionState(status),
            Timestamp = DateTimeOffset.UtcNow,
            FinalResult = result,
            AssistantTextFragment = result.FinalResponse
        };
    }

    private static bool HasCompletedWork(IEnumerable<StepExecutionResult> results) =>
        results.Any(r => r.Status == StepExecutionStatus.Completed ||
            r.Iterations?.Any(item => item.Status == StepExecutionStatus.Completed) == true);

    private PlanExecutionUpdate CreateSkippedUpdate(
        CorrelationId correlationId,
        int stepIndex,
        ExecutionStep step,
        List<StepExecutionResult> stepResults,
        DateTimeOffset startedAt,
        string reason)
    {
        var stepResult = new StepExecutionResult
        {
            StepIndex = stepIndex,
            StepId = TaskOutputBindings.Id(step),
            CapabilityId = step.CapabilityId,
            Status = StepExecutionStatus.Skipped,
            ErrorMessage = reason,
            Duration = TimeSpan.Zero,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        };
        stepResults.Add(stepResult);

        return new PlanExecutionUpdate
        {
            CorrelationId = correlationId,
            State = PlanExecutionState.StepSkipped,
            Timestamp = DateTimeOffset.UtcNow,
            CurrentStepIndex = stepIndex,
            StatusMessage = $"Step {stepIndex + 1} skipped: {reason}",
            StepResult = stepResult
        };
    }

    private static PlanExecutionState MapToPlanExecutionState(ExecutionPlanStatus status)
    {
        return status switch
        {
            ExecutionPlanStatus.Pending => PlanExecutionState.Validating,
            ExecutionPlanStatus.Validating => PlanExecutionState.Validating,
            ExecutionPlanStatus.Authorizing => PlanExecutionState.Authorizing,
            ExecutionPlanStatus.Executing => PlanExecutionState.Executing,
            ExecutionPlanStatus.Completed => PlanExecutionState.Completed,
            ExecutionPlanStatus.PartialSuccess => PlanExecutionState.PartialSuccess,
            ExecutionPlanStatus.Failed => PlanExecutionState.Failed,
            ExecutionPlanStatus.Cancelled => PlanExecutionState.Cancelled,
            ExecutionPlanStatus.RequiresReconciliation => PlanExecutionState.RequiresReconciliation,
            _ => PlanExecutionState.Validating
        };
    }
}
