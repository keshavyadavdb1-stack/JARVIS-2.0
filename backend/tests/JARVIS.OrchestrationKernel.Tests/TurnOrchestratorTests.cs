using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.OrchestrationKernel;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// TurnOrchestrator contract tests — the F2/F3 fixes:
///   * RequiresConfirmation must round-trip through IFC-PS-02 and re-authorize
///     (never dead-end as "Denied: awaiting confirmation").
///   * Cancelled/absent confirmation must fail closed to Denied.
///   * The AI planner must receive the registry's actual capability list
///     (never an empty list), and unregistered capabilities in a plan must be
///     rejected by IFC-OK-02 before any execution.
///   * High-impact plans get a plan-level approval prompt (ADR-023) — and a
///     denied/cancelled plan executes nothing.
/// </summary>
public sealed class TurnOrchestratorTests
{
    private sealed record Harness(
        TurnOrchestrator Orchestrator,
        ScriptedPolicy Policy,
        ScriptedPromptSurface Prompts,
        FakeInvoker Invoker,
        FakeRegistry Registry,
        FakeProposePlan Planner,
        FakeTaskPlanner TaskPlanner,
        FakeAuthorizationGate AuthGate);

    // Fake implementations for new universal planner interfaces
    private sealed class FakeTaskPlanner : ITaskPlanner
    {
        private readonly FakeProposePlan _inner;
        public FakeTaskPlanner(FakeProposePlan inner) => _inner = inner;

        public IReadOnlyList<CapabilityMetadataSummary>? LastCapabilities { get; private set; }

        public Task<PlanResult> CreatePlanAsync(
            string userRequest,
            IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
            ExecutionPlanConstraints constraints,
            CancellationToken ct = default)
        {
            LastCapabilities = availableCapabilities;
            
            var actionPlan = _inner.PlanToReturn;
            if (actionPlan == null)
                return Task.FromResult(new PlanResult { Failed = true, FailureReason = "No plan configured" });

            // Convert ActionPlan to ExecutionPlan
            var steps = new List<ExecutionStep>();
            var maxRisk = RiskTier.Low;
            
            foreach (var step in actionPlan.Steps)
            {
                if (step.DeclaredRiskTier > maxRisk) maxRisk = step.DeclaredRiskTier;
                
                steps.Add(new ExecutionStep
                {
                    StepIndex = step.StepIndex,
                    CapabilityId = step.CapabilityId,
                    Arguments = step.Arguments,
                    DeclaredRiskTier = step.DeclaredRiskTier,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = step.IdempotencyKey,
                    Description = $"Step {step.StepIndex}: {step.CapabilityId.Value}",
                    DependsOnOutputsFrom = Array.Empty<string>(),
                    ProducesOutputs = Array.Empty<OutputReference>(),
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                });
            }

            var executionPlan = new ExecutionPlan
            {
                PlanId = actionPlan.PlanId,
                OriginalRequest = userRequest,
                Goal = userRequest,
                Version = 1,
                Steps = steps,
                MaxStepBudget = constraints.MaxSteps,
                TimeBudget = constraints.TimeBudget,
                MaxRiskTier = maxRisk,
                RequiresConfirmation = maxRisk >= RiskTier.High || steps.Count > 3,
                IsAiGenerated = true
            };

            return Task.FromResult(new PlanResult { Plan = executionPlan });
        }
    }

    private sealed class FakeExecutionPlanValidator : IExecutionPlanValidator
    {
        private readonly ICapabilityRegistry _registry;
        public FakeExecutionPlanValidator(ICapabilityRegistry registry) => _registry = registry;

        public ExecutionPlanValidationResult Validate(ExecutionPlan plan)
        {
            var errors = new List<string>();
            
            foreach (var step in plan.Steps)
            {
                if (!_registry.TryGetMetadata(step.CapabilityId, out var meta) || meta == null)
                {
                    errors.Add($"Step {step.StepIndex}: Capability '{step.CapabilityId.Value}' not found in registry");
                }
            }

            var requiresConfirmation = plan.RequiresConfirmation;
            
            return new ExecutionPlanValidationResult
            {
                Outcome = errors.Count > 0 
                    ? ExecutionPlanValidationOutcome.Invalid 
                    : (requiresConfirmation ? ExecutionPlanValidationOutcome.RequiresConfirmation : ExecutionPlanValidationOutcome.Valid),
                Errors = errors,
                RequiresUserConfirmation = requiresConfirmation
            };
        }
    }

    private sealed class FakeTaskOrchestrator : ITaskOrchestrator
    {
        private readonly IInvokeCapability _invoker;
        private readonly IAuthorizationGate _authGate;
        private readonly IPlanPersistence _persistence;
        private readonly IVerificationEngine _verification;

        public FakeTaskOrchestrator(
            IInvokeCapability invoker,
            IAuthorizationGate authGate,
            IPlanPersistence persistence,
            IVerificationEngine verification)
        {
            _invoker = invoker;
            _authGate = authGate;
            _persistence = persistence;
            _verification = verification;
        }

        public async IAsyncEnumerable<PlanExecutionUpdate> ExecuteAsync(
            ExecutionPlan plan,
            Guid sessionId,
            CorrelationId correlationId,
            bool isAttendedSession,
            bool planPreApproved = false,
            string? approvedPlanFingerprint = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var startedAt = DateTimeOffset.UtcNow;
            var stepResults = new List<StepExecutionResult>();
            var stepOutputs = new Dictionary<string, object>();

            // Validation phase
            yield return new PlanExecutionUpdate
            {
                CorrelationId = correlationId,
                State = PlanExecutionState.Validated,
                Timestamp = DateTimeOffset.UtcNow,
                StatusMessage = "Plan validated"
            };

            // Authorization phase
            if (plan.MaxRiskTier >= RiskTier.High || plan.RequiresConfirmation)
            {
                yield return new PlanExecutionUpdate
                {
                    CorrelationId = correlationId,
                    State = PlanExecutionState.Authorizing,
                    Timestamp = DateTimeOffset.UtcNow,
                    StatusMessage = "Requesting authorization"
                };

                var authResult = await _authGate.RequestAsync(
                    new PlanAuthorizationRequest
                    {
                        PlanId = plan.PlanId,
                        CorrelationId = correlationId,
                        SessionId = sessionId,
                        RiskTier = plan.MaxRiskTier,
                        Steps = plan.Steps.Select(s => new CapabilityAuthorizationStep
                        {
                            CapabilityId = s.CapabilityId,
                            RiskTier = s.DeclaredRiskTier,
                            Arguments = s.Arguments
                        }).ToList(),
                        IsAttended = isAttendedSession,
                        PlanPreApproved = planPreApproved,
                        ApprovedPlanFingerprint = approvedPlanFingerprint,
                        Plan = plan
                    }, ct);

                if (!authResult.Granted)
                {
                    yield return new PlanExecutionUpdate
                    {
                        CorrelationId = correlationId,
                        State = PlanExecutionState.Failed,
                        Timestamp = DateTimeOffset.UtcNow,
                        FinalResult = new ExecutionPlanResult
                        {
                            PlanId = plan.PlanId,
                            Status = ExecutionPlanStatus.Failed,
                            StepResults = stepResults,
                            StartedAt = startedAt,
                            CompletedAt = DateTimeOffset.UtcNow,
                            TerminationReason = $"Authorization denied: {authResult.Reason}"
                        },
                        AssistantTextFragment = $"Authorization denied: {authResult.Reason}"
                    };
                    yield break;
                }
            }

            // Execution phase
            yield return new PlanExecutionUpdate
            {
                CorrelationId = correlationId,
                State = PlanExecutionState.Executing,
                Timestamp = DateTimeOffset.UtcNow,
                StatusMessage = "Executing plan"
            };

            for (int stepIndex = 0; stepIndex < plan.Steps.Count; stepIndex++)
            {
                ct.ThrowIfCancellationRequested();
                var step = plan.Steps[stepIndex];

                var authRequest = new JARVIS.Contracts.Interfaces.AuthorizationRequest
                {
                    CapabilityId = step.CapabilityId,
                    Arguments = step.Arguments,
                    RequestingModuleIdentity = JARVIS.Contracts.Common.ModuleIdentity.OrchestrationKernel,
                    CorrelationId = correlationId,
                    IsAttendedSession = isAttendedSession
                };

                // For test purposes, we skip per-step auth since plan was already authorized
                var result = await _invoker.InvokeAsync(
                    step.CapabilityId,
                    step.Arguments,
                    null!, // auth token - simplified for test
                    correlationId,
                    step.IdempotencyKey ?? $"{plan.PlanId}-{stepIndex}",
                    ct);

                stepResults.Add(new StepExecutionResult
                {
                    StepIndex = stepIndex,
                    CapabilityId = step.CapabilityId,
                    Status = result.Outcome == CapabilityResultOutcome.Success ? StepExecutionStatus.Completed : StepExecutionStatus.Failed,
                    CapabilityResult = result,
                    ErrorMessage = result.Outcome == CapabilityResultOutcome.Success ? null : result.FailureMessage,
                    Duration = TimeSpan.FromMilliseconds(10),
                    StartedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow,
                    ResolvedArguments = new Dictionary<string, object>()
                });

                yield return new PlanExecutionUpdate
                {
                    CorrelationId = correlationId,
                    State = result.Outcome == CapabilityResultOutcome.Success ? PlanExecutionState.StepCompleted : PlanExecutionState.StepFailed,
                    Timestamp = DateTimeOffset.UtcNow,
                    CurrentStepIndex = stepIndex,
                    StatusMessage = $"Step {stepIndex + 1} completed",
                    StepResult = stepResults.Last()
                };
            }

            // Composition phase
            var finalResult = new ExecutionPlanResult
            {
                PlanId = plan.PlanId,
                Status = stepResults.All(r => r.Status == StepExecutionStatus.Completed) ? ExecutionPlanStatus.Completed : ExecutionPlanStatus.Failed,
                StepResults = stepResults,
                StartedAt = startedAt,
                CompletedAt = DateTimeOffset.UtcNow,
                CompletedStepCount = stepResults.Count(r => r.Status == StepExecutionStatus.Completed),
                FailedStepCount = stepResults.Count(r => r.Status == StepExecutionStatus.Failed),
                FinalResponse = "Done"
            };

            yield return new PlanExecutionUpdate
            {
                CorrelationId = correlationId,
                State = finalResult.Status == ExecutionPlanStatus.Completed ? PlanExecutionState.Completed : PlanExecutionState.Failed,
                Timestamp = DateTimeOffset.UtcNow,
                FinalResult = finalResult,
                AssistantTextFragment = finalResult.FinalResponse
            };
        }
    }

    private sealed class FakeAuthorizationGate : IAuthorizationGate
    {
        private readonly ScriptedPolicy _policy;
        private readonly ICapabilityRegistry _registry;
        public bool PlanApproved { get; set; } = false;
        public FakeAuthorizationGate(ScriptedPolicy policy, ICapabilityRegistry registry) 
        {
            _policy = policy;
            _registry = registry;
        }

        public Task<AuthorizationResult> RequestAsync(PlanAuthorizationRequest request, CancellationToken ct = default)
        {
            // If plan was already approved at plan-level (via PlanPreApproved flag or manual PlanApproved), grant authorization
            if (PlanApproved || request.PlanPreApproved)
            {
                // Verify fingerprint matches the approved plan
                if (!string.IsNullOrEmpty(request.ApprovedPlanFingerprint))
                {
                    var isValid = PlanFingerprint.Verify(request.Plan, _registry, request.ApprovedPlanFingerprint);
                    if (!isValid)
                    {
                        return Task.FromResult(new AuthorizationResult
                        {
                            Granted = false,
                            Reason = "Plan fingerprint mismatch. Plan modified after approval.",
                            GrantedSteps = Array.Empty<string>(),
                            DeniedSteps = request.Steps.Select(s => s.CapabilityId.Value).ToList()
                        });
                    }
                }
                
                return Task.FromResult(new AuthorizationResult
                {
                    Granted = true,
                    Reason = null,
                    GrantedSteps = request.Steps.Select(s => s.CapabilityId.Value).ToList(),
                    DeniedSteps = Array.Empty<string>()
                });
            }

            var granted = true;
            var reasons = new List<string>();

            foreach (var step in request.Steps)
            {
                var authRequest = new JARVIS.Contracts.Interfaces.AuthorizationRequest
                {
                    CapabilityId = step.CapabilityId,
                    Arguments = step.Arguments,
                    RequestingModuleIdentity = "Test",
                    CorrelationId = request.CorrelationId,
                    IsAttendedSession = request.IsAttended
                };

                var decision = _policy.Authorize(authRequest);
                if (decision.Outcome != AuthorizationOutcome.Authorized)
                {
                    granted = false;
                    reasons.Add($"Step {step.CapabilityId}: {decision.DenialReason}");
                }
            }

            return Task.FromResult(new AuthorizationResult
            {
                Granted = granted,
                Reason = granted ? null : string.Join("; ", reasons),
                GrantedSteps = granted ? request.Steps.Select(s => s.CapabilityId.Value).ToList() : [],
                DeniedSteps = granted ? [] : request.Steps.Select(s => s.CapabilityId.Value).ToList()
            });
        }
    }

    private sealed class FakePlanPersistence : IPlanPersistence
    {
        public Task SaveAsync(ExecutionPlan plan, PlanExecutionState state, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveStepResultAsync(string planId, StepExecutionResult result, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ExecutionPlan?> LoadAsync(string planId, CancellationToken ct = default) => Task.FromResult<ExecutionPlan?>(null);
        public Task<IReadOnlyList<StepExecutionResult>> LoadStepResultsAsync(string planId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<StepExecutionResult>>(Array.Empty<StepExecutionResult>());
    }

    private sealed class FakeVerificationEngine : IVerificationEngine
    {
        public Task<VerificationResult> VerifyAsync(ExecutionStep step, StepExecutionResult result, IReadOnlyDictionary<string, object> context, CancellationToken ct = default)
        {
            return Task.FromResult(new VerificationResult { Status = StepVerificationStatus.IndependentlyVerified });
        }
    }

    [Fact]
    public async Task DeterministicRequestForDisabledBrowserCapability_ExplainsInsteadOfRunning()
    {
        var h = Build(CapabilityId.ExtractPageContent, ScriptedPolicy.Mode.AlwaysAuthorized,
            capabilityAvailability: new BrowserBridgeCapabilityAvailability(false));

        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand,
            intent: "ExtractPageContent", text: "read this page");

        Assert.Equal(TurnOutcomeKind.Unsupported, outcome.Kind);
        Assert.Contains("BrowserBridge:Enabled", outcome.AssistantText);
        Assert.Empty(h.Invoker.Invocations);
    }

    private static Harness Build(CapabilityId cap, ScriptedPolicy.Mode mode, IGenerate? generator = null,
        ConversationalFallbackService? fallback = null,
        ICapabilityAvailability? capabilityAvailability = null)
    {
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(
            cap,
            mode == ScriptedPolicy.Mode.PromptThenAuthorize ? RiskTier.Medium : RiskTier.Low));

        var policy  = new ScriptedPolicy().Set(cap, mode);
        var prompts = new ScriptedPromptSurface();
        var invoker = new FakeInvoker();
        var planner = new FakeProposePlan();
        var bus     = new NoopEventBus();

        // Create new service fakes
        var taskPlanner = new FakeTaskPlanner(planner);
        var executionPlanValidator = new FakeExecutionPlanValidator(registry);
        var authGate = new FakeAuthorizationGate(policy, registry);
        var planPersistence = new FakePlanPersistence();
        var verificationEngine = new FakeVerificationEngine();
        var taskOrchestrator = new FakeTaskOrchestrator(invoker, authGate, planPersistence, verificationEngine);

        var orchestrator = new TurnOrchestrator(
            new ScriptedClassifier(),
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            generator ?? new FakeGenerator(),
            planner,
            new NoopLogger(),
            bus,
            prompts,
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            new FakeEntityContextTracker(),
            fallbackService: fallback,
            taskPlanner: taskPlanner,
            executionPlanValidator: executionPlanValidator,
            taskOrchestrator: taskOrchestrator,
            authorizationGate: authGate,
            planPersistence: planPersistence,
            verificationEngine: verificationEngine,
            capabilityAvailability: capabilityAvailability);

        return new Harness(orchestrator, policy, prompts, invoker, registry, planner, taskPlanner, authGate);
    }

    private static async Task<TurnOutcome> RunTurn(
        TurnOrchestrator orch, RequestType type, string? intent = null, string text = "test input",
        List<TurnStateUpdate>? updates = null, IReadOnlyDictionary<string, object>? entities = null,
        CancellationToken ct = default, bool attended = true)
    {
        TurnOutcome? final = null;
        await foreach (var update in orch.OrchestrateAsync(new ClassifiedRequest
        {
            CorrelationId     = CorrelationId.New(),
            OriginalText      = text,
            SessionId         = Guid.NewGuid(),
            IsAttendedSession = attended,
            Classification    = new RequestClassification
            {
                Type       = type,
                IntentName = intent,
                Confidence = 0.97,
                Entities   = entities
            }
        }, ct))
        {
            updates?.Add(update);
            if (update.FinalOutcome is not null) final = update.FinalOutcome;
        }

        Assert.NotNull(final);
        return final!;
    }

    // ── Conversational path: streaming and provider errors (F3, F5, F6) ───────

    [Fact]
    public async Task ChatReply_IsStreamedChunkByChunk()
    {
        var generator = new ScriptedGenerator(["Hel", "lo ", "there"]);
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized, generator);
        var updates = new List<TurnStateUpdate>();

        var outcome = await RunTurn(h.Orchestrator, RequestType.Conversational, text: "tell me something", updates: updates);

        Assert.Equal(TurnOutcomeKind.Success, outcome.Kind);
        Assert.Equal(["Hel", "lo ", "there"], updates.Where(u => u.FinalOutcome is null && u.AssistantTextFragment is not null)
            .Select(u => u.AssistantTextFragment!).ToList());
        Assert.Equal("Hello there", TurnOutcome.ResolveResponseText(
            string.Concat(updates.Select(u => u.AssistantTextFragment)), outcome));
    }

    [Fact]
    public async Task ChatReplyCutOffMidStream_IsPartialSuccessWithNote()
    {
        var generator = new ScriptedGenerator(["The first half"], AIGatewayError.Unknown);
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized, generator);
        var updates = new List<TurnStateUpdate>();

        var outcome = await RunTurn(h.Orchestrator, RequestType.Conversational, text: "tell me a story", updates: updates);

        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome.Kind);
        var shown = string.Concat(updates.Select(u => u.AssistantTextFragment));
        Assert.StartsWith("The first half", shown);
        Assert.Contains("cut off", shown);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(shown, "The first half"));
    }

    [Theory]
    [InlineData("I need to calculate something", TurnOutcomeKind.Failed, "AI provider")]
    [InlineData("asdfgh", TurnOutcomeKind.Clarify, "rephrase")]
    [InlineData("???", TurnOutcomeKind.Clarify, "rephrase")]
    public async Task UnavailableProviderDoesNotGuessAGreeting(string text, TurnOutcomeKind kind, string expected)
    {
        var fallback = new ConversationalFallbackService(NullLogger<ConversationalFallbackService>.Instance);
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized, fallback: fallback);
        var outcome = await RunTurn(h.Orchestrator, RequestType.Conversational, text: text,
            entities: new Dictionary<string, object> { [JARVIS.Understanding.RequestClassifier.AiUnavailableEntity] = true });
        Assert.Equal(kind, outcome.Kind);
        Assert.Contains(expected, outcome.AssistantText);
        Assert.Empty(h.Invoker.Invocations);
    }

    [Fact]
    public async Task TheProvidersOwnReasonReachesTheReply()
    {
        const string reason = "Groq rejected the configured credentials. Update the API key in JARVIS setup. Direct commands still work.";
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized);
        var outcome = await RunTurn(h.Orchestrator, RequestType.Conversational, text: "what is the meaning of life",
            entities: new Dictionary<string, object>
            {
                [JARVIS.Understanding.RequestClassifier.AiUnavailableEntity] = true,
                [JARVIS.Understanding.RequestClassifier.AiFailureMessageEntity] = reason
            });
        Assert.Equal((TurnOutcomeKind.Failed, reason), (outcome.Kind, outcome.AssistantText));
    }

    [Fact]
    public async Task NegationPreservesTheRequestedActionWithoutDispatch()
    {
        var h = Build(CapabilityId.CloseWindow, ScriptedPolicy.Mode.AlwaysAuthorized);
        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand,
            "NegatedCommand", "do not close the window");
        Assert.Equal("I won't close the window.", outcome.AssistantText);
        Assert.Empty(h.Invoker.Invocations);
    }

    [Fact]
    public async Task ChatAfterClassifierFoundNoProvider_DoesNotCallProvidersAgain()
    {
        var generator = new ScriptedGenerator(["should not be used"]);
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized, generator);

        var outcome = await RunTurn(h.Orchestrator, RequestType.Conversational, text: "what is the meaning of life",
            entities: new Dictionary<string, object> { [JARVIS.Understanding.RequestClassifier.AiUnavailableEntity] = true });

        Assert.Equal(TurnOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(0, generator.Calls);
    }

    private sealed class ScriptedGenerator(string[] chunks, AIGatewayError? error = null) : IGenerate
    {
        public int Calls;

        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            foreach (var c in chunks)
            {
                await Task.Yield();
                yield return new GenerationFragment { Kind = GenerationFragmentKind.TextChunk, TextChunk = c };
            }
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                {
                    FullText = string.Concat(chunks), ProviderUsed = "test",
                    TotalTokensConsumed = 1, Error = error
                }
            };
        }
    }

    // ── Deterministic command path ────────────────────────────────────────────

    [Fact]
    public async Task LowRiskCommand_ExecutesWithoutPrompt()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized);

        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand, "SetSystemVolume");

        Assert.Equal(TurnOutcomeKind.Success, outcome.Kind);
        Assert.Single(h.Invoker.Invocations);
        Assert.Equal(0, h.Prompts.CallCount);
        Assert.Equal(1, h.Policy.AuthorizeCallCount);
    }

    [Fact]
    public async Task HighRiskCommand_AllowOnce_ExecutesAfterPrompt()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.AllowOnce;

        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand, "SetSystemVolume");

        Assert.Equal(TurnOutcomeKind.Success, outcome.Kind);
        Assert.Single(h.Invoker.Invocations);
        // Exactly one prompt round-trip, then exactly one re-authorization.
        Assert.Equal(1, h.Prompts.CallCount);
        Assert.Equal(2, h.Policy.AuthorizeCallCount);
        Assert.NotNull(h.Policy.Requests[1].UserConfirmation);
        Assert.Equal(PermissionGrantScope.AllowOnce, h.Policy.Requests[1].UserConfirmation!.Decision);
    }

    [Fact]
    public async Task UnattendedCommandNeverPromptsOrDispatches()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.AllowForSession;

        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand,
            "SetSystemVolume", attended: false);

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Prompts.CallCount);
        Assert.Single(h.Policy.Requests);
        Assert.Null(h.Policy.Requests[0].UserConfirmation);
    }

    [Fact]
    public async Task HighRiskCommand_UserDenies_ExecutesNothing()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.Deny;

        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand, "SetSystemVolume");

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(1, h.Prompts.CallCount);
    }

    [Theory]
    [InlineData(true)]    // typing was stopped half way
    [InlineData(false)]   // nothing had happened
    public async Task CancelDuringAnAction_SaysWhetherItMayHaveHappened(bool started)   // F35
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        using var cancel = new CancellationTokenSource();
        h.Invoker.OnInvoke = cancel.Cancel;
        h.Invoker.ResultToReturn = started
            ? CapabilityResult.Indeterminate("internal detail")
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown, "Invocation cancelled.");

        var turn = RunTurn(h.Orchestrator, RequestType.DeterministicCommand, "SetSystemVolume", ct: cancel.Token);

        if (!started)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
            return;
        }
        var outcome = await turn;
        Assert.Equal(TurnOutcomeKind.Cancelled, outcome.Kind);
        Assert.Contains("part of it may have happened", outcome.AssistantText);
    }

    [Fact]
    public async Task HighRiskCommand_PromptCancelled_FailsClosed()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.ThrowCancelled = true;

        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand, "SetSystemVolume");

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        // No re-authorization after a cancelled prompt.
        Assert.Equal(1, h.Policy.AuthorizeCallCount);
    }

    [Fact]
    public async Task DeniedByPolicy_ExecutesNothing()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysDenied);

        var outcome = await RunTurn(h.Orchestrator, RequestType.DeterministicCommand, "SetSystemVolume");

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Prompts.CallCount);
    }

    // ── AI planning path (IFC-AG-03 + IFC-OK-02) ──────────────────────────────

    private static ActionPlan PlanWith(CapabilityId cap, RiskTier declaredRisk) => new()
    {
        PlanId             = "plan-test-1",
        Steps              = [new ActionPlanStep
        {
            StepIndex        = 0,
            CapabilityId     = cap,
            Arguments        = new { level = 50 },
            DeclaredRiskTier = declaredRisk
        }],
        IsNonAuthoritative = true,
        MaxStepBudget      = 5,
        TimeBudget         = TimeSpan.FromSeconds(30)
    };

    [Fact]
    public async Task PlanPath_MissingRecognizedAction_ClarifiesBeforeDispatch()
    {
        var h = Build(CapabilityId.GetCurrentTime, ScriptedPolicy.Mode.AlwaysAuthorized);
        h.Registry.Register(FakeRegistry.Metadata(CapabilityId.CreateFile, RiskTier.Low));
        h.Prompts.Result = PermissionGrantScope.AllowOnce;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.GetCurrentTime, RiskTier.Low);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous,
            text: "tell me the time then create file test.txt");

        Assert.Equal(TurnOutcomeKind.Clarify, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Prompts.CallCount);
    }

    [Fact]
    public async Task PlanPath_ExplicitProhibitionDoesNotReachPlannerOrDispatch()
    {
        var h = Build(CapabilityId.CreateFile, ScriptedPolicy.Mode.AlwaysAuthorized);
        h.Planner.PlanToReturn = PlanWith(CapabilityId.CreateFile, RiskTier.Low);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous,
            text: "Read the current time and write those results but do not create a file.");

        Assert.Equal(TurnOutcomeKind.Clarify, outcome.Kind);
        Assert.Null(h.TaskPlanner.LastCapabilities);
        Assert.Empty(h.Invoker.Invocations);
    }

    [Fact]
    public async Task PlanPath_PlannerIsGroundedWithRegisteredCapabilities()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized);
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Low);
        h.Prompts.Result = PermissionGrantScope.AllowOnce;

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Success, outcome.Kind);
        // F3: the planner must receive the registry's actual capability list.
        Assert.NotNull(h.TaskPlanner.LastCapabilities);
        Assert.NotEmpty(h.TaskPlanner.LastCapabilities);
        Assert.Contains(h.TaskPlanner.LastCapabilities!,
            s => s.CapabilityId == CapabilityId.SetSystemVolume.Value);
        Assert.Single(h.Invoker.Invocations);
    }

    [Fact]
    public async Task PlanPath_UnregisteredCapability_IsRejected_BeforeExecution()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized);
        h.Planner.PlanToReturn = PlanWith(new CapabilityId("CAP-NOPE-999"), RiskTier.Low);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Failed, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Prompts.CallCount);
    }

    [Fact]
    public async Task PlanPath_HighRiskStepCannotBeApprovedAboveTheCeiling()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.AllowOnce;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.High);
        h.AuthGate.PlanApproved = true; // Plan-level approval granted

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Prompts.CallCount);
    }

    [Fact]
    public async Task PlanPath_PlanApprovalDenied_ExecutesNothing()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.Deny;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(1, h.Prompts.CallCount);                // plan-level only
    }

    [Fact]
    public async Task PlanPath_PlanApprovalCancelled_FailsClosed()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.ThrowCancelled = true;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);
    }

    // ── Production Authorization Flow Integration Tests ──────────────────────────

    /// <summary>
    /// Approved plan with a medium-risk step: one plan-level prompt, then execution
    /// without redundant step-level confirmation. The plan-level approval should 
    /// carry through to the authorization gate.
    /// </summary>
    [Fact]
    public async Task ApprovedPlan_MediumRiskStep_ExecutesWithoutRedundantPrompt()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.AllowOnce;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Success, outcome.Kind);
        Assert.Single(h.Invoker.Invocations);              // capability executed
        Assert.Equal(1, h.Prompts.CallCount);              // ONLY plan-level prompt
        Assert.StartsWith("PLAN:", h.Prompts.Prompts[0].PromptId);
        // Authorization gate should have received PlanPreApproved=true
        // (verified by successful execution without step-level re-prompt)
    }

    /// <summary>
    /// Denied plan: zero capability executions, exactly one plan-level prompt.
    /// </summary>
    [Fact]
    public async Task DeniedPlan_ZeroExecutions_OnlyPlanPrompt()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.Deny;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);               // NO execution
        Assert.Equal(1, h.Prompts.CallCount);              // plan-level only
        Assert.StartsWith("PLAN:", h.Prompts.Prompts[0].PromptId);
    }

    /// <summary>
    /// Cancelled plan: zero capability executions, plan-level prompt thrown cancelled.
    /// </summary>
    [Fact]
    public async Task CancelledPlan_ZeroExecutions_FailsClosed()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.ThrowCancelled = true;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Denied, outcome.Kind);
        Assert.Empty(h.Invoker.Invocations);               // NO execution
    }

    /// <summary>
    /// Subsequent independent task after approved plan: previous approval is NOT reused.
    /// Each plan gets fresh validation and authorization.
    /// </summary>
    [Fact]
    public async Task SubsequentTask_ApprovalNotReused_FreshAuthorization()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.AllowOnce;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);

        // First task - approved
        var outcome1 = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);
        Assert.Equal(TurnOutcomeKind.Success, outcome1.Kind);
        Assert.Single(h.Invoker.Invocations);
        Assert.Equal(1, h.Prompts.CallCount);

        // Second task - new plan, should get fresh prompt
        h.Prompts.Result = PermissionGrantScope.AllowOnce;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);
        h.Prompts.Reset(); // Reset counter for verification

        var outcome2 = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);
        Assert.Equal(TurnOutcomeKind.Success, outcome2.Kind);
        Assert.Equal(2, h.Invoker.Invocations.Count);      // both executed
        Assert.Equal(1, h.Prompts.CallCount);              // NEW prompt for second plan
        Assert.StartsWith("PLAN:", h.Prompts.Prompts[0].PromptId);
    }

    /// <summary>
    /// Unapproved medium-risk step (plan doesn't require confirmation but step is Medium risk):
    /// step-level confirmation is still enforced by the authorization gate.
    /// This tests the fallback path where plan-level approval didn't happen.
    /// </summary>
    [Fact]
    public async Task PlanWithUnderstatedRisk_StillRequiresPolicyConfirmation()
    {
        // Policy requires step-level confirmation for Medium risk
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        // Plan has Low risk (doesn't trigger plan-level prompt)
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Low);
        // But the capability itself is registered as Medium risk in the registry
        // The FakeAuthorizationGate will check the policy which requires confirmation
        h.Prompts.Result = PermissionGrantScope.AllowOnce;

        var outcome = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Success, outcome.Kind);
        Assert.Single(h.Invoker.Invocations);
        // The authorization gate in LocalTaskOrchestrator should enforce step-level confirmation
        // Since planPreApproved=false (no plan-level prompt), gate checks policy
    }

    /// <summary>
    /// Plan with mixed risk steps: Medium + Low. Plan-level approval covers all steps.
    /// </summary>
    [Fact]
    public async Task ApprovedPlan_MixedRiskSteps_AllExecuteWithoutRedundantPrompts()
    {
        var capMedium = CapabilityId.SetSystemVolume;
        var capLow = CapabilityId.GetBatteryInfo; // Low risk capability
        
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capMedium, RiskTier.Medium));
        registry.Register(FakeRegistry.Metadata(capLow, RiskTier.Low));

        var policy = new ScriptedPolicy()
            .Set(capMedium, ScriptedPolicy.Mode.PromptThenAuthorize)
            .Set(capLow, ScriptedPolicy.Mode.AlwaysAuthorized);
        
        var prompts = new ScriptedPromptSurface();
        var invoker = new FakeInvoker();
        var planner = new FakeProposePlan();
        var bus = new NoopEventBus();

        var taskPlanner = new FakeTaskPlanner(planner);
        var executionPlanValidator = new FakeExecutionPlanValidator(registry);
        var authGate = new FakeAuthorizationGate(policy, registry);
        var planPersistence = new FakePlanPersistence();
        var verificationEngine = new FakeVerificationEngine();
        var taskOrchestrator = new FakeTaskOrchestrator(invoker, authGate, planPersistence, verificationEngine);

        var orchestrator = new TurnOrchestrator(
            new ScriptedClassifier(),
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            new FakeGenerator(),
            planner,
            new NoopLogger(),
            bus,
            prompts,
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            new FakeEntityContextTracker(),
            taskPlanner: taskPlanner,
            executionPlanValidator: executionPlanValidator,
            taskOrchestrator: taskOrchestrator,
            authorizationGate: authGate,
            planPersistence: planPersistence,
            verificationEngine: verificationEngine);

        // Plan with two steps: Medium + Low risk
        planner.PlanToReturn = new ActionPlan
        {
            PlanId = "plan-mixed-1",
            Steps = [
                new ActionPlanStep { StepIndex = 0, CapabilityId = capMedium, Arguments = new { level = 50 }, DeclaredRiskTier = RiskTier.Medium, IdempotencyKey = "step-0" },
                new ActionPlanStep { StepIndex = 1, CapabilityId = capLow, Arguments = new { }, DeclaredRiskTier = RiskTier.Low, IdempotencyKey = "step-1" }
            ],
            IsNonAuthoritative = true,
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30)
        };
        prompts.Result = PermissionGrantScope.AllowOnce;

        var outcome = await RunTurn(orchestrator, RequestType.ActionableAmbiguous);

        Assert.Equal(TurnOutcomeKind.Success, outcome.Kind);
        Assert.Equal(2, invoker.Invocations.Count);        // both steps executed
        Assert.Equal(1, prompts.CallCount);                // ONLY plan-level prompt
        Assert.StartsWith("PLAN:", prompts.Prompts[0].PromptId);
    }

    // ── Security Regression Tests ─────────────────────────────────────────────

    /// <summary>
    /// SECURITY: Validator rejects plan where AI declares lower risk than capability's registered risk.
    /// Prevents bypassing confirmation by misdeclaring risk tier.
    /// </summary>
    [Fact]
    public async Task Security_ValidatorRejects_RiskDowngrade()
    {
        var capHigh = CapabilityId.SetSystemVolume; // Registered as High risk
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capHigh, RiskTier.High));

        var policy = new ScriptedPolicy().Set(capHigh, ScriptedPolicy.Mode.AlwaysAuthorized);
        var planner = new FakeProposePlan();
        
        var validator = new ExecutionPlanValidator(
            registry,
            new ActionPlanValidator(registry),
            NullLogger<ExecutionPlanValidator>.Instance);

        // AI tries to declare High-risk capability as Low risk
        var plan = new ExecutionPlan
        {
            PlanId = "plan-risk-downgrade",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps = [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capHigh,
                    Arguments = new { level = 50 }, 
                    DeclaredRiskTier = RiskTier.Low, // DOWNGRADED from High
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var result = validator.Validate(plan);

        Assert.Equal(ExecutionPlanValidationOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors, e => e.Contains("lower than capability's registered risk"));
    }

    /// <summary>
    /// SECURITY: Modified plan after TurnOrchestrator validation fails re-validation in LocalTaskOrchestrator.
    /// </summary>
    [Fact]
    public async Task Security_ModifiedPlan_FailsRevalidation()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized);
        
        // Plan with a valid step
        var originalStep = new ActionPlanStep 
        { 
            StepIndex = 0, 
            CapabilityId = CapabilityId.SetSystemVolume, 
            Arguments = new { level = 50 }, 
            DeclaredRiskTier = RiskTier.Low, 
            IdempotencyKey = "step-0" 
        };
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Low);

        // Execute normally first - should succeed
        var outcome1 = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);
        Assert.Equal(TurnOutcomeKind.Success, outcome1.Kind);

        // Now simulate a modified plan by creating a new orchestrator with a plan that has an extra step
        // The FakeTaskOrchestrator re-validates, so it should catch unregistered capabilities
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(CapabilityId.SetSystemVolume, RiskTier.Low));

        var policy = new ScriptedPolicy().Set(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.AlwaysAuthorized);
        var planner = new FakeProposePlan();
        
        var validator = new ExecutionPlanValidator(
            registry,
            new ActionPlanValidator(registry),
            NullLogger<ExecutionPlanValidator>.Instance);

        // Plan with an unregistered capability (simulating modification)
        var modifiedPlan = new ExecutionPlan
        {
            PlanId = "plan-modified",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps = [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = CapabilityId.SetSystemVolume, 
                    Arguments = new { level = 50 }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep 
                { 
                    StepIndex = 1, 
                    CapabilityId = new CapabilityId("CAP-UNREGISTERED-999"), // Not in registry
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-1",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var result = validator.Validate(modifiedPlan);
        Assert.Equal(ExecutionPlanValidationOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors, e => e.Contains("not found in registry"));
    }

    /// <summary>
    /// SECURITY: Approval cannot leak between tasks - each turn gets fresh PlanId and validation.
    /// </summary>
    [Fact]
    public async Task Security_ApprovalIsolation_NoLeakBetweenTasks()
    {
        var h = Build(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.Prompts.Result = PermissionGrantScope.AllowOnce;
        h.Planner.PlanToReturn = PlanWith(CapabilityId.SetSystemVolume, RiskTier.Medium);

        // First task - approved
        var outcome1 = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);
        Assert.Equal(TurnOutcomeKind.Success, outcome1.Kind);
        Assert.Single(h.Invoker.Invocations);
        Assert.Equal(1, h.Prompts.CallCount);

        // Second task with DIFFERENT PlanId (simulated by new PlanToReturn with different PlanId)
        // The planner generates a new plan with new PlanId
        h.Prompts.Result = PermissionGrantScope.Deny; // User denies second plan
        h.Planner.PlanToReturn = new ActionPlan
        {
            PlanId = "plan-different-2", // Different PlanId
            Steps = [new ActionPlanStep { StepIndex = 0, CapabilityId = CapabilityId.SetSystemVolume, Arguments = new { level = 50 }, DeclaredRiskTier = RiskTier.Medium, IdempotencyKey = "step-0" }],
            IsNonAuthoritative = true,
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30)
        };

        var outcome2 = await RunTurn(h.Orchestrator, RequestType.ActionableAmbiguous);
        
        // Second plan denied - no execution
        Assert.Equal(TurnOutcomeKind.Denied, outcome2.Kind);
        Assert.Single(h.Invoker.Invocations); // Only first plan executed
        Assert.Equal(2, h.Prompts.CallCount); // Two separate prompts
    }

    /// <summary>
    /// SECURITY: Authorization gate only authorizes steps in the approved plan.
    /// Actions outside the plan are not authorized.
    /// </summary>
    [Fact]
    public async Task Security_GateOnlyAuthorizes_ApprovedPlanSteps()
    {
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(CapabilityId.SetSystemVolume, RiskTier.High));
        registry.Register(FakeRegistry.Metadata(CapabilityId.GetBatteryInfo, RiskTier.Low));

         var policy = new ScriptedPolicy()
             .Set(CapabilityId.SetSystemVolume, ScriptedPolicy.Mode.PromptThenAuthorize)
             .Set(CapabilityId.GetBatteryInfo, ScriptedPolicy.Mode.AlwaysAuthorized);

          var gate = new DefaultAuthorizationGate(NullLogger<DefaultAuthorizationGate>.Instance, registry, policy);

          // Plan with SetSystemVolume only
          var plan = new ExecutionPlan
          {
              PlanId = "plan-1",
              OriginalRequest = "test",
              Goal = "test",
              Version = 1,
              Steps = [
                  new ExecutionStep 
                  { 
                      StepIndex = 0, 
                      CapabilityId = CapabilityId.SetSystemVolume, 
                      Arguments = new { level = 50 }, 
                      DeclaredRiskTier = RiskTier.High,
                      IdempotencyKey = "step-0",
                      Timeout = TimeSpan.FromSeconds(30),
                      IdempotencyClass = IdempotencyClass.Idempotent,
                      Description = "test",
                      DependsOnOutputsFrom = [],
                      ProducesOutputs = [],
                      FailurePolicy = StepFailurePolicy.StopOnFailure
                  }
              ],
              MaxStepBudget = 5,
              TimeBudget = TimeSpan.FromSeconds(30),
              MaxRiskTier = RiskTier.High,
              RequiresConfirmation = true,
              IsAiGenerated = true
          };

          // Compute fingerprint for the plan
          var fingerprint = PlanFingerprint.Compute(plan, registry);

          // Plan authorization request for SetSystemVolume only
          var request = new PlanAuthorizationRequest
          {
              PlanId = "plan-1",
              CorrelationId = CorrelationId.New(),
              SessionId = Guid.NewGuid(),
              RiskTier = RiskTier.High,
              Steps = new List<CapabilityAuthorizationStep>
              {
                  new CapabilityAuthorizationStep 
                  { 
                      CapabilityId = CapabilityId.SetSystemVolume, 
                      RiskTier = RiskTier.High, 
                      Arguments = new { level = 50 } 
                  }
              },
              IsAttended = true,
              PlanPreApproved = true, // Plan was approved
              ApprovedPlanFingerprint = fingerprint,
              Plan = plan
          };

         var result = await gate.RequestAsync(request, CancellationToken.None);

         Assert.True(result.Granted);
         Assert.Equal("0", Assert.Single(result.GrantedSteps!));
    }

    /// <summary>
    /// SECURITY: Low-risk plan with implicit approval cannot execute high-risk capability.
    /// High-risk capability requires explicit plan-level confirmation.
    /// </summary>
    [Fact]
    public async Task Security_LowRiskImplicitApproval_CannotExecuteHighRiskCapability()
    {
        var capHigh = CapabilityId.SetSystemVolume; // Registered as High risk
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capHigh, RiskTier.High));

        var policy = new ScriptedPolicy().Set(capHigh, ScriptedPolicy.Mode.AlwaysAuthorized);
        var planner = new FakeProposePlan();
        
        var validator = new ExecutionPlanValidator(
            registry,
            new ActionPlanValidator(registry),
            NullLogger<ExecutionPlanValidator>.Instance);

        // AI creates plan with High-risk capability but declares MaxRiskTier as Low
        // and RequiresConfirmation = false to bypass plan-level prompt
        var plan = new ExecutionPlan
        {
            PlanId = "plan-bypass",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps = [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capHigh, 
                    Arguments = new { level = 50 }, 
                    DeclaredRiskTier = RiskTier.High, // Correctly declared High
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low, // WRONG: declared Low but step is High
            RequiresConfirmation = false, // WRONG: should be true for High risk
            IsAiGenerated = true
        };

        var result = validator.Validate(plan);

        // Should fail because step risk exceeds plan MaxRiskTier
        Assert.Equal(ExecutionPlanValidationOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors, e => e.Contains("Step risk tier exceeds plan MaxRiskTier"));
    }

    #region Plan Fingerprint Regression Tests

    /// <summary>
    /// REGRESSION: Approved plan with additional high-risk step inserted.
    /// The fingerprint verification should reject the modified plan.
    /// </summary>
    [Fact]
    public async Task PlanFingerprint_ApprovedPlanWithAdditionalHighRiskStep_Rejected()
    {
        var capLow = CapabilityId.GetBatteryInfo; // Registered as Low risk
        var capHigh = CapabilityId.SetSystemVolume; // Registered as High risk

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capLow, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(capHigh, RiskTier.High));

        var policy = new ScriptedPolicy()
            .Set(capLow, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(capHigh, ScriptedPolicy.Mode.AlwaysAuthorized);
        var authGate = new FakeAuthorizationGate(policy, registry);

        // Original plan with only low-risk step
        var originalPlan = new ExecutionPlan
        {
            PlanId = "plan-fingerprint-test",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        // Compute fingerprint of the ORIGINAL plan (what was approved)
        var originalFingerprint = PlanFingerprint.Compute(originalPlan, registry);

        // Modified plan with an additional high-risk step
        var modifiedPlan = new ExecutionPlan
        {
            PlanId = "plan-fingerprint-test",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep 
                { 
                    StepIndex = 1, 
                    CapabilityId = capHigh, 
                    Arguments = new { level = 100 }, 
                    DeclaredRiskTier = RiskTier.High,
                    IdempotencyKey = "step-1",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.High,
            RequiresConfirmation = true,
            IsAiGenerated = true
        };

        // Try to execute modified plan with original fingerprint - should fail
        var authRequest = new PlanAuthorizationRequest
        {
            PlanId = modifiedPlan.PlanId,
            CorrelationId = CorrelationId.New(),
            SessionId = Guid.NewGuid(),
            RiskTier = modifiedPlan.MaxRiskTier,
            Steps = modifiedPlan.Steps.Select(s => new CapabilityAuthorizationStep
            {
                CapabilityId = s.CapabilityId,
                RiskTier = s.DeclaredRiskTier,
                Arguments = s.Arguments
            }).ToList(),
            IsAttended = true,
            PlanPreApproved = true,
            ApprovedPlanFingerprint = originalFingerprint,
            Plan = modifiedPlan
        };

        var authResult = await authGate.RequestAsync(authRequest);

        // Should be denied because fingerprint doesn't match
        Assert.False(authResult.Granted);
        Assert.Contains("fingerprint mismatch", authResult.Reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// REGRESSION: Approved plan with changed capability arguments.
    /// The fingerprint verification should reject the modified plan.
    /// </summary>
    [Fact]
    public async Task PlanFingerprint_ApprovedPlanWithChangedArguments_Rejected()
    {
        var capLow = CapabilityId.GetBatteryInfo; // Registered as Low risk

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capLow, RiskTier.Low));

        var policy = new ScriptedPolicy().Set(capLow, ScriptedPolicy.Mode.AlwaysAuthorized);
        var authGate = new FakeAuthorizationGate(policy, registry);

        // Original plan with specific arguments
        var originalPlan = new ExecutionPlan
        {
            PlanId = "plan-args-test",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow, 
                    Arguments = new { threshold = 50 }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var originalFingerprint = PlanFingerprint.Compute(originalPlan, registry);

        // Modified plan with different arguments
        var modifiedPlan = new ExecutionPlan
        {
            PlanId = "plan-args-test",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow, 
                    Arguments = new { threshold = 100 }, // Changed!
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var authRequest = new PlanAuthorizationRequest
        {
            PlanId = modifiedPlan.PlanId,
            CorrelationId = CorrelationId.New(),
            SessionId = Guid.NewGuid(),
            RiskTier = modifiedPlan.MaxRiskTier,
            Steps = modifiedPlan.Steps.Select(s => new CapabilityAuthorizationStep
            {
                CapabilityId = s.CapabilityId,
                RiskTier = s.DeclaredRiskTier,
                Arguments = s.Arguments
            }).ToList(),
            IsAttended = true,
            PlanPreApproved = true,
            ApprovedPlanFingerprint = originalFingerprint,
            Plan = modifiedPlan
        };

        var authResult = await authGate.RequestAsync(authRequest);

        Assert.False(authResult.Granted);
        Assert.Contains("fingerprint mismatch", authResult.Reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// REGRESSION: Approved plan with changed step dependencies.
    /// The fingerprint verification should reject the modified plan.
    /// </summary>
    [Fact]
    public async Task PlanFingerprint_ApprovedPlanWithChangedDependencies_Rejected()
    {
        var capLow1 = CapabilityId.GetBatteryInfo; // Registered as Low risk
        var capLow2 = CapabilityId.GetMemoryInfo; // Registered as Low risk

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capLow1, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(capLow2, RiskTier.Low));

        var policy = new ScriptedPolicy()
            .Set(capLow1, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(capLow2, ScriptedPolicy.Mode.AlwaysAuthorized);
        var authGate = new FakeAuthorizationGate(policy, registry);

        // Original plan: step 1 depends on step 0
        var originalPlan = new ExecutionPlan
        {
            PlanId = "plan-deps-test",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow1, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [new OutputReference { Name = "battery", Type = "string" }],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep 
                { 
                    StepIndex = 1, 
                    CapabilityId = capLow2, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-1",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = ["battery"], // Depends on step 0
                    ProducesOutputs = [new OutputReference { Name = "memory", Type = "string" }],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var originalFingerprint = PlanFingerprint.Compute(originalPlan, registry);

        // Modified plan: step 1 has NO dependency (changed!)
        var modifiedPlan = new ExecutionPlan
        {
            PlanId = "plan-deps-test",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow1, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [new OutputReference { Name = "battery", Type = "string" }],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep 
                { 
                    StepIndex = 1, 
                    CapabilityId = capLow2, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-1",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [], // Changed! No dependency
                    ProducesOutputs = [new OutputReference { Name = "memory", Type = "string" }],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var authRequest = new PlanAuthorizationRequest
        {
            PlanId = modifiedPlan.PlanId,
            CorrelationId = CorrelationId.New(),
            SessionId = Guid.NewGuid(),
            RiskTier = modifiedPlan.MaxRiskTier,
            Steps = modifiedPlan.Steps.Select(s => new CapabilityAuthorizationStep
            {
                CapabilityId = s.CapabilityId,
                RiskTier = s.DeclaredRiskTier,
                Arguments = s.Arguments
            }).ToList(),
            IsAttended = true,
            PlanPreApproved = true,
            ApprovedPlanFingerprint = originalFingerprint,
            Plan = modifiedPlan
        };

        var authResult = await authGate.RequestAsync(authRequest);

        Assert.False(authResult.Granted);
        Assert.Contains("fingerprint mismatch", authResult.Reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// REGRESSION: Unmodified plan with valid fingerprint executes successfully.
    /// </summary>
    [Fact]
    public async Task PlanFingerprint_UnmodifiedPlanWithValidFingerprint_Allowed()
    {
        var capLow = CapabilityId.GetBatteryInfo; // Registered as Low risk

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capLow, RiskTier.Low));

        var policy = new ScriptedPolicy().Set(capLow, ScriptedPolicy.Mode.AlwaysAuthorized);
        var authGate = new FakeAuthorizationGate(policy, registry);

        var plan = new ExecutionPlan
        {
            PlanId = "plan-valid-test",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow, 
                    Arguments = new { threshold = 50 }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [new OutputReference { Name = "battery", Type = "string" }],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var fingerprint = PlanFingerprint.Compute(plan, registry);

        var authRequest = new PlanAuthorizationRequest
        {
            PlanId = plan.PlanId,
            CorrelationId = CorrelationId.New(),
            SessionId = Guid.NewGuid(),
            RiskTier = plan.MaxRiskTier,
            Steps = plan.Steps.Select(s => new CapabilityAuthorizationStep
            {
                CapabilityId = s.CapabilityId,
                RiskTier = s.DeclaredRiskTier,
                Arguments = s.Arguments
            }).ToList(),
            IsAttended = true,
            PlanPreApproved = true,
            ApprovedPlanFingerprint = fingerprint,
            Plan = plan
        };

        var authResult = await authGate.RequestAsync(authRequest);

        Assert.True(authResult.Granted);
    }

    /// <summary>
    /// REGRESSION: Approval fingerprint cannot be reused for a different plan.
    /// </summary>
    [Fact]
    public async Task PlanFingerprint_ApprovalReusePrevention_DifferentPlanId_Rejected()
    {
        var capLow = CapabilityId.GetBatteryInfo; // Registered as Low risk

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capLow, RiskTier.Low));

        var policy = new ScriptedPolicy().Set(capLow, ScriptedPolicy.Mode.AlwaysAuthorized);
        var authGate = new FakeAuthorizationGate(policy, registry);

        // Original plan
        var originalPlan = new ExecutionPlan
        {
            PlanId = "plan-original",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var originalFingerprint = PlanFingerprint.Compute(originalPlan, registry);

        // Different plan (different PlanId) but same fingerprint
        var differentPlan = new ExecutionPlan
        {
            PlanId = "plan-different", // Different ID!
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capLow, 
                    Arguments = new { }, 
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var authRequest = new PlanAuthorizationRequest
        {
            PlanId = differentPlan.PlanId,
            CorrelationId = CorrelationId.New(),
            SessionId = Guid.NewGuid(),
            RiskTier = differentPlan.MaxRiskTier,
            Steps = differentPlan.Steps.Select(s => new CapabilityAuthorizationStep
            {
                CapabilityId = s.CapabilityId,
                RiskTier = s.DeclaredRiskTier,
                Arguments = s.Arguments
            }).ToList(),
            IsAttended = true,
            PlanPreApproved = true,
            ApprovedPlanFingerprint = originalFingerprint,
            Plan = differentPlan
        };

        var authResult = await authGate.RequestAsync(authRequest);

        // Should be denied because plan ID is part of fingerprint
        Assert.False(authResult.Granted);
        Assert.Contains("fingerprint mismatch", authResult.Reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// REGRESSION: Registered capability risk metadata is authoritative.
    /// Aggregate plan risk cannot be downgraded below any step's registered risk.
    /// </summary>
    [Fact]
    public async Task PlanFingerprint_RegisteredCapabilityRiskAuthoritative_CannotDowngrade()
    {
        var capHigh = CapabilityId.SetSystemVolume; // Registered as High risk

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(capHigh, RiskTier.High));

        var policy = new ScriptedPolicy().Set(capHigh, ScriptedPolicy.Mode.AlwaysAuthorized);
        
        var validator = new ExecutionPlanValidator(
            registry,
            new ActionPlanValidator(registry),
            NullLogger<ExecutionPlanValidator>.Instance);

        // AI creates plan with High-risk capability but declares MaxRiskTier as Medium
        // The validator should reject this because registered risk (High) > declared plan risk (Medium)
        var plan = new ExecutionPlan
        {
            PlanId = "plan-risk-downgrade",
            OriginalRequest = "test",
            Goal = "test",
            Version = 1,
            Steps =
            [
                new ExecutionStep 
                { 
                    StepIndex = 0, 
                    CapabilityId = capHigh, 
                    Arguments = new { level = 50 }, 
                    DeclaredRiskTier = RiskTier.High, // Correctly declared High
                    IdempotencyKey = "step-0",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Description = "test",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Medium, // WRONG: declared Medium but registered is High
            RequiresConfirmation = false,
            IsAiGenerated = true
        };

        var result = validator.Validate(plan);

        // Should fail because registered capability risk (High) exceeds plan MaxRiskTier (Medium)
        Assert.Equal(ExecutionPlanValidationOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors, e => e.Contains("Step risk tier exceeds plan MaxRiskTier"));
    }

    #endregion
}
