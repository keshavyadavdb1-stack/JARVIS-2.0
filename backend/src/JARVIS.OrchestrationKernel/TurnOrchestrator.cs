using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// IFC-OK-01 — IOrchestrateTurn
/// Drives one classified request through the full turn state machine.
/// Interface Spec §2.5, State Machine §6.1.
///
/// INVARIANT: Every capability invocation was preceded by IFC-PT-01. No exceptions.
/// INVARIANT: RequiresConfirmation is resolved via a real round-trip through
///            IFC-PS-02 (IPermissionPromptSurface) and exactly one re-authorization —
///            a cancelled or unresolved prompt resolves to Denied, never Authorized.
/// INVARIANT: All downstream errors are wrapped into TurnOutcome — no unhandled exception escapes.
/// INVARIANT: No provider SDK, OS API, or database code in this class — ports only (ADR-008).
///
/// C# does not allow yield in catch clauses, so the streaming is implemented via
/// a Channel that the state machine writes to on a background task.
/// </summary>
internal sealed partial class TurnOrchestrator : IOrchestrateTurn
{
    private readonly IRequestClassifier    _classifier;
    private readonly IPlanProposalDraft    _planner;
    private readonly IActionPlanValidation _planValidator;
    private readonly IAuthorizeExecution   _policy;
    private readonly IInvokeCapability     _capabilities;
    private readonly IAssembleContext      _context;
    private readonly IGenerate             _generate;
    private readonly IProposePlan          _proposePlan;
    private readonly IJarvisLogger         _logger;
    private readonly IEventBus             _eventBus;
    private readonly IPermissionPromptSurface _promptSurface;
    private readonly ICapabilityRegistry   _capabilityRegistry;
    private readonly ILogger<TurnOrchestrator> _diagLogger;
    private readonly IEntityContextTracker    _entityContextTracker;
    private readonly ConversationalFallbackService? _fallbackService;
    private readonly IDashboardAnalytics? _analytics;
    private readonly AICompoundDecomposer? _aiDecomposer;  // Phase 2: AI-powered compound decomposition
    private readonly ICompoundCompiler? _compoundCompiler;  // Prompt Compiler v1

    // Universal Task Planner & Execution Engine (NEW)
    private readonly ITaskPlanner _taskPlanner;
    private readonly IExecutionPlanValidator _executionPlanValidator;
    private readonly ITaskOrchestrator _taskOrchestrator;
    private readonly IAuthorizationGate _authorizationGate;
    private readonly IPlanPersistence _planPersistence;
    private readonly IVerificationEngine _verificationEngine;
    private readonly ICapabilityArgumentSchemaProvider? _argumentSchemas;
    private readonly ICapabilityAvailability? _capabilityAvailability;

    public TurnOrchestrator(
        IRequestClassifier classifier,
        IPlanProposalDraft planner,
        IActionPlanValidation planValidator,
        IAuthorizeExecution policy,
        IInvokeCapability capabilities,
        IAssembleContext context,
        IGenerate generate,
        IProposePlan proposePlan,
        IJarvisLogger logger,
        IEventBus eventBus,
        IPermissionPromptSurface promptSurface,
        ICapabilityRegistry capabilityRegistry,
        ILogger<TurnOrchestrator> diagLogger,
        IEntityContextTracker entityContextTracker,
        ConversationalFallbackService? fallbackService = null,
        IDashboardAnalytics? analytics = null,
        AICompoundDecomposer? aiDecomposer = null,  // Phase 2: Optional AI decomposer
        ICompoundCompiler? compoundCompiler = null,  // Prompt Compiler v1
        ITaskPlanner? taskPlanner = null,
        IExecutionPlanValidator? executionPlanValidator = null,
        ITaskOrchestrator? taskOrchestrator = null,
        IAuthorizationGate? authorizationGate = null,
        IPlanPersistence? planPersistence = null,
        IVerificationEngine? verificationEngine = null,
        ICapabilityArgumentSchemaProvider? argumentSchemas = null,
        IApprovalDetails? approvalDetails = null,
        ICapabilityAvailability? capabilityAvailability = null,
        ResultReasoner? resultReasoner = null)
    {
        _approvalDetails  = approvalDetails;
        _argumentSchemas  = argumentSchemas;
        _capabilityAvailability = capabilityAvailability;
        _classifier       = classifier;
        _planner          = planner;
        _planValidator    = planValidator;
        _policy           = policy;
        _capabilities     = capabilities;
        _context          = context;
        _generate         = generate;
        _proposePlan      = proposePlan;
        _logger           = logger;
        _eventBus         = eventBus;
        _promptSurface    = promptSurface;
        _capabilityRegistry = capabilityRegistry;
        _diagLogger       = diagLogger;
        _entityContextTracker = entityContextTracker;
        _fallbackService  = fallbackService;
        _analytics        = analytics;
        _aiDecomposer     = aiDecomposer;  // Phase 2: Store AI decomposer
        _compoundCompiler = compoundCompiler;  // Prompt Compiler v1

        // Universal Task Planner & Execution Engine
        _taskPlanner = taskPlanner!;
        _executionPlanValidator = executionPlanValidator!;
        _taskOrchestrator = taskOrchestrator!;
        _authorizationGate = authorizationGate!;
        _planPersistence = planPersistence!;
        _verificationEngine = verificationEngine!;

        _resultReasoner = resultReasoner;
        _resultContextLifetime = resultReasoner is null ? null : eventBus.Subscribe<SessionClosed>(closed =>
        {
            resultReasoner.RecentResults.RemoveSession(closed.SessionId);
            return Task.CompletedTask;
        });
    }

    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(2);

    public async IAsyncEnumerable<TurnStateUpdate> OrchestrateAsync(
        ClassifiedRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Use an unbounded channel to decouple the state machine from the caller.
        // The state machine runs on a background task; caller reads from the channel.
        // This sidesteps C#'s restriction on yield-in-catch and try-with-catch.
        var channel = Channel.CreateUnbounded<TurnStateUpdate>(
            new UnboundedChannelOptions { SingleWriter = true });
        string? startedActionNote = null;

        var machineTask = Task.Run(async () =>
        {
            try
            {
                await RunStateMachineAsync(request, channel.Writer, cancellationToken);
            }
            catch (OperationCanceledException ex)
            {
                startedActionNote = (ex as StartedActionCanceledException)?.Message;
                channel.Writer.TryWrite(Terminal(request.CorrelationId, TurnState.Cancelled, startedActionNote ?? "Cancelled"));
            }
            catch (Exception ex)
            {
                _diagLogger.LogError(ex, "Unhandled exception in turn state machine {Corr}",
                    request.CorrelationId);
                channel.Writer.TryWrite(
                    Terminal(request.CorrelationId, TurnState.Failed, null, ex.Message));
            }
            finally
            {
                channel.Writer.Complete();
            }
        }, CancellationToken.None);

        // F35: after a cancel, wait briefly for the running action to stop: only then is it known
        // whether it had already changed something.
        using var reading = new CancellationTokenSource();
        using var onCancel = cancellationToken.Register(() => reading.CancelAfter(CancelGrace));
        await foreach (var update in channel.Reader.ReadAllAsync(reading.Token))
        {
            if (!cancellationToken.IsCancellationRequested)
                yield return update;
        }

        await machineTask; // Surface any unobserved task exception
        if (!cancellationToken.IsCancellationRequested) yield break;
        if (startedActionNote is null) throw new OperationCanceledException(cancellationToken);
        yield return Terminal(request.CorrelationId, TurnState.Cancelled, startedActionNote);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // State machine — writes to the channel, never yields directly
    // ─────────────────────────────────────────────────────────────────────────

    private async Task RunStateMachineAsync(
        ClassifiedRequest request,
        ChannelWriter<TurnStateUpdate> writer,
        CancellationToken ct)
    {
        var corr = request.CorrelationId;

        await writer.WriteAsync(State(corr, TurnState.Routed), ct);

        switch (request.Classification.Type)
        {
            case RequestType.DeterministicCommand:
                await RunDeterministicAsync(request, writer, ct);
                break;
            case RequestType.Conversational:
                await RunConversationalAsync(request, writer, ct);
                break;
            case RequestType.ActionableAmbiguous:
                await RunActionableAsync(request, writer, ct);
                break;
            default:
                await RunConversationalAsync(request, writer, ct);
                break;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // DETERMINISTIC COMMAND — no AI, no network (canonical §7.2, Invariant 1)
    // ─────────────────────────────────────────────────────────────────────────
    private async Task RunDeterministicAsync(
        ClassifiedRequest request, ChannelWriter<TurnStateUpdate> writer, CancellationToken ct)
    {
        var corr = request.CorrelationId;
        
        var capIdValue = request.Classification.CapabilityId?.Value ?? "(null)";
        _diagLogger.LogInformation("[TurnOrch] RunDeterministicAsync: CapabilityId={CapId}, IntentName={Intent}, IsAttended={IsAttended}", 
            capIdValue, request.Classification.IntentName ?? "(null)", request.IsAttendedSession);
        
        if (request.Classification.IntentName == RequestClassifier.ConditionalIntent)
        {
            var conditionalText = request.Classification.Entities?.GetValueOrDefault("requestText") as string
                ?? request.OriginalText;
            var conditional = ConditionalCommand.TryParse(conditionalText)
                ?? ConditionalCommand.TryParseConditionQuery(conditionalText);
            if (conditional is not null)
            {
                await RunConditionalAsync(request, conditional, writer, ct);
                return;
            }
        }

        // Structure-driven local execution: readings plus a comparison, assessment,
        // explanation, filtering or ranking requirement run only the required reads
        // here; the reasoning requirement is reported honestly as pending.
        var requestStructure = CompoundCommandParser.ParseStructure(
            CompoundCommandParser.ReadFailureInstruction(request.OriginalText)?.Actions ?? request.OriginalText);
        var structurePlanned = requestStructure.Requirements.Where(requirement => requirement.IsPlannedOperation).ToArray();
        if (structurePlanned.Length > 0 &&
            requestStructure.Requirements.Any(requirement => requirement.IsResponseRequirement) &&
            (requestStructure.HasUnresolvedRequirement ||
             requestStructure.HasUnresolvedClause ||
             requestStructure.Requirements.Any(requirement => requirement.IsResponseRequirement && !requirement.HandledByCapability)))
        {
            var hasUnresolvedRequirement = requestStructure.HasUnresolvedRequirement ||
                requestStructure.HasUnresolvedClause ||
                requestStructure.Requirements.Any(requirement => requirement.IsExecutable &&
                    requirement.Match is null && !requirement.HandledByCapability);
            if (hasUnresolvedRequirement)
            {
                var unclearText = requestStructure.Clauses
                    .Where(clause => clause.Polarity == RequestPolarity.Positive)
                    .FirstOrDefault(clause => clause.Role == RequestClauseRole.Unresolved ||
                        requestStructure.Requirements.Any(requirement => requirement.SourceClauseIndex == clause.Index &&
                            (requirement.Unresolved || (requirement.IsResponseRequirement && requirement.InputRequirementIds.Count == 0))))?.Text
                    ?? requestStructure.OriginalText;
                await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                    $"I couldn't tell what to compare or assess for ‘{unclearText}’. Please rephrase the request. I haven't started the rest."), ct);
                return;
            }
            var plannedSegments = requestStructure.Requirements
                .Where(requirement => requirement.IsPlannedOperation &&
                    (requirement.Kind == RequestRequirementKind.Condition || requirement.Match is not null || requirement.HandledByCapability))
                .Select(requirement => requirement.SourceText)
                .Where(segment => !string.IsNullOrWhiteSpace(segment))
                .ToArray();
            if (plannedSegments.Length > 0)
            {
                if (HasConflictingActions(plannedSegments))
                {
                    await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                        "The request both asks for and forbids the same action. Which should I follow?"), ct);
                    return;
                }
                await RunCompoundAsync(request,
                    new CompoundSplit { Segments = plannedSegments, CoordinationType = "and" }, writer, ct);
                return;
            }
        }

        if (CompoundCommandParser.TrySplitActionable(request.OriginalText) is { } split)
        {
            var unclear = split.Segments.Where((segment, index) =>
                !CompoundCommandParser.CanRepresentLocally(segment, split.Segments.Take(index))).FirstOrDefault();
            if (unclear is not null)
            {
                await writer.WriteAsync(Terminal(corr, TurnState.Clarifying, ConditionalCommand.TryParse(unclear) is not null
                    ? $"I can check a condition only as a request of its own. Please ask for ‘{unclear}’ separately. I haven't started the rest."
                    : $"What would you like me to do for ‘{unclear}’? I haven't started the rest."), ct);
                return;
            }
            if (HasConflictingActions(split.Segments))
            {
                await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                    "The request both asks for and forbids the same action. Which should I follow?"), ct);
                return;
            }
            await RunCompoundAsync(request, split, writer, ct);
            return;
        }

        // Handle negated commands - respond conversationally instead of executing
        // Only reached if NOT a compound command (or compound detection failed)
        if (request.Classification.IntentName == "NegatedCommand")
        {
            var action = CompoundCommandParser.ProhibitedActionText(request.OriginalText);
            var negatedResponse = action is null ? "I won't do that." : $"I won't {action}.";
            await writer.WriteAsync(Terminal(corr, TurnState.Presented, negatedResponse), ct);
            return;
        }
        
        if (request.Classification.IntentName == "UnsupportedResourceOperation")
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Unsupported,
                request.Classification.Entities?.GetValueOrDefault("message")?.ToString() ?? "This request isn't supported."), ct);
            return;
        }

        if (request.Classification.IntentName == "MemoryScopeNeeded")
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying, MemoryScopeQuestion), ct);
            return;
        }

        if (request.Classification.IntentName == "VideoSourceNeeded")
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                "Which player or video link should I use? If the video is already in front of you, click its Start or Play button."), ct);
            return;
        }

        if (request.Classification.IntentName == "DriveReferenceAmbiguous")
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                request.Classification.Entities?.GetValueOrDefault("message")?.ToString()
                ?? JARVIS.Understanding.DriveRequest.AmbiguousMessage), ct);
            return;
        }

        // "minimize it" with nothing to refer to must ask, not look for a window with "it" in its title.
        if (request.Classification.CapabilityId is { } named &&
            StepReferences.UnresolvedArgument(named, request.Classification.Entities) is { } unresolved)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                StepReferences.Question(request.OriginalText, unresolved.Kinds)), ct);
            return;
        }

        // EXISTING: Single deterministic command flow
        await writer.WriteAsync(State(corr, TurnState.Understood,
            "Understanding your request..."), ct);

        // Use CapabilityId directly if provided, otherwise fall back to legacy mapping
        var capabilityId = request.Classification.CapabilityId 
                           ?? ResolveCapabilityId(request.Classification);
        
        _diagLogger.LogInformation("[TurnOrch] Resolved CapabilityId: {CapId}", capabilityId.Value);
        
        if (string.IsNullOrWhiteSpace(capabilityId.Value))
        {
            await writer.WriteAsync(
                Terminal(corr, TurnState.Failed, "Error: Could not resolve capability."), ct);
            return;
        }

        if (_capabilityAvailability?.UnavailableReason(capabilityId) is { } unavailable)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Unsupported, unavailable), ct);
            return;
        }

        if (capabilityId == CapabilityId.CancelSchedule && request.Classification.Entities is { } cancellation &&
            !ReminderCommandParser.IsCancellationScopePreserved(request.OriginalText, cancellation))
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying, "Which reminders, alarms, or timers should I cancel?"), ct);
            return;
        }

        ExecutionPlan plan;
        if (request.Classification.IsAiClassified)
        {
            var validated = await ValidateAiClassifiedStepAsync(request, capabilityId, writer, ct);
            if (validated is null) return;
            plan = validated;
        }
        else
        {
            plan = AppendLocalStep(CreateLocalPlan(request, 1, TimeSpan.FromSeconds(30)), capabilityId,
                request.Classification.Entities ?? new Dictionary<string, object>(), 0, []);
        }
        var execution = await DispatchLocalStepAsync(request, plan, new LocalTaskOrchestrator.ExecutionRun(null), writer, ct);
        var result = ExecutionResult(execution);
        if (result.Outcome != CapabilityResultOutcome.Success)
        {
            var state = result.Outcome switch
            {
                CapabilityResultOutcome.PartialSuccess => TurnState.PartialSuccess,
                CapabilityResultOutcome.Indeterminate => TurnState.Indeterminate,
                _ => result.FailureCause switch
                {
                    CapabilityFailureCause.Unauthorized => TurnState.Denied,
                    CapabilityFailureCause.ClarificationRequired => TurnState.Clarifying,
                    CapabilityFailureCause.Unsupported => TurnState.Unsupported,
                    _ => TurnState.Failed
                }
            };
            await writer.WriteAsync(Terminal(corr, state, ComposeIncompleteResult(result)), ct);
            return;
        }

        // Track entity for pronoun resolution (FEAT-CTX-001)
        await _entityContextTracker.TrackEntityAsync(
            sessionId: request.SessionId,
            capabilityId: capabilityId,
            outputPayload: result.OutputPayload,
            correlationId: request.CorrelationId,
            ct: ct);

        // Record command execution for dashboard analytics (Phase 4 Feature 5)
        if (_analytics != null && !DeterministicCommandMatcher.HasRestrictedMemoryLifetime(request.OriginalText))
        {
            try
            {
                await _analytics.RecordCommandExecutionAsync(new CommandExecutionRecord
                {
                    CommandText = request.OriginalText,
                    CapabilityId = capabilityId.ToString(),
                    Status = result.Outcome == CapabilityResultOutcome.Success ? "success" : "failure",
                    ExecutedAt = DateTime.UtcNow,
                    ExecutionTimeMs = null, // TODO: Add timing when available
                    UserSessionId = request.SessionId.ToString(),
                    ErrorMessage = result.FailureMessage
                }, ct);
            }
            catch (Exception ex)
            {
                _diagLogger.LogWarning(ex, "[Analytics] Failed to record command execution");
            }
        }

        var singleReasoning = await ReasonAboutResultsAsync(request, requestStructure, [execution], ct);
        await writer.WriteAsync(State(corr, TurnState.Composing), ct);
        var response = ComposeAssistantReply([ComposeStepReply(execution, request.Classification.IntentName)]);
        if (singleReasoning.DisplayText.Length > 0)
            response = response + " " + singleReasoning.DisplayText;
        Console.WriteLine($"[TurnOrch] About to send Terminal update with response: '{response}'");
        var singleState = singleReasoning.Satisfied ? TurnState.Presented : TurnState.PartialSuccess;
        await writer.WriteAsync(Terminal(corr, singleState, response,
            completion: singleState != TurnState.Presented ? TurnCompletion.None
                : request.Classification.IntentName == "GenerateText" ? TurnCompletion.Conversation : TurnCompletion.CapabilityCompleted), ct);
    }

    /// <summary>
    /// An AI-classified command is a free-form model choice: it passes the same argument contract,
    /// AI plan validation and user review gate as an AI plan before shared dispatch runs.
    /// Returns the validated plan, or null after writing the terminal rejection/clarification.
    /// </summary>
    private async Task<ExecutionPlan?> ValidateAiClassifiedStepAsync(
        ClassifiedRequest request, CapabilityId capabilityId, ChannelWriter<TurnStateUpdate> writer, CancellationToken ct)
    {
        var corr = request.CorrelationId;
        var arguments = request.Classification.Entities ?? new Dictionary<string, object>();
        if ((_capabilities as ICapabilityArgumentValidation)?.ValidateArguments(capabilityId, arguments) is { } invalid)
        {
            var state = invalid.FailureCause == CapabilityFailureCause.ClarificationRequired
                ? TurnState.Clarifying : TurnState.Failed;
            await writer.WriteAsync(Terminal(corr, state, ComposeIncompleteResult(invalid)), ct);
            return null;
        }

        var plan = AppendLocalStep(CreateLocalPlan(request, 1, TimeSpan.FromSeconds(30)) with { IsAiGenerated = true },
            capabilityId, arguments, 0, []);
        var expected = new DeterministicMatch?[]
        {
            DeterministicCommandMatcher.TryMatch(request.OriginalText) is { } match &&
            _capabilityRegistry.TryGetMetadata(match.CapabilityId, out _) ? match : null
        };
        var reviewIntent = !MatchesKnownIntent(plan, expected);
        if (reviewIntent)
            plan = plan with { RequiresConfirmation = true };

        await writer.WriteAsync(State(corr, TurnState.Validated), ct);
        var validation = _executionPlanValidator.Validate(plan);
        if (validation.Outcome == ExecutionPlanValidationOutcome.Invalid)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Failed,
                $"Error: {string.Join("; ", validation.Errors)}"), ct);
            return null;
        }

        if (validation.Outcome != ExecutionPlanValidationOutcome.RequiresConfirmation)
            return plan;

        if (!request.IsAttendedSession)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Denied,
                "Denied: This plan needs your approval, which cannot be given in an unattended session."), ct);
            return null;
        }

        await writer.WriteAsync(State(corr, TurnState.Clarifying,
            "Does this plan cover the actions and constraints you asked for?"), ct);
        var promptSpec = new JARVIS.Contracts.Authorization.ConfirmationPromptSpec
        {
            PromptId = $"AI-STEP:{plan.PlanId}:{corr}",
            CapabilityId = capabilityId.Value,
            CapabilityDisplayName = _capabilityRegistry.TryGetMetadata(capabilityId, out var metadata) && metadata is not null
                ? metadata.DisplayName : capabilityId.Value,
            RiskTier = (JARVIS.Contracts.Authorization.RiskTierDisplay)(int)plan.MaxRiskTier,
            ScopeDescription = DescribeProposedStep(plan.Steps[0], reviewIntent),
            RequestingModuleIdentity = JARVIS.Contracts.Common.ModuleIdentity.OrchestrationKernel,
            AvailableScopes = [PermissionGrantScope.AllowOnce, PermissionGrantScope.DenyOnce],
            Details = string.Join(Environment.NewLine, plan.Steps
                .Where(s => s.CapabilityId == CapabilityId.DeleteFolder || s.CapabilityId == CapabilityId.DeleteFile)
                .Select(s => _approvalDetails?.Describe(s.CapabilityId, s.Arguments)).OfType<string>())
        };

        PermissionGrantScope planScope;
        try
        {
            planScope = await _promptSurface.ShowPromptAsync(promptSpec, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Denied,
                "Denied: Plan approval cancelled — denied (fail-closed)."), ct);
            return null;
        }

        _logger.LogAudit(new AuditEntry
        {
            EventCode = planScope == PermissionGrantScope.AllowOnce ? "PLAN-APPROVED" : "PLAN-DENIED",
            CorrelationId = corr,
            ActorModuleIdentity = JARVIS.Contracts.Common.ModuleIdentity.OrchestrationKernel,
            CapabilityId = capabilityId.Value,
            Outcome = planScope.ToString(),
            Detail = $"AI-classified step {plan.PlanId}: user answered the approval prompt",
            Timestamp = DateTimeOffset.UtcNow,
            IsSecurityRelevant = true
        });

        if (planScope != PermissionGrantScope.AllowOnce)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Denied,
                "What should I change in the proposed steps?"), ct);
            return null;
        }
        return plan;
    }

    // ────────────────────────────────────────────────────────────────────────
    // COMPOUND COMMAND — Sequential execution with per-step authorization
    // Per ADR-041: Compound Command Sequential Execution
    // ────────────────────────────────────────────────────────────────────────
    /// <summary>Reads the window in front (replaced in tests).</summary>
    internal IForegroundWindow ForegroundWindow { get; set; } = new Win32ForegroundWindow();

    private async Task RunCompoundAsync(
        ClassifiedRequest request,
        CompoundSplit split,
        ChannelWriter<TurnStateUpdate> writer,
        CancellationToken ct)
    {
        var corr = request.CorrelationId;
        var totalSteps = split.Segments.Count;
        var requestStructure = CompoundCommandParser.ParseStructure(request.OriginalText);
        await writer.WriteAsync(State(corr, TurnState.Understood,
            "Working on your request"), ct);

        // Session reference used for just-in-time per-segment classification
        // (pronoun resolution reads the EntityContextStack scoped to this session).
        var sessionRef = new SessionContextReference(request.SessionId, request.CorrelationId);

        var individualResults = new List<CapabilityResult>();
        var stepResults = new List<StepExecutionResult>();
        var outcomes = new List<SegmentOutcome>();
        string? openedDirectoryStep = null;
        // What earlier steps of this command opened, created or found, for "it" and "that file".
        var entities = new List<StepReferences.Entity>();
        string? unresolved = null;
        int executedCount = 0;
        var startTime = DateTimeOffset.UtcNow;
        var promptWait = new PromptWait();
        // Time spent waiting on purpose ("wait 2 seconds") or for a launched app's window
        // does not count against the step time limit.
        var notWorking = TimeSpan.Zero;
        _promptWait.Value = promptWait;
        var targets = new LocalTaskOrchestrator.ExecutionTargets(ForegroundWindow, TimeSpan.FromSeconds(6));
        var run = new LocalTaskOrchestrator.ExecutionRun(targets);

        // ADR-041 hard timeout caps by segment count
        var maxTimeout = totalSteps switch
        {
            2 => TimeSpan.FromSeconds(5),
            3 => TimeSpan.FromSeconds(8),
            4 => TimeSpan.FromSeconds(12),
            5 => TimeSpan.FromSeconds(15),
            _ => TimeSpan.FromSeconds(15)
        };

        var plan = CreateLocalPlan(request, totalSteps, maxTimeout);

        // Just-in-time classification carrier: each segment is classified exactly once.
        // Segments are classified locally after the preceding result is available.
        ClassificationResult? pending = null;
        // Classifies the next segment ahead of time; a wait step needs no classification.
        Task<ClassificationResult?> ClassifyNextAsync(int j) =>
            CompoundCommandParser.TryParseWait(split.Segments[j]) is not null
                ? Task.FromResult<ClassificationResult?>(null)
                : Task.FromResult<ClassificationResult?>(ClassifySegment(j));
        // "bring it into focus" is classified with its reference marked, so the argument it fills is
        // known and can be bound to the earlier step's output. A clause whose reference fills no such
        // argument ("mute it") is classified as written.
        ClassificationResult ClassifySegment(int j)
        {
            if (j > 0 && SegmentReference.Find(split.Segments[j]) is { } marked)
            {
                var result = _classifier.Classify(marked.Text, sessionRef);
                if (result.RequestType == RequestType.DeterministicCommand && result.CapabilityId is { } id &&
                    StepReferences.ReferenceArgument(id, result.ExtractedEntities as IReadOnlyDictionary<string, object>) is not null)
                    return result;
            }
            return _classifier.Classify(split.Segments[j], sessionRef);
        }

        for (int i = 0; i < totalSteps; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (split.FailurePolicy == StepFailurePolicy.StopOnFailure &&
                outcomes.Any(outcome => (split.FailurePolicyStep is null || outcome.Index == split.FailurePolicyStep) &&
                    outcome.Status != SegmentStatus.Executed && outcome.IntentName != "NegatedCommand"))
            {
                for (var remaining = i; remaining < totalSteps; remaining++)
                    outcomes.Add(new SegmentOutcome
                    {
                        Index = remaining, Status = SegmentStatus.Skipped,
                        Message = $"Skipped \"{split.Segments[remaining]}\" because you asked me to stop after the failure."
                    });
                break;
            }
            // Global timeout guard — steps not run are reported, never silently dropped,
            // so the turn cannot claim full success.
            if (DateTimeOffset.UtcNow - startTime - promptWait.Total - notWorking - targets.WaitTime > maxTimeout)
            {
                for (int j = i; j < totalSteps; j++)
                {
                    outcomes.Add(new SegmentOutcome
                    {
                        Index = j,
                        IntentName = null,
                        Status = SegmentStatus.Failed,
                        Message = $"Not run: '{split.Segments[j]}' (time limit of {maxTimeout.TotalSeconds:0}s exceeded)"
                    });
                }
                break;
            }

            await writer.WriteAsync(State(corr, TurnState.Understood,
                "Working on your request"), ct);

            // "wait 2 seconds" between steps
            if (CompoundCommandParser.TryParseWait(split.Segments[i]) is { } pause)
            {
                pending = null;
                await Task.Delay(pause, ct);
                notWorking += pause;
                executedCount++;
                outcomes.Add(new SegmentOutcome
                {
                    Index = i,
                    IntentName = "Wait",
                    Status = SegmentStatus.Executed,
                    Message = $"Waited {pause.TotalSeconds:0.#} second{(pause.TotalSeconds == 1 ? "" : "s")}."
                });
                continue;
            }

            if (CompoundCommandParser.ProhibitedActionText(split.Segments[i]) is { } prohibitedAction)
            {
                pending = null;
                outcomes.Add(new SegmentOutcome
                {
                    Index = i, IntentName = "NegatedCommand", Status = SegmentStatus.Skipped,
                    Message = $"Skipped: I won't {prohibitedAction}."
                });
                continue;
            }

            // Consume pre-computed classification, or classify this segment now
            ClassificationResult classification;
            if (pending is not null)
            {
                classification = pending;
                pending = null;
            }
            else
            {
                classification = ClassifySegment(i);
            }

            // A read-only condition query inside a compound runs through the existing
            // conditional check path (no action, normal authorization on the readings).
            if (classification.RequestType == RequestType.DeterministicCommand &&
                classification.IntentName == RequestClassifier.ConditionalIntent)
            {
                var conditionText = classification.ExtractedEntities?.GetValueOrDefault("requestText") as string
                    ?? split.Segments[i];
                var conditional = ConditionalCommand.TryParseConditionQuery(conditionText) ??
                    ConditionalCommand.TryParse(conditionText);
                if (conditional is { ReportsCondition: true })
                {
                    if (conditional.Condition.Kind == ConditionKind.PreviousStepFailed)
                    {
                        outcomes.Add(new SegmentOutcome
                        {
                            Index = i, IntentName = classification.IntentName,
                            Status = SegmentStatus.ClarificationRequired,
                            Message = "I can't carry one request's result over to the next."
                        });
                    }
                    else
                    {
                        var check = await CheckConditionAsync(request, conditional.Condition, writer, ct);
                        if (check.Holds is not null)
                        {
                            executedCount++;
                            outcomes.Add(new SegmentOutcome
                            {
                                Index = i, IntentName = classification.IntentName,
                                Status = SegmentStatus.Executed, Message = check.Finding
                            });
                        }
                        else
                        {
                            outcomes.Add(new SegmentOutcome
                            {
                                Index = i, IntentName = classification.IntentName,
                                Status = check.Denied ? SegmentStatus.Denied : SegmentStatus.ClarificationRequired,
                                Message = check.Finding
                            });
                        }
                    }
                    continue;
                }
            }

            // Non-executable segment ? skip, do NOT cascade (continue to next segment)
            if (classification.RequestType != RequestType.DeterministicCommand)
            {
                unresolved ??= split.Segments[i];
                outcomes.Add(new SegmentOutcome
                {
                    Index = i,
                    IntentName = classification.IntentName,
                    Status = SegmentStatus.Skipped,
                    Message = "I left that unclear action pending."
                });
                continue;
            }

            // Negated command segment ? explicitly skip with informative message
            if (classification.IntentName == "NegatedCommand")
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = i,
                    IntentName = "NegatedCommand",
                    Status = SegmentStatus.Skipped,
                    Message = $"Skipped: I won't do that."
                });
                if (i < totalSteps - 1)
                    pending = await ClassifyNextAsync(i + 1);
                continue;
            }

            if (classification.IntentName is "UnsupportedResourceOperation" or "MemoryScopeNeeded" or "VideoSourceNeeded")
            {
                var unsupported = classification.IntentName == "UnsupportedResourceOperation";
                outcomes.Add(new SegmentOutcome
                {
                    Index = i, IntentName = classification.IntentName,
                    Status = unsupported ? SegmentStatus.Unsupported : SegmentStatus.ClarificationRequired,
                    Message = classification.IntentName switch
                    {
                        "UnsupportedResourceOperation" => classification.ExtractedEntities?.GetValueOrDefault("message")?.ToString()
                                                          ?? "This request isn't supported.",
                        "MemoryScopeNeeded" => MemoryScopeQuestion,
                        _ => "Which player or video link should I use?"
                    }
                });
                continue;
            }

            if (classification.IntentName == "DriveReferenceAmbiguous")
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = i, IntentName = classification.IntentName,
                    Status = SegmentStatus.ClarificationRequired,
                    Message = classification.ExtractedEntities?.GetValueOrDefault("message")?.ToString()
                              ?? JARVIS.Understanding.DriveRequest.AmbiguousMessage
                });
                if (i < totalSteps - 1) pending = await ClassifyNextAsync(i + 1);
                continue;
            }

            var step = ToStep(classification);
            var capabilityId = step.CapabilityId ?? ResolveCapabilityId(step);

            if (string.IsNullOrWhiteSpace(capabilityId.Value))
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = i,
                    IntentName = step.IntentName,
                    Status = SegmentStatus.Failed,
                    Message = "Could not resolve capability"
                });
                if (i < totalSteps - 1)
                    pending = await ClassifyNextAsync(i + 1);
                continue;
            }

            if (_capabilityAvailability?.UnavailableReason(capabilityId) is { } unavailable)
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = i, IntentName = step.IntentName,
                    Status = SegmentStatus.Unsupported, Message = unavailable
                });
                if (i < totalSteps - 1)
                    pending = await ClassifyNextAsync(i + 1);
                continue;
            }

            // Build arguments from step entities + context from previous step
            var arguments = BuildStepArguments(step);

            // "open spotify and minimize it": when an earlier step of this command did not
            // complete, "it" would resolve to something from an earlier turn instead.
            var filled = StepReferences.ReferenceArgument(capabilityId, arguments);
            if ((filled is not null || PronounResolver.HasBackReference(split.Segments[i])) &&
                outcomes.Any(o => o.Status != SegmentStatus.Executed && o.IntentName != "NegatedCommand"))
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = i, IntentName = step.IntentName, Status = SegmentStatus.Skipped,
                    Message = capabilityId == CapabilityId.CopyFile && filled?.Argument != "destinationPath"
                        ? "I skipped the copy because the earlier step didn't identify the file."
                        : $"I skipped \"{split.Segments[i]}\" because the earlier step it refers to didn't complete."
                });
                if (i < totalSteps - 1)
                    pending = await ClassifyNextAsync(i + 1);
                continue;
            }

            IReadOnlyList<StepInputBinding> bindings = [];
            if (filled is { } slot && SegmentReference.Find(split.Segments[i]) is { } reference)
            {
                var resolution = StepReferences.Resolve(reference, slot.Argument, slot.Kinds, entities);
                arguments.Remove(slot.Argument);
                if (resolution.Binding is { } binding)
                    bindings = [binding];
                else if (resolution.Literal is { } literal)
                    arguments[resolution.Argument!] = literal;
                else if (entities.Count == 0 || reference.Definite)
                {
                    // No earlier step of this command was about a file, folder or window, so the words
                    // point at the conversation: classify the clause as written, with session context.
                    classification = _classifier.Classify(split.Segments[i], sessionRef);
                    step = ToStep(classification);
                    arguments = classification.RequestType == RequestType.DeterministicCommand &&
                                (step.CapabilityId ?? ResolveCapabilityId(step)) == capabilityId
                        ? BuildStepArguments(step) : new() { [slot.Argument] = SegmentReference.Placeholder };
                }
                else
                {
                    outcomes.Add(new SegmentOutcome
                    {
                        Index = i, IntentName = step.IntentName,
                        Status = resolution.Entity is { Kind: ReferredEntity.File, Count: 0 }
                            ? SegmentStatus.Skipped : SegmentStatus.ClarificationRequired,
                        Message = StepReferences.Question(split.Segments[i], slot.Kinds, resolution.Entity)
                    });
                    if (i < totalSteps - 1)
                        pending = await ClassifyNextAsync(i + 1);
                    continue;
                }
            }
            if (StepReferences.UnresolvedArgument(capabilityId, arguments) is { } unknown)
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = i, IntentName = step.IntentName, Status = SegmentStatus.ClarificationRequired,
                    Message = StepReferences.Question(split.Segments[i], unknown.Kinds)
                });
                if (i < totalSteps - 1)
                    pending = await ClassifyNextAsync(i + 1);
                continue;
            }

            var folderOpen = capabilityId == CapabilityId.IntelligentSystemControl
                && System.Text.RegularExpressions.Regex.IsMatch(
                    arguments.GetValueOrDefault("Query")?.ToString() ?? "",
                    @"^(?:open|show|go to|navigate to|browse to)\s+(?:(?:the|my)\s+)?(?:folder\s+|(?:downloads|documents|desktop|pictures|music|videos|temp|appdata|program files)(?:\s+folder)?[.!]?$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (folderOpen)
                openedDirectoryStep = $"step-{i}";

            if (bindings.Count == 0 && capabilityId == CapabilityId.SearchFiles && openedDirectoryStep is { } source &&
                !arguments.Any(arg => arg.Key.Equals("searchPath", StringComparison.OrdinalIgnoreCase)))
            {
                var scope = new StepInputBinding("searchPath", source, "path");
                if (!TaskOutputBindings.TrySelect(run.Outputs, scope with { OutputPath = "action" }, out var action) ||
                    action.ValueKind != System.Text.Json.JsonValueKind.String || action.GetString() != "opened_folder" ||
                    !TaskOutputBindings.TrySelect(run.Outputs, scope, out var directory) ||
                    directory.ValueKind != System.Text.Json.JsonValueKind.String ||
                    directory.GetString() is not { } path || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
                {
                    outcomes.Add(new SegmentOutcome
                    {
                        Index = i, IntentName = step.IntentName, Status = SegmentStatus.Skipped,
                        Message = "I couldn't search the requested folder because it isn't available."
                    });
                    continue;
                }
                bindings = [scope];
            }

            if (capabilityId == CapabilityId.CancelSchedule &&
                !ReminderCommandParser.IsCancellationScopePreserved(split.Segments[i], arguments))
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = i, IntentName = step.IntentName, Status = SegmentStatus.Skipped,
                    Message = "Please specify exactly which reminders, alarms, or timers to cancel."
                });
                continue;
            }

            plan = AppendLocalStep(plan, capabilityId, arguments, i, bindings);
            var execution = await DispatchLocalStepAsync(request, plan, run, writer, ct, split.Segments[i]);
            var result = ExecutionResult(execution);
            stepResults.Add(execution);

            individualResults.Add(result);

            // Step failure/indeterminate ? record and continue (no cascade)
            if (result.Outcome != CapabilityResultOutcome.Success)
            {
                var failureMessage = ComposeIncompleteResult(result);
                outcomes.Add(new SegmentOutcome
                {
                    Index = i,
                    IntentName = step.IntentName,
                    Status = result.FailureCause switch
                    {
                        CapabilityFailureCause.Unauthorized => SegmentStatus.Denied,
                        CapabilityFailureCause.Unsupported => SegmentStatus.Unsupported,
                        CapabilityFailureCause.ClarificationRequired => SegmentStatus.ClarificationRequired,
                        _ => SegmentStatus.Failed
                    },
                    Message = failureMessage
                });
                if (i < totalSteps - 1)
                    pending = await ClassifyNextAsync(i + 1);
                continue;
            }

            // Step succeeded
            executedCount++;
            outcomes.Add(new SegmentOutcome
            {
                Index = i,
                IntentName = step.IntentName,
                Status = SegmentStatus.Executed,
                Message = ComposeStepReply(execution, step.IntentName)
            });

            // Track entity for pronoun resolution — between segments, so a later
            // segment's pronoun ("close it") can resolve to this step's entity.
            await _entityContextTracker.TrackEntityAsync(
                sessionId: request.SessionId,
                capabilityId: capabilityId,
                outputPayload: result.OutputPayload,
                correlationId: request.CorrelationId,
                ct: ct);

            entities.AddRange(StepReferences.Produced(i, capabilityId,
                execution.ResolvedArguments ?? arguments, run.Outputs));

            // Build context for the next step
            if (GetProp(result.OutputPayload, "action") == "opened_folder")
                openedDirectoryStep = execution.StepId;

            // Classify the next segment now (so GetGracePeriod can use both steps)
            // and apply the inter-step grace period (ADR-041).
            if (i < totalSteps - 1)
            {
                pending = await ClassifyNextAsync(i + 1);
                var grace = pending is null ? TimeSpan.Zero : CompoundCommandParser.GetGracePeriod(step, ToStep(pending));
                if (grace > TimeSpan.Zero)
                    await Task.Delay(grace, ct);
            }
        }

        var pendingReasoning = requestStructure.Requirements
            .Where(requirement => requirement.IsResponseRequirement && !requirement.HandledByCapability && !requirement.Unresolved)
            .ToArray();
        var reasoningText = string.Empty;
        var reasoningPending = pendingReasoning.Length > 0;
        if (ShouldInvokeResultReasoning(requestStructure))
        {
            var reasoning = await ReasonAboutResultsAsync(request, requestStructure, stepResults, ct);
            reasoningText = reasoning.DisplayText;
            reasoningPending = pendingReasoning.Length > 0 && (reasoning.Outcome is null || !reasoning.Satisfied);
            if (reasoningPending && reasoning.Outcome is null)
            {
                outcomes.Add(new SegmentOutcome
                {
                    Index = totalSteps,
                    IntentName = "RequirementReasoning",
                    Status = SegmentStatus.ClarificationRequired,
                    Message = ComposePendingReasoningMessage(pendingReasoning)
                });
            }
        }
        else if (reasoningPending)
        {
            outcomes.Add(new SegmentOutcome
            {
                Index = totalSteps,
                IntentName = "RequirementReasoning",
                Status = SegmentStatus.ClarificationRequired,
                Message = ComposePendingReasoningMessage(pendingReasoning)
            });
        }

        // Build final result with per-segment outcomes (no cascade: every segment
        // that was attempted has an entry here).
        var totalElapsed = DateTimeOffset.UtcNow - startTime;
        
        // Count actual execution outcomes from segment outcomes
        var failedCount = outcomes.Count(o => o.Status == SegmentStatus.Failed);
        var deniedCount = outcomes.Count(o => o.Status == SegmentStatus.Denied);
        
        // Distinguish intentional negations (user explicitly said "don't do X") from unsupported segments
        var intentionalSkipCount = outcomes.Count(o => o.IntentName == "NegatedCommand" && o.Status == SegmentStatus.Skipped);
        var unsupportedSkipCount = outcomes.Count(o => o.Status == SegmentStatus.Skipped && o.IntentName != "NegatedCommand");
        
        // Effective success count: executed steps + intentional negations (user intent satisfied)
        var effectiveSuccessCount = executedCount + intentionalSkipCount;
        bool someWorkCompleted = executedCount > 0 || individualResults.Any(r => r.Outcome == CapabilityResultOutcome.PartialSuccess);
        
        // Determine termination reason based on actual outcomes
        var terminationReason = effectiveSuccessCount == totalSteps
            ? "Success"
            : (someWorkCompleted ? "PartialSuccess" : "AllFailed");

        // FailedAtStep: first segment that Failed (not Denied/Skipped); null if none failed.
        // Uses SegmentStatus.Failed specifically — Denied and Skipped are not "failures"
        // in the retry/report sense. SegmentOutcomes carries the full per-segment story.
        var firstFailedIndex = outcomes
            .FirstOrDefault(o => o.Status == SegmentStatus.Failed)?.Index;

        var sequentialResult = new SequentialExecutionResult
        {
            CompletedSteps = executedCount,
            FailedAtStep = firstFailedIndex,
            TotalSteps = totalSteps,
            IndividualResults = individualResults,
            SegmentOutcomes = outcomes,
            TerminationReason = terminationReason,
            TotalElapsed = totalElapsed
        };

        // Compose final response (per-segment summary) and emit terminal state.
        // Final state logic:
        // - All steps satisfied (executed + intentional negations == totalSteps) ? Presented (Success)
        // - Some satisfied, some failed/denied/unsupported ? PartialSuccess
        // - No satisfied steps (all failed/denied/unsupported) ? Failed
        // - Cancellation ? Cancelled
        // Note: unsupported segments (Could not understand) count as failures, not successes
        // Intentional negations (NegatedCommand) count as successes (user intent honored)
        await writer.WriteAsync(State(corr, TurnState.Composing), ct);
        var response = ComposeCompoundResponse(sequentialResult);
        if (unresolved is not null)
            response += $" What would you like me to do for ‘{unresolved}’?";
        if (reasoningText.Length > 0)
            response += " " + reasoningText;
        
        TurnState finalState;
        if (ct.IsCancellationRequested)
        {
            finalState = TurnState.Cancelled;
        }
        else if (effectiveSuccessCount == totalSteps && !reasoningPending)
        {
            finalState = TurnState.Presented;
        }
        else if (someWorkCompleted)
        {
            finalState = TurnState.PartialSuccess;
        }
        else if (deniedCount > 0)
        {
            // All attempted actions were denied — preserve Denied outcome
            finalState = TurnState.Denied;
        }
        else if (outcomes.Any(o => o.Status == SegmentStatus.Unsupported) &&
                 outcomes.All(o => o.Status == SegmentStatus.Unsupported || o.IntentName == "NegatedCommand"))
        {
            finalState = TurnState.Unsupported;
        }
        else if (outcomes.Any(o => o.Status == SegmentStatus.ClarificationRequired) || unresolved is not null)
        {
            finalState = TurnState.Clarifying;
        }
        else
        {
            finalState = TurnState.Failed;
        }

        await writer.WriteAsync(Terminal(corr, finalState, response,
            completion: finalState == TurnState.Presented && executedCount > 0 ? TurnCompletion.CapabilityCompleted : TurnCompletion.None,
            segments: outcomes), ct);
    }

    private static string ComposePendingReasoningMessage(IReadOnlyList<RequestRequirement> requirements)
    {
        var phrases = requirements.Select(requirement => requirement.Kind).Distinct().Select(kind => kind switch
        {
            RequestRequirementKind.Comparison => "comparing the readings",
            RequestRequirementKind.Assessment => "assessing the readings",
            RequestRequirementKind.Explanation => "explaining the readings",
            RequestRequirementKind.Filtering => "filtering the readings",
            RequestRequirementKind.Ranking => "choosing the highest or lowest reading",
            _ => "answering from the readings"
        }).ToArray();
        var action = string.Join(" and ", phrases);
        return $"I can report the readings I retrieved, but {action} {(phrases.Length > 1 ? "are" : "is")} not available yet.";
    }

    /// <summary>The step's own arguments. Earlier steps reach later ones through entity
    /// tracking (pronouns) and explicit output bindings, never by implicit injection.</summary>
    private static Dictionary<string, object> BuildStepArguments(RequestClassification step) =>
        new(step.Entities as IDictionary<string, object> ?? new Dictionary<string, object>());

    /// <summary>
    /// Composes human-readable response for compound command execution.
    /// </summary>
    private static string ComposeCompoundResponse(SequentialExecutionResult result)
    {
        return ComposeAssistantReply(result.SegmentOutcomes.Select(outcome => outcome.Message));
    }

    /// <summary>
    /// Maps a <see cref="ClassificationResult"/> to a <see cref="RequestClassification"/>
    /// (mirrors the canonical mapping in <c>TurnLifecycle.ExecuteTurnAsync</c>).
    /// Used to convert each just-in-time segment classification into a step the
    /// orchestrator can authorize and execute.
    /// </summary>
    private static RequestClassification ToStep(ClassificationResult c) => new()
    {
        Type         = c.RequestType,
        IntentName   = c.IntentName,
        CapabilityId = c.CapabilityId,
        Entities     = c.ExtractedEntities as IReadOnlyDictionary<string, object>,
        Confidence   = c.Confidence,
        DraftPlan    = null
    };



    // ─────────────────────────────────────────────────────────────────────────
    // CONVERSATIONAL — context + AI streaming (canonical §7.4)
    // ─────────────────────────────────────────────────────────────────────────
    private async Task RunConversationalAsync(
        ClassifiedRequest request, ChannelWriter<TurnStateUpdate> writer, CancellationToken ct)
    {
        var corr = request.CorrelationId;
        await writer.WriteAsync(State(corr, TurnState.Understood, "Understanding your request..."), ct);
        // A contextual reference that could not be resolved to one compatible entity in this
        // session is answered with a targeted question: no provider call, no dispatch.
        if (request.Classification.IntentName == ContextualClarification.IntentName)
        {
            var question = request.Classification.Entities?.GetValueOrDefault(ContextualClarification.QuestionEntity) as string
                ?? "Which item do you mean?";
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying, question), ct);
            return;
        }
        if (request.Classification.IntentName == ContextualResolution.IntentName)
        {
            var label = request.Classification.Entities?.GetValueOrDefault(ContextualResolution.LabelEntity) as string ?? "";
            await writer.WriteAsync(Terminal(corr, TurnState.Presented, ContextualResolution.Reply(label),
                completion: TurnCompletion.Conversation), ct);
            return;
        }
        if (await TryHandleResultFollowUpAsync(request, writer, ct)) return;
        
        // BUG-022: Static replies first only for exact phrases ("hello", "what can you do");
        // other input goes to the AI.
        var fallback = _fallbackService?.TryGetFallback(request.OriginalText, exactOnly: true);
        if (fallback is not null)
        {
            _diagLogger.LogInformation("[TurnOrch] Using static fallback response for '{Text}'", request.OriginalText);
            await writer.WriteAsync(Terminal(corr, TurnState.Presented, fallback, completion: TurnCompletion.Conversation), ct);
            return;
        }

        if (request.Classification.Entities?.TryGetValue(RequestClassifier.AiBudgetExceededEntity, out var exhausted) == true
            && exhausted is true)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Failed, AiTurnBudget.ExhaustedMessage), ct);
            return;
        }

        // F6: classification already found no AI provider this turn; don't wait for all of them again.
        if (request.Classification.Entities?.TryGetValue(RequestClassifier.AiUnavailableEntity, out var unavailable) == true
            && unavailable is true)
        {
            await writer.WriteAsync(UnavailableReply(corr, request.OriginalText,
                request.Classification.Entities.GetValueOrDefault(RequestClassifier.AiFailureMessageEntity) as string), ct);
            return;
        }

        await writer.WriteAsync(State(corr, TurnState.ContextGathering), ct);

        ContextPackage ctx;
        try
        {
            ctx = await _context.AssembleAsync(new ContextAssemblyRequest
            {
                SessionId                 = request.SessionId,
                CorrelationId             = corr,
                RequestType               = ContextRequestType.Conversational,
                CurrentUserInput          = request.OriginalText,
                TargetProviderPrivacyTier = PrivacyTier.Sensitive,
                TokenBudget               = 4096
            }, ct);
        }
        catch (Exception ex)
        {
            _diagLogger.LogError(ex, "Context assembly failed for turn {Corr}", corr);
            await writer.WriteAsync(
                Terminal(corr, TurnState.Failed, "Error: Context assembly failed."), ct);
            return;
        }

        await writer.WriteAsync(State(corr, TurnState.PlanProposed, "Planning response..."), ct);

        var sb = new System.Text.StringBuilder();
        // A provider outage arrives as a normal text fragment, not an exception: remember it so
        // it is reported as a failed turn instead of being presented as JARVIS's own answer.
        AIGatewayError? providerError = null;
        string? providerMessage = null;
        try
        {
            await foreach (var fragment in _generate.GenerateStreamAsync(new GenerationRequest
            {
                Context               = ctx,
                Modality              = GenerationModality.Conversational,
                CorrelationId         = corr,
                PrivacyClassification = PrivacyTier.Sensitive,
                Deadline              = TimeSpan.FromSeconds(30),
                StreamingEnabled      = true
            }, ct))
            {
                // F5: stream each chunk to the shell as it arrives; the terminal update then
                // carries the full text without repeating it as a fragment.
                if (fragment.Kind == GenerationFragmentKind.TextChunk
                    && fragment.TextChunk is { Length: > 0 } chunk)
                {
                    sb.Append(chunk);
                    await writer.WriteAsync(new TurnStateUpdate
                    {
                        CorrelationId         = corr,
                        State                 = TurnState.Composing,
                        Timestamp             = DateTimeOffset.UtcNow,
                        AssistantTextFragment = chunk
                    }, ct);
                }
                if (fragment.Kind == GenerationFragmentKind.FinalResult)
                {
                    providerError = fragment.FinalResult?.Error;
                    providerMessage = fragment.FinalResult?.FailureMessage;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Cancelled,
                sb.Length > 0 ? sb.ToString() : null, textAlreadyStreamed: true), ct);
            return;
        }
        catch (Exception ex)
        {
            _diagLogger.LogError(ex, "AI generation failed for turn {Corr}", corr);
            await writer.WriteAsync(UnavailableReply(corr, request.OriginalText), ct);
            return;
        }

        // F2/F3: part of the reply was shown, then the provider stopped (dropped connection or
        // deadline). Keep what was said and tell the user it is incomplete.
        if (providerError is not null && sb.Length > 0)
        {
            _diagLogger.LogWarning("[TurnOrch] Reply for turn {Corr} was cut off: {Error}", corr, providerError);
            const string cutOff = " … (The reply was cut off — the AI provider stopped responding.)";
            await writer.WriteAsync(new TurnStateUpdate
            {
                CorrelationId = corr, State = TurnState.Composing, Timestamp = DateTimeOffset.UtcNow,
                AssistantTextFragment = cutOff
            }, ct);
            await writer.WriteAsync(Terminal(corr, TurnState.PartialSuccess, sb + cutOff, textAlreadyStreamed: true), ct);
            return;
        }

        if (providerError == AIGatewayError.BudgetExceeded)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Failed, AiTurnBudget.ExhaustedMessage), ct);
            return;
        }

        if (providerError is not null)
        {
            _diagLogger.LogWarning("[TurnOrch] No AI provider served turn {Corr}: {Error}", corr, providerError);
            await writer.WriteAsync(UnavailableReply(corr, request.OriginalText, providerMessage), ct);
            return;
        }

        await writer.WriteAsync(Terminal(corr, TurnState.Presented, sb.ToString(), textAlreadyStreamed: true, completion: TurnCompletion.Conversation), ct);
    }

    private static TurnStateUpdate UnavailableReply(CorrelationId corr, string originalText, string? reason = null)
    {
        var text = originalText.Trim().ToLowerInvariant();
        if (!text.Any(char.IsLetterOrDigit) || text.Length >= 5 &&
            new[] { "qwertyuiop", "asdfghjkl", "zxcvbnm" }.Any(row => row.Contains(text)))
            return Terminal(corr, TurnState.Clarifying, "I couldn't understand that. Could you rephrase it?");

        return Terminal(corr, TurnState.Failed, string.IsNullOrWhiteSpace(reason) ? AIProviderFailure.Describe(null, null) : reason);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ACTIONABLE AMBIGUOUS — AI planning + validate + authorize + execute (§7.3)
    // ─────────────────────────────────────────────────────────────────────────
    // ─────────────────────────────────────────────────────────────────────────────
    // ACTIONABLE AMBIGUOUS — AI planning + unified local execution (NEW PIPELINE)
    // ─────────────────────────────────────────────────────────────────────────────
    private async Task<bool> RunActionableAsync(
        ClassifiedRequest request, ChannelWriter<TurnStateUpdate> writer, CancellationToken ct,
        bool fallBackIfNoPlan = false)
    {
        var corr = request.CorrelationId;
        if (DeterministicCommandMatcher.HasRestrictedMemoryLifetime(request.OriginalText))
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying, MemoryScopeQuestion), ct);
            return true;
        }

        // Unresolved exclusions cannot safely be delegated to the model. A prohibition with a
        // resolvable scope is carried as a negative constraint and checked against the plan
        // by the shared coverage validation before anything can execute.
        var failureInstruction = CompoundCommandParser.ReadFailureInstruction(request.OriginalText);
        var actions = failureInstruction?.Actions ?? request.OriginalText;
        RequestStructure structure = CompoundCommandParser.ParseStructure(actions);
        if (failureInstruction is { OpeningOnly: true } ||
            CompoundCommandParser.HasConditionalLimit(actions) ||
            structure.HasUnresolvedNegativeConstraint)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                "Which actions should I perform, and which should I leave alone? Please give the actions to run in order."), ct);
            return true;
        }

        var splitIntent = CompoundCommandParser.TrySplit(request.OriginalText);
        var requirements = BuildRequestRequirements(structure, request.OriginalText, splitIntent);
        var expected = requirements.Expected.Select(entry => (DeterministicMatch?)entry.Match).ToArray();
        var hasUnresolvedIntent = !requirements.FullyResolved ||
            splitIntent is null && CompoundCommandParser.HasUnrepresentedBoundary(request.OriginalText);
        await writer.WriteAsync(State(corr, TurnState.Understood, "Understanding your request..."), ct);
        await writer.WriteAsync(State(corr, TurnState.ContextGathering), ct);

        ContextPackage ctx;
        try
        {
            ctx = await _context.AssembleAsync(new ContextAssemblyRequest
            {
                SessionId                 = request.SessionId,
                CorrelationId             = corr,
                RequestType               = ContextRequestType.ActionPlanning,
                CurrentUserInput          = request.OriginalText,
                TargetProviderPrivacyTier = PrivacyTier.Sensitive,
                TokenBudget               = 2048
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _diagLogger.LogError(ex, "Context assembly failed {Corr}", corr);
            if (fallBackIfNoPlan) return false;
            await writer.WriteAsync(
                Terminal(corr, TurnState.Failed, "Error: Context assembly failed."), ct);
            return true;
        }

        // Get available capabilities for AI planning
        var availableCapabilities = BuildCapabilitySummaries();

        // Create execution plan using AI (ITaskPlanner)
        await writer.WriteAsync(State(corr, TurnState.PlanProposed, "Planning actions..."), ct);

        var planConstraints = new ExecutionPlanConstraints
        {
            MaxSteps = 10,
            TimeBudget = TimeSpan.FromSeconds(60),
            MaxTokens = 2000,
            AllowHighRisk = false,
            Context = ctx,
            PlanningBudget = request.PlanningBudget,
            StopOnFailure = CompoundCommandParser.RequestsStopOnFailure(request.OriginalText),
            ValidateIntent = plan => CheckIntentCoverage(plan, requirements)
        };

        var planResult = await _taskPlanner.CreatePlanAsync(
            request.OriginalText,
            availableCapabilities,
            planConstraints,
            ct);

        if (planResult.Failed || planResult.Plan is null)
        {
            if (fallBackIfNoPlan)
            {
                _diagLogger.LogInformation("[TurnOrch] No AI plan ({Reason}); running the steps one by one",
                    planResult.FailureReason ?? "none");
                return false;
            }
            var errorMsg = planResult is { ProviderUnavailable: true, FailureReason: { } outage } ? outage
                : $"Error: {planResult.FailureReason ?? "AI could not produce a valid plan."}";
            Console.WriteLine($"[DIAG-PLAN] failed='{errorMsg}' plan={(planResult.Plan is null ? "null" : "set")}");
            var incomplete = planResult.FailureReason?.StartsWith("Intent incomplete:", StringComparison.Ordinal) == true ||
                planResult.FailureReason?.Contains("step count", StringComparison.Ordinal) == true;
            await writer.WriteAsync(Terminal(corr, incomplete ? TurnState.Clarifying : TurnState.Failed,
                incomplete ? "I couldn't verify the full request. Could you list the required actions in order?" : errorMsg), ct);
            return true;
        }

        var executionPlan = PlanFingerprint.Snapshot(planResult.Plan);
        if (executionPlan.MaxRiskTier >= RiskTier.High || executionPlan.Steps.Any(s =>
                _capabilityRegistry.TryGetMetadata(s.CapabilityId, out var meta) && meta?.RiskTier >= RiskTier.High))
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Denied, "This plan exceeds the planning risk ceiling."), ct);
            return true;
        }
        if (CheckIntentCoverage(executionPlan, requirements) is not null)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                "The proposed steps leave out or reorder an action. Could you list the actions in the order you want?"), ct);
            return true;
        }

        // Free-form model choices remain unverified. Review the actual arguments and
        // bindings with the user before any dispatch, even for otherwise low-risk steps.
        var reviewIntent = hasUnresolvedIntent || !MatchesKnownIntent(executionPlan, expected);
        if (reviewIntent)
            executionPlan = executionPlan with { RequiresConfirmation = true };

        // If policy needs the user's confirmation for any step, the plan as a whole needs it:
        // LocalTaskOrchestrator cannot prompt per step (it fails the step), so approval must
        // happen here, once, via the fail-closed plan prompt below.
        if (!executionPlan.RequiresConfirmation && executionPlan.Steps.Any(s =>
                s.InputBindings.Count == 0 && s.ForEach is null &&
                _policy.Authorize(new AuthorizationRequest
                {
                    CapabilityId = s.CapabilityId,
                    Arguments = s.Arguments,
                    RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
                    CorrelationId = corr,
                    IsAttendedSession = request.IsAttendedSession,
                    SessionId = request.SessionId
                }).Outcome == AuthorizationOutcome.RequiresConfirmation))
        {
            executionPlan = executionPlan with { RequiresConfirmation = true };
        }

         // Validate the execution plan
         await writer.WriteAsync(State(corr, TurnState.Validated), ct);
         var validation = _executionPlanValidator.Validate(executionPlan);
 
         if (validation.Outcome == ExecutionPlanValidationOutcome.Invalid)
         {
             var errorMsg = $"Error: {string.Join("; ", validation.Errors)}";
             await writer.WriteAsync(Terminal(corr, TurnState.Failed, errorMsg), ct);
             return true;
         }
 
         // Compute plan fingerprint AFTER validation (validated plan is the canonical form)
         var approvedPlanFingerprint = PlanFingerprint.Compute(executionPlan, _capabilityRegistry);
 
         // Only an explicit confirmation authorizes the fingerprinted plan.
         var planPreApproved = false;

         // Nobody is present to approve: a plan that needs confirmation must not run (fail-closed).
         if (validation.Outcome == ExecutionPlanValidationOutcome.RequiresConfirmation && !request.IsAttendedSession)
         {
             await writer.WriteAsync(Terminal(corr, TurnState.Denied,
                 "Denied: This plan needs your approval, which cannot be given in an unattended session."), ct);
             return true;
         }

         if (validation.Outcome == ExecutionPlanValidationOutcome.RequiresConfirmation && request.IsAttendedSession)
         {
             await writer.WriteAsync(State(corr, TurnState.Clarifying,
                 reviewIntent ? "Does this plan cover the actions and constraints you asked for?" :
                     "AI action plan requires your approval"), ct);
 
             var promptSpec = new JARVIS.Contracts.Authorization.ConfirmationPromptSpec
             {
                 PromptId = $"PLAN:{executionPlan.PlanId}:{corr}",
                 CapabilityId = string.Join(" + ", executionPlan.Steps.Select(s => s.CapabilityId.Value)),
                 CapabilityDisplayName = $"AI action plan ({executionPlan.Steps.Count} step(s))",
                 RiskTier = (JARVIS.Contracts.Authorization.RiskTierDisplay)(int)executionPlan.MaxRiskTier,
                 ScopeDescription = string.Join(Environment.NewLine, executionPlan.Steps.Select(s =>
                     DescribeProposedStep(s, reviewIntent))),
                 RequestingModuleIdentity = JARVIS.Contracts.Common.ModuleIdentity.OrchestrationKernel,
                 AvailableScopes = [PermissionGrantScope.AllowOnce, PermissionGrantScope.DenyOnce],
                 // An approved plan does not ask again at each step, so a deletion is named here.
                 // Only deletions: describing a form approves the values that are staged now.
                 Details = string.Join(Environment.NewLine, executionPlan.Steps
                     .Where(s => s.CapabilityId == CapabilityId.DeleteFolder || s.CapabilityId == CapabilityId.DeleteFile)
                     .Select(s => _approvalDetails?.Describe(s.CapabilityId, s.Arguments)).OfType<string>())
             };
 
             PermissionGrantScope planScope;
             try
             {
                 planScope = await _promptSurface.ShowPromptAsync(promptSpec, ct);
                 ct.ThrowIfCancellationRequested();
             }
             catch (OperationCanceledException)
             {
                 await writer.WriteAsync(Terminal(corr, TurnState.Denied,
                     "Denied: Plan approval cancelled — denied (fail-closed)."), ct);
                 return true;
             }
 
             // Record the user's answer: without it the audit trail cannot show who approved the plan.
             _logger.LogAudit(new AuditEntry
             {
                 EventCode           = planScope == PermissionGrantScope.AllowOnce ? "PLAN-APPROVED" : "PLAN-DENIED",
                 CorrelationId       = corr,
                 ActorModuleIdentity = JARVIS.Contracts.Common.ModuleIdentity.OrchestrationKernel,
                 CapabilityId        = string.Join(" + ", executionPlan.Steps.Select(s => s.CapabilityId.Value)),
                 Outcome             = planScope.ToString(),
                 Detail              = $"Plan {executionPlan.PlanId}: user answered the approval prompt",
                 Timestamp           = DateTimeOffset.UtcNow,
                 IsSecurityRelevant  = true
             });

             if (planScope != PermissionGrantScope.AllowOnce)
             {
                await writer.WriteAsync(Terminal(corr, TurnState.Denied,
                    reviewIntent ? "What should I change in the proposed steps?" : "Denied: Plan rejected by user."), ct);
                 return true;
             }
 
             planPreApproved = planScope == PermissionGrantScope.AllowOnce;
         }
 
         // Execute the plan using unified local orchestrator
         await writer.WriteAsync(State(corr, TurnState.Authorized), ct);
         await writer.WriteAsync(State(corr, TurnState.Executing), ct);
 
         var finalResponse = "";
         var finalState = TurnState.Failed;
         ExecutionPlanResult? finalPlanResult = null;
 
         var updates = _taskOrchestrator is LocalTaskOrchestrator engine
             ? engine.ExecutePlanAsync(executionPlan, request.SessionId, corr, request.IsAttendedSession,
                 planPreApproved, approvedPlanFingerprint,
                 (authorization, decision, token) => AuthorizeWithConfirmationAsync(corr, writer, authorization, token, decision), ct)
             : _taskOrchestrator.ExecuteAsync(executionPlan, request.SessionId, corr, request.IsAttendedSession,
                 planPreApproved, approvedPlanFingerprint, ct);
         await foreach (var update in updates)
        {
            // Forward relevant updates to the turn state channel
            switch (update.State)
            {
                case PlanExecutionState.Validating:
                case PlanExecutionState.Validated:
                    await writer.WriteAsync(State(corr, TurnState.Validated, update.StatusMessage), ct);
                    break;
                case PlanExecutionState.Authorizing:
                    await writer.WriteAsync(State(corr, TurnState.Authorized, update.StatusMessage), ct);
                    break;
                case PlanExecutionState.Executing:
                    await writer.WriteAsync(State(corr, TurnState.Executing, update.StatusMessage), ct);
                    break;
                case PlanExecutionState.StepCompleted:
                    await writer.WriteAsync(State(corr, TurnState.Executing, update.StatusMessage), ct);
                    if (update.StepResult != null)
                    {
                        // Track entity for pronoun resolution
                        if (update.StepResult.CapabilityResult?.OutputPayload != null)
                        {
                            await _entityContextTracker.TrackEntityAsync(
                                sessionId: request.SessionId,
                                capabilityId: update.StepResult.CapabilityId,
                                outputPayload: update.StepResult.CapabilityResult.OutputPayload,
                                correlationId: request.CorrelationId,
                                ct: ct);
                        }
                    }
                    break;
                case PlanExecutionState.StepFailed:
                case PlanExecutionState.StepSkipped:
                    await writer.WriteAsync(State(corr, TurnState.Executing, update.StatusMessage), ct);
                    break;
                case PlanExecutionState.Verifying:
                    await writer.WriteAsync(State(corr, TurnState.Executing, update.StatusMessage), ct);
                    break;
                case PlanExecutionState.Composing:
                    await writer.WriteAsync(State(corr, TurnState.Composing, update.StatusMessage), ct);
                    break;
                case PlanExecutionState.Completed:
                    finalState = TurnState.Presented;
                    finalPlanResult = update.FinalResult;
                    finalResponse = update.FinalResult?.FinalResponse ?? "I didn't receive a final result.";
                    break;
                case PlanExecutionState.PartialSuccess:
                    finalState = TurnState.PartialSuccess;
                    finalPlanResult = update.FinalResult;
                    finalResponse = update.FinalResult?.FinalResponse ?? "Only part of the request completed.";
                    break;
                case PlanExecutionState.Failed:
                    finalState = TurnState.Failed;
                    finalResponse = update.FinalResult?.FinalResponse ?? "I couldn't finish that, sir.";
                    break;
                case PlanExecutionState.Cancelled:
                    finalState = TurnState.Cancelled;
                    finalResponse = "Cancelled.";
                    break;
                case PlanExecutionState.RequiresReconciliation:
                    finalState = TurnState.Indeterminate;
                    finalResponse = update.FinalResult?.FinalResponse ?? "Reconciliation required.";
                    break;
            }

            // Terminal state
            if (update.FinalResult != null)
            {
                finalPlanResult ??= update.FinalResult;
                // A final result can arrive in a non-terminal state (e.g. Authorizing): the
                // execution status decides the outcome, so a denial can never be presented as
                // success. A Completed run keeps the outcome its own update already set.
                if (update.FinalResult.Status != ExecutionPlanStatus.Completed)
                    finalState = update.FinalResult.Status switch
                    {
                        ExecutionPlanStatus.PartialSuccess => TurnState.PartialSuccess,
                        ExecutionPlanStatus.Cancelled => TurnState.Cancelled,
                        _ when finalState == TurnState.Indeterminate => TurnState.Indeterminate,
                        _ => TurnState.Failed
                    };

                if (string.IsNullOrWhiteSpace(finalResponse))
                    finalResponse = update.FinalResult.FinalResponse
                                    ?? update.FinalResult.TerminationReason
                                    ?? "The plan stopped before completing.";
                break;
            }
        }

        if (finalPlanResult is not null && ShouldInvokeResultReasoning(structure))
        {
            var planReasoning = await ReasonAboutResultsAsync(request, structure, finalPlanResult.StepResults, ct);
            if (planReasoning.DisplayText.Length > 0)
                finalResponse = string.IsNullOrWhiteSpace(finalResponse)
                    ? planReasoning.DisplayText
                    : finalResponse + " " + planReasoning.DisplayText;
            if (!planReasoning.Satisfied && finalState == TurnState.Presented)
                finalState = TurnState.PartialSuccess;
        }
        if (string.IsNullOrWhiteSpace(finalResponse))
            finalResponse = "The plan ended without reporting a result.";
        Console.WriteLine($"[DIAG] finalState={finalState} response='{finalResponse}'");
        await writer.WriteAsync(Terminal(corr, finalState, finalResponse,
            completion: finalState == TurnState.Presented ? TurnCompletion.CapabilityCompleted : TurnCompletion.None), ct);
        return true;
    }

    private sealed record PlannedRequirement(string RequirementId, int ClauseIndex, DeterministicMatch Match);

    private sealed record RequestRequirements(
        IReadOnlyList<PlannedRequirement> Expected,
        IReadOnlyList<NegativeConstraint> Constraints,
        IReadOnlyList<OrderingConstraint> Ordering,
        bool FullyResolved,
        IReadOnlyList<string> Unresolved,
        IReadOnlyList<RequestRequirement> Requirements);

    private static readonly HashSet<string> RequiredTargetArguments = new(StringComparer.OrdinalIgnoreCase)
    {
        "appIdentifier", "windowPattern", "processName", "path", "url", "query", "name", "source", "destination",
        "sourcePath", "destinationPath", "oldPath", "newPath", "outputPath", "searchPath", "referenceImagePath",
        "personaId"
    };

    private RequestRequirements BuildRequestRequirements(RequestStructure structure, string originalText, CompoundSplit? splitIntent)
    {
        var unresolved = new List<string>();
        var expected = new List<PlannedRequirement>();
        var byId = structure.Requirements.ToDictionary(requirement => requirement.Id, StringComparer.Ordinal);
        // A request with no structured operation (executable read/action, condition or operand
        // link) is a free-form planning request: the planner is its representation. An unmatched
        // or response-only clause there is left to the planner and still forces review.
        var hasStructured = structure.Requirements.Any(requirement =>
            requirement.IsExecutable || requirement.Kind == RequestRequirementKind.Condition ||
            requirement.InputRequirementIds.Count > 0);
        var softUnresolved = false;
        foreach (var requirement in structure.Requirements)
        {
            if (requirement.Unresolved || requirement.Kind == RequestRequirementKind.Unresolved)
            {
                if (hasStructured && requirement.Match is { CapabilityId.IsEmpty: false } bareAction)
                {
                    // A bare action keyword ("close") knows the capability but not its target;
                    // the planner may supply the target and the plan is reviewed before dispatch.
                    softUnresolved = true;
                    expected.Add(new PlannedRequirement(requirement.Id, requirement.SourceClauseIndex, bareAction));
                }
                else if (hasStructured) unresolved.Add(requirement.Id);
                continue;
            }
            if (requirement.IsExecutable)
            {
                if (requirement.Match is null)
                {
                    if (!requirement.HandledByCapability) unresolved.Add(requirement.Id);
                    continue;
                }
                if (!_capabilityRegistry.TryGetMetadata(requirement.Match.CapabilityId, out _))
                {
                    // A deterministic matcher result that this runtime does not register is not
                    // an executable expectation; the planner may still choose a registered
                    // capability, but the plan is reviewed because it is not the matched intent.
                    softUnresolved = true;
                    continue;
                }
                if (_capabilityAvailability?.UnavailableReason(requirement.Match.CapabilityId) is not null)
                {
                    unresolved.Add(requirement.Id);
                    continue;
                }
                expected.Add(new PlannedRequirement(requirement.Id, requirement.SourceClauseIndex, requirement.Match));
                continue;
            }
            if (requirement.IsResponseRequirement)
            {
                if (requirement.InputRequirementIds.Count == 0 ||
                    requirement.InputRequirementIds.Any(id =>
                        !byId.TryGetValue(id, out var input) ||
                        input.Unresolved ||
                        (input.Kind == RequestRequirementKind.InformationRead && input.Match is null)))
                {
                    unresolved.Add(requirement.Id);
                }
                continue;
            }
            if (requirement.Kind == RequestRequirementKind.Condition)
                unresolved.Add(requirement.Id);
        }
        if (hasStructured && structure.Clauses.Any(clause => clause.Polarity == RequestPolarity.Positive &&
                clause.Role == RequestClauseRole.Unresolved &&
                !structure.Requirements.Any(requirement => requirement.SourceClauseIndex == clause.Index &&
                    requirement.Match?.CapabilityId is { IsEmpty: false })))
            unresolved.Add("unresolved-clause");
        return new RequestRequirements(expected, structure.NegativeConstraints, structure.Ordering,
            unresolved.Count == 0 && !softUnresolved && !structure.HasUnresolvedClause, unresolved, structure.Requirements);
    }

    private string? CheckIntentCoverage(ExecutionPlan plan, RequestRequirements requirements)
    {
        if (requirements.Unresolved.Count > 0)
            return "Intent incomplete: part of the request could not be represented.";

        var matchedSteps = new HashSet<int>();
        var stepByRequirement = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var requirement in requirements.Expected)
        {
            var candidates = Enumerable.Range(0, plan.Steps.Count)
                .Where(index => !matchedSteps.Contains(index) &&
                    plan.Steps[index].CapabilityId == requirement.Match.CapabilityId)
                .ToArray();
            if (candidates.Length == 0)
                return "Intent incomplete: a recognized action is missing or out of order.";
            var chosen = -1;
            string? argumentError = null;
            foreach (var candidate in candidates)
            {
                var error = CheckRequiredArguments(plan.Steps[candidate], requirement.Match);
                if (error is null) { chosen = candidate; break; }
                argumentError ??= error;
            }
            if (chosen < 0)
                return argumentError ?? "Intent mismatch: a required argument value is missing or different.";
            matchedSteps.Add(chosen);
            stepByRequirement[requirement.RequirementId] = chosen;
        }

        foreach (var ordering in requirements.Ordering)
        {
            var earlier = requirements.Expected
                .Where(requirement => requirement.ClauseIndex == ordering.EarlierIndex)
                .Select(requirement => stepByRequirement.GetValueOrDefault(requirement.RequirementId, -1))
                .Where(index => index >= 0).ToArray();
            var later = requirements.Expected
                .Where(requirement => requirement.ClauseIndex == ordering.LaterIndex)
                .Select(requirement => stepByRequirement.GetValueOrDefault(requirement.RequirementId, -1))
                .Where(index => index >= 0).ToArray();
            if (earlier.Length > 0 && later.Length > 0 && earlier.Max() >= later.Min())
                return "Intent incomplete: a recognized action is missing or out of order.";
        }

        foreach (var constraint in requirements.Constraints)
        {
            if (constraint.Unresolved)
                return "Intent incomplete: the scope of a prohibition is unclear.";
            foreach (var step in plan.Steps)
            {
                if (constraint.Prohibits(step.CapabilityId, ArgumentsOf(step.Arguments)))
                    return "Intent violation: the plan includes an action the request forbade.";
            }
        }

        if (requirements.FullyResolved && requirements.Expected.Count > 0)
        {
            for (var i = 0; i < plan.Steps.Count; i++)
                if (!matchedSteps.Contains(i))
                    return "Intent violation: the plan includes an unrelated action.";
        }
        return null;
    }

    private static IReadOnlyDictionary<string, object> ArgumentsOf(object? arguments) =>
        arguments is IReadOnlyDictionary<string, object> readOnly ? readOnly
        : arguments is IDictionary<string, object> dictionary ? new Dictionary<string, object>(dictionary)
        : new Dictionary<string, object>();

    private static string? CheckRequiredArguments(ExecutionStep step, DeterministicMatch match)
    {
        var arguments = ArgumentsOf(step.Arguments);
        foreach (var (key, expectedValue) in match.Entities)
        {
            var expectedText = expectedValue?.ToString();
            if (string.IsNullOrEmpty(expectedText)) continue;
            object? actual = null;
            var actualKey = key;
            foreach (var (candidate, value) in arguments)
                if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
                {
                    actualKey = candidate;
                    actual = value;
                    break;
                }
            var bound = step.InputBindings.Any(binding =>
                    string.Equals(binding.Argument, actualKey, StringComparison.OrdinalIgnoreCase)) ||
                (step.ForEach is not null &&
                 string.Equals(step.ForEach.Argument, actualKey, StringComparison.OrdinalIgnoreCase));
            if (actual is null)
            {
                if (RequiredTargetArguments.Contains(key) && !bound)
                    return "Intent mismatch: a required target or argument is missing.";
                continue;
            }
            if (expectedValue is string or int or long or double or decimal or bool)
            {
                if (string.Equals(key, "url", StringComparison.OrdinalIgnoreCase))
                {
                    // A vague phrase ("navigate to bad url") yields no concrete URL; the
                    // planner may choose one under review. A concrete URL stays exact.
                    if (!Uri.TryCreate(expectedText, UriKind.Absolute, out var expectedUri) ||
                        expectedUri.Scheme is not ("http" or "https"))
                        continue;
                }
                var actualText = actual.ToString() ?? string.Empty;
                var normalizedExpected = NormalizeArgumentText(key, expectedText ?? string.Empty);
                var normalizedActual = NormalizeArgumentText(key, actualText);
                if (!string.Equals(normalizedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase) &&
                    !(double.TryParse(normalizedExpected, System.Globalization.CultureInfo.InvariantCulture, out var expectedNumber) &&
                      double.TryParse(normalizedActual, System.Globalization.CultureInfo.InvariantCulture, out var actualNumber) &&
                      Math.Abs(expectedNumber - actualNumber) < 0.0001))
                    return "Intent mismatch: a required argument value is missing or different.";
            }
        }
        return null;
    }

    private static string NormalizeArgumentText(string key, string value)
    {
        var trimmed = value.Trim().Trim('"', '\'', '“', '”', '‘', '’');
        if (string.Equals(key, "appIdentifier", StringComparison.OrdinalIgnoreCase))
            return JARVIS.Understanding.EntityExtractor.NormalizeApplicationName(trimmed);
        if (key.Contains("path", StringComparison.OrdinalIgnoreCase))
            return trimmed.Replace('/', '\\').TrimEnd('\\');
        return trimmed;
    }

    private static bool HasConflictingActions(IReadOnlyList<string> clauses)
    {
        var prohibited = clauses.Select(CompoundCommandParser.MatchProhibitedAction).OfType<DeterministicMatch>().ToArray();
        return prohibited.Length > 0 && clauses.Where(clause => !CompoundCommandParser.HasExplicitProhibition(clause))
            .Select(clause => DeterministicCommandMatcher.TryMatch(clause)).OfType<DeterministicMatch>()
            .Any(action => prohibited.Any(forbidden => forbidden.CapabilityId == action.CapabilityId &&
                (forbidden.Entities.Values.Any(value => value?.ToString() is { } text &&
                    (text.Contains("anything", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("any application", StringComparison.OrdinalIgnoreCase))) ||
                 forbidden.Entities.All(argument => action.Entities.TryGetValue(argument.Key, out var value) &&
                    string.Equals(value?.ToString(), argument.Value?.ToString(), StringComparison.OrdinalIgnoreCase)))));
    }

    private static bool MatchesKnownIntent(ExecutionPlan plan, IReadOnlyList<DeterministicMatch?> expected) =>
        plan.Steps.Count == expected.Count && plan.Steps.Zip(expected).All(pair =>
            pair.Second is { } match && pair.First.CapabilityId == match.CapabilityId &&
            pair.First.InputBindings.Count == 0 && pair.First.ForEach is null &&
            pair.First.DependsOnOutputsFrom.Count == 0 &&
            PlanFingerprint.SerializeArgumentsCanonically(pair.First.Arguments) ==
            PlanFingerprint.SerializeArgumentsCanonically(match.Entities));

    private string DescribeProposedStep(ExecutionStep step, bool reviewIntent)
    {
        var hasMetadata = _capabilityRegistry.TryGetMetadata(step.CapabilityId, out var metadata);
        var label = hasMetadata ? metadata!.DisplayName : step.CapabilityId.Value;
        if (!reviewIntent)
            return $"{step.StepIndex + 1}. {label}";

        var lines = new List<string> { $"{step.StepIndex + 1}. {label} (risk: {step.DeclaredRiskTier})" };
        if (hasMetadata && !string.IsNullOrWhiteSpace(metadata!.Description))
            lines.Add($"   What it does: {OneLine(metadata.Description)}");
        if (hasMetadata && !string.IsNullOrWhiteSpace(metadata!.PermissionScope))
            lines.Add($"   Permission: {OneLine(metadata.PermissionScope)}");
        lines.AddRange(DescribeStepArguments(step.Arguments));
        foreach (var binding in step.InputBindings)
            lines.Add($"   {Label(binding.Argument)}: {DescribeBinding(binding, binding.UseCurrentItem)}");
        if (step.ForEach is { } each)
            lines.Add($"   Repeats for each item: {DescribeBinding(each, currentItem: false)}");
        if (step.DependsOnOutputsFrom.Count > 0)
            lines.Add($"   Waits for earlier output: {string.Join(", ", step.DependsOnOutputsFrom.Select(OneLine))}");
        lines.Add($"   If this step fails: {DescribeFailurePolicy(step.FailurePolicy)}");
        return string.Join(Environment.NewLine, lines);
    }

    private static IEnumerable<string> DescribeStepArguments(object? arguments)
    {
        foreach (var (key, value) in ReadArgumentPairs(arguments))
        {
            if (key.Equals("sessionId", StringComparison.OrdinalIgnoreCase)) continue;
            yield return $"   {Label(key)}: {(IsHiddenArgument(key) ? "(not shown)" : RenderArgumentValue(value))}";
        }
    }

    private static IEnumerable<(string Key, object? Value)> ReadArgumentPairs(object? arguments)
    {
        if (arguments is null) yield break;
        if (arguments is System.Text.Json.JsonElement element)
        {
            if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                    yield return (property.Name, property.Value);
            else if (element.ValueKind != System.Text.Json.JsonValueKind.Null)
                yield return ("arguments", element);
            yield break;
        }
        if (arguments is IEnumerable<KeyValuePair<string, object>> pairs)
        {
            foreach (var pair in pairs) yield return (pair.Key, pair.Value);
            yield break;
        }
        if (arguments is System.Collections.IDictionary dictionary)
        {
            foreach (System.Collections.DictionaryEntry entry in dictionary)
                if (entry.Key is string key) yield return (key, entry.Value);
            yield break;
        }
        if (arguments is string or System.Collections.IEnumerable) yield break;
        foreach (var property in arguments.GetType().GetProperties(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
            yield return (property.Name, property.GetValue(arguments));
        }
    }

    private static string RenderArgumentValue(object? value)
    {
        if (value is null) return "(not set)";
        if (value is string text) return text.Length == 0 ? "(empty)" : OneLine(text);
        if (value is bool flag) return flag ? "true" : "false";
        if (value is System.Text.Json.JsonElement json) return RenderJsonValue(json);
        if (value is System.Collections.IDictionary map)
            return $"object with {map.Count} field{(map.Count == 1 ? "" : "s")}";
        if (value is System.Collections.IEnumerable list)
        {
            var count = 0;
            foreach (var _ in list) count++;
            return $"list with {count} item{(count == 1 ? "" : "s")}";
        }
        return OneLine(value is IFormattable formattable
            ? formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? ""
            : value.ToString() ?? "");
    }

    private static string RenderJsonValue(System.Text.Json.JsonElement json)
    {
        switch (json.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Null:
            case System.Text.Json.JsonValueKind.Undefined:
                return "(not set)";
            case System.Text.Json.JsonValueKind.String:
                return OneLine(json.GetString() ?? "");
            case System.Text.Json.JsonValueKind.True:
                return "true";
            case System.Text.Json.JsonValueKind.False:
                return "false";
            case System.Text.Json.JsonValueKind.Number:
                return json.GetRawText();
            case System.Text.Json.JsonValueKind.Array:
                var count = json.GetArrayLength();
                return $"list with {count} item{(count == 1 ? "" : "s")}";
            case System.Text.Json.JsonValueKind.Object:
                var fields = 0;
                foreach (var _ in json.EnumerateObject()) fields++;
                return $"object with {fields} field{(fields == 1 ? "" : "s")}";
            default:
                return "(not shown)";
        }
    }

    private static bool IsHiddenArgument(string key) =>
        key.EndsWith("token", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("signature", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("authorization", StringComparison.OrdinalIgnoreCase);

    private static string OneLine(string text)
    {
        const int max = 300;
        var clean = new string(text.Select(c =>
            System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator
                ? ' ' : c).ToArray());
        return clean.Length <= max ? clean : $"{clean[..max]}… ({text.Length} characters)";
    }

    private static string Label(string key)
    {
        var clean = OneLine(key);
        if (clean.Length == 0) return key;
        var words = string.Concat(clean.Select((c, i) =>
            i > 0 && char.IsUpper(c) && !char.IsUpper(clean[i - 1]) ? $" {char.ToLowerInvariant(c)}" : c.ToString()));
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string DescribeBinding(StepInputBinding binding, bool currentItem)
    {
        var source = string.IsNullOrWhiteSpace(binding.SourceStepId)
            ? "an earlier step" : $"step '{OneLine(binding.SourceStepId)}'";
        var output = string.IsNullOrWhiteSpace(binding.OutputPath)
            ? "its whole output" : $"its output '{OneLine(binding.OutputPath)}'";
        var text = currentItem
            ? $"current item of {source} ({output})"
            : $"value from {source} ({output})";
        if (binding.Transform is { } transform)
            text += $" — {DescribeTransform(transform)}";
        return text + " — resolved when that step has run";
    }

    private static string DescribeTransform(StepBindingTransform transform)
    {
        if (transform.Kind == StepBindingTransformKind.ReadableText)
            return "converted to readable text";
        var parts = new List<string> { "file path built" };
        if (!string.IsNullOrWhiteSpace(transform.Directory))
            parts.Add($"in folder '{OneLine(transform.Directory)}'");
        if (transform.DirectoryFrom is { } directory)
            parts.Add($"in the folder from step '{OneLine(directory.SourceStepId)}'" +
                (string.IsNullOrWhiteSpace(directory.OutputPath) ? "" : $" output '{OneLine(directory.OutputPath)}'"));
        if (!string.IsNullOrWhiteSpace(transform.Prefix))
            parts.Add($"prefix '{OneLine(transform.Prefix)}'");
        if (!string.IsNullOrWhiteSpace(transform.Suffix))
            parts.Add($"suffix '{OneLine(transform.Suffix)}'");
        if (transform.Extension is { } extension)
            parts.Add(extension.Length == 0 ? "without the source extension" : $"extension '{OneLine(extension)}'");
        return string.Join(", ", parts);
    }

    private static string DescribeFailurePolicy(StepFailurePolicy policy) => policy switch
    {
        StepFailurePolicy.StopOnFailure => "stop",
        StepFailurePolicy.ContinueOnFailure => "continue with the next step",
        _ => policy.ToString()
    };

    // ─────────────────────────────────────────────────────────────────────────
    // Confirmation round-trip (Interface Spec §2.6 / IFC-PS-02)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Evaluates policy; if RequiresConfirmation, renders the prompt via IFC-PS-02
    /// (IPermissionPromptSurface) and re-evaluates exactly once with the user's
    /// decision. Fail-closed: a cancelled prompt or a second RequiresConfirmation
    /// resolves to Denied — never Authorized (IFC-PS-02 "Shell never auto-approves").
    /// </summary>
    // Time the user spends answering confirmation prompts during the current turn.
    // A compound command's time budget measures JARVIS's work, not the user's thinking time.
    private static ExecutionPlan CreateLocalPlan(ClassifiedRequest request, int maxSteps, TimeSpan budget) => new()
    {
        PlanId = request.CorrelationId.Value.ToString("N"),
        OriginalRequest = request.OriginalText,
        Goal = request.OriginalText,
        Version = 1,
        Steps = [],
        MaxStepBudget = maxSteps,
        TimeBudget = budget,
        MaxRiskTier = RiskTier.Low,
        RequiresConfirmation = false,
        IsAiGenerated = false
    };

    private ExecutionPlan AppendLocalStep(ExecutionPlan plan, CapabilityId capability,
        IReadOnlyDictionary<string, object> arguments, int index, IReadOnlyList<StepInputBinding> bindings)
    {
        _capabilityRegistry.TryGetMetadata(capability, out var metadata);
        var step = new ExecutionStep
        {
            StepIndex = index,
            CapabilityId = capability,
            Arguments = arguments,
            InputBindings = bindings,
            FailurePolicy = plan.MaxStepBudget == 1 ? StepFailurePolicy.StopOnFailure : StepFailurePolicy.ContinueOnFailure,
            DeclaredRiskTier = metadata?.RiskTier ?? RiskTier.Low,
            IdempotencyClass = metadata?.IdempotencyClass ?? IdempotencyClass.NonIdempotent,
            Timeout = metadata?.DefaultTimeout ?? TimeSpan.FromSeconds(30)
        };
        return plan with
        {
            Steps = [.. plan.Steps, step],
            MaxRiskTier = step.DeclaredRiskTier > plan.MaxRiskTier ? step.DeclaredRiskTier : plan.MaxRiskTier
        };
    }

    private Task<StepExecutionResult> DispatchLocalStepAsync(ClassifiedRequest request, ExecutionPlan plan,
        LocalTaskOrchestrator.ExecutionRun run, ChannelWriter<TurnStateUpdate> writer, CancellationToken ct,
        string? sourceClause = null) =>
        LocalTaskOrchestrator.ExecuteInteractiveStepAsync(plan, run, request.CorrelationId, request.SessionId,
            request.IsAttendedSession, _capabilities,
            (authorization, token) => AuthorizeWithConfirmationAsync(request.CorrelationId, writer, authorization, token),
            _verificationEngine, _diagLogger, async token =>
            {
                if (plan.MaxStepBudget == 1)
                    await writer.WriteAsync(State(request.CorrelationId, TurnState.Authorized), token);
                await writer.WriteAsync(State(request.CorrelationId, TurnState.Executing, plan.MaxStepBudget == 1
                    ? null : $"Executing step {plan.Steps[^1].StepIndex + 1}..."), token);
            }, ct, sourceClause);

    private static CapabilityResult ExecutionResult(StepExecutionResult result) =>
        result.CapabilityResult is { } capabilityResult &&
        (result.Status == StepExecutionStatus.Completed || capabilityResult.Outcome != CapabilityResultOutcome.Success)
            ? capabilityResult
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown, result.ErrorMessage ?? "The action did not complete.");

    private static string ComposeIncompleteResult(CapabilityResult result) => result.Outcome switch
    {
        CapabilityResultOutcome.PartialSuccess => result.CompensationRequired ?? "Only part of the action completed.",
        CapabilityResultOutcome.Indeterminate => ("I couldn't confirm the outcome. " + result.ReconciliationGuidance).TrimEnd(),
        _ => result.FailureCause switch
        {
            CapabilityFailureCause.AIUnavailable when string.IsNullOrWhiteSpace(result.FailureMessage) => "I couldn't reach the AI provider.",
            CapabilityFailureCause.DeviceUnavailable when string.IsNullOrWhiteSpace(result.FailureMessage) => "The device is unavailable right now.",
            CapabilityFailureCause.InsufficientPrivilege when string.IsNullOrWhiteSpace(result.FailureMessage) => "Windows didn't allow that action.",
            _ => result.FailureMessage ?? "I couldn't complete the action."
        }
    };

    private readonly IApprovalDetails? _approvalDetails;

    private sealed class PromptWait { public TimeSpan Total; }
    private static readonly AsyncLocal<PromptWait?> _promptWait = new();

    private async Task<AuthorizationDecision> AuthorizeWithConfirmationAsync(
        CorrelationId corr, ChannelWriter<TurnStateUpdate> writer,
        AuthorizationRequest request, CancellationToken ct, AuthorizationDecision? initialDecision = null)
    {
        var decision = initialDecision ?? _policy.Authorize(request);

        if (!request.IsAttendedSession || decision.Outcome != AuthorizationOutcome.RequiresConfirmation
            || decision.PromptSpec is null)
            return decision;

        await writer.WriteAsync(State(corr, TurnState.Clarifying,
            $"Confirmation required: {decision.PromptSpec.CapabilityDisplayName}"), ct);

        PermissionGrantScope scope;
        var promptStarted = DateTimeOffset.UtcNow;
        try
        {
            scope = await _promptSurface.ShowPromptAsync(
                decision.PromptSpec with { Details = _approvalDetails?.Describe(request.CapabilityId, request.Arguments) }, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // No answer or cancelled = Deny — the Shell contract (IFC-PS-02)
            // resolves absence of input to deny; surface it as an explicit denial.
            return AuthorizationDecision.Denied(
                DenialCode.InsufficientPermission,
                "Confirmation cancelled — denied (fail-closed).");
        }

        if (_promptWait.Value is { } wait)
            wait.Total += DateTimeOffset.UtcNow - promptStarted;

        var reAuth = _policy.Authorize(request with
        {
            UserConfirmation = new UserConfirmationDecision
            {
                PromptId  = decision.PromptSpec.PromptId,
                Decision  = scope,
                DecidedAt = DateTimeOffset.UtcNow
            }
        });

        // Defense in depth: after one prompt round-trip the policy must have a
        // terminal decision. Anything else fails closed (never loops, never auto-approves).
        if (reAuth.Outcome == AuthorizationOutcome.RequiresConfirmation)
        {
            return AuthorizationDecision.Denied(
                DenialCode.PolicyEvaluationError,
                "Confirmation did not resolve to a terminal decision — denied (fail-closed).");
        }

        return reAuth;
    }

    /// <summary>
    /// Builds the user-facing prompt for a high-impact AI plan (ADR-023 approval).
    /// The prompt is plan-scoped (not capability-scoped) and deliberately offers
    /// only AllowOnce/DenyOnce — a plan approval must never mint a persistent grant
    /// for an arbitrary multi-step AI proposal.
    /// </summary>
    private static ConfirmationPromptSpec BuildPlanPromptSpec(ActionPlan plan, CorrelationId corr)
    {
        var maxRisk = plan.Steps
            .Select(s => s.DeclaredRiskTier)
            .DefaultIfEmpty(RiskTier.Low)
            .Max();

        return new ConfirmationPromptSpec
        {
            PromptId                 = $"PLAN:{plan.PlanId}:{corr}",
            CapabilityId             = string.Join(" + ", plan.Steps.Select(s => s.CapabilityId.Value)),
            CapabilityDisplayName    = $"AI action plan ({plan.Steps.Count} step(s))",
            RiskTier                 = (RiskTierDisplay)(int)maxRisk,
            ScopeDescription         = string.Join("; ", plan.Steps.Select(s => $"step {s.StepIndex}: {s.CapabilityId}")),
            RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
            AvailableScopes          = [PermissionGrantScope.AllowOnce, PermissionGrantScope.DenyOnce]
        };
    }

    /// <summary>
    /// IFC-AG-03 input grounding: the AI planner may reference only registered,
    /// AI-visible capabilities (Interface Spec §2.8 — registry/discovery only,
    /// never execution access). An empty list is a bug, not a valid state.
    /// </summary>
    private IReadOnlyList<CapabilityMetadataSummary> BuildCapabilitySummaries() =>
        _capabilityRegistry.Discover()
            .Where(m => m.Visibility is CapabilityVisibility.UserInvocable
                       or CapabilityVisibility.AIInvocable)
            .Where(m => _capabilityAvailability?.IsAvailable(m.CapabilityId) ?? true)
            .Select(m => new CapabilityMetadataSummary(
                m.CapabilityId.Value, m.DisplayName, m.CategoryCode)
            {
                ArgumentSchema = _argumentSchemas?.DescribeArguments(m.CapabilityId),
                OutputSchema = _argumentSchemas?.DescribeOutput(m.OutputType) ?? m.OutputSchema
            })
            .ToList();

    // ─────────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static TurnStateUpdate State(CorrelationId corr, TurnState state, string? status = null) =>
        new() { CorrelationId = corr, State = state, Timestamp = DateTimeOffset.UtcNow, StatusMessage = status };

    private const string MemoryScopeQuestion =
        "I need a clear temporary-memory instruction. Please give the note as a separate request and say how long to keep it.";

    private static TurnStateUpdate Terminal(
        CorrelationId corr, TurnState ts, string? text, string? detail = null, bool textAlreadyStreamed = false,
        TurnCompletion completion = TurnCompletion.None, IReadOnlyList<SegmentOutcome>? segments = null) => new()
    {
        CorrelationId         = corr,
        State                 = ts,
        Timestamp             = DateTimeOffset.UtcNow,
        AssistantTextFragment = textAlreadyStreamed ? null : text,  // Don't duplicate streamed text
        StatusMessage         = detail,
        FinalOutcome          = new TurnOutcome
        {
            Kind          = ts switch
            {
                TurnState.Presented      => TurnOutcomeKind.Success,
                TurnState.Clarifying     => TurnOutcomeKind.Clarify,
                TurnState.PartialSuccess => TurnOutcomeKind.PartialSuccess,
                TurnState.Denied         => TurnOutcomeKind.Denied,
                TurnState.Cancelled      => TurnOutcomeKind.Cancelled,
                TurnState.Unsupported    => TurnOutcomeKind.Unsupported,
                TurnState.Indeterminate  => TurnOutcomeKind.Indeterminate,
                _                        => TurnOutcomeKind.Failed
            },
            CorrelationId = corr,
            AssistantText = text,
            Completion    = completion,
            Segments      = segments,
            DenialReason  = ts == TurnState.Denied        ? detail : null,
            FailureCause  = ts == TurnState.Failed        ? detail : null
        }
    };

    private static CapabilityId ResolveCapabilityId(RequestClassification c) =>
        c.IntentName switch
        {
            "SetSystemVolume"         => CapabilityId.SetSystemVolume,
            "SetDisplayBrightness"    => CapabilityId.SetDisplayBrightness,
            "SetPowerState"           => CapabilityId.SetPowerState,
            "ToggleSystemSetting"     => CapabilityId.ToggleSystemSetting,
            "SearchFiles"             => CapabilityId.SearchFiles,
            "IntelligentSystemControl"=> CapabilityId.IntelligentSystemControl,
            "ReadFileContent"         => CapabilityId.ReadFileContent,
            "MoveFile"                => CapabilityId.MoveFile,
            "DeleteFile"              => CapabilityId.DeleteFile,
            "CreateFolder"            => CapabilityId.CreateFolder,
            "DeleteFolder"            => CapabilityId.DeleteFolder,
            "OpenFile"                => CapabilityId.OpenFile,
            "GetFileInfo"             => CapabilityId.GetFileInfo,
            "CreateFile"              => CapabilityId.CreateFile,
            "RenameFile"              => CapabilityId.RenameFile,
            "CopyFile"                => CapabilityId.CopyFile,
            "TakeScreenshot"          => CapabilityId.TakeScreenshot,
            "AnalyzeScreenshot"       => CapabilityId.AnalyzeScreenshot,
            "FindSimilarImages"       => CapabilityId.FindSimilarImages,
            "CloseWindow"             => CapabilityId.CloseWindow,
            "MinimizeWindow"          => CapabilityId.MinimizeWindow,
            "MaximizeWindow"          => CapabilityId.MaximizeWindow,
            "RestoreWindow"           => CapabilityId.RestoreWindow,
            "ShowDesktop"             => CapabilityId.ShowDesktop,
            "SetRadioState"           => CapabilityId.SetRadioState,
            "SearchYouTube"           => CapabilityId.SearchYouTube,
            "CloseAllWindows"         => CapabilityId.CloseAllWindows,
            "FocusWindow"             => CapabilityId.FocusWindow,
            "ArrangeWindows"          => CapabilityId.ArrangeWindows,
            "ListOpenWindows"         => CapabilityId.ListOpenWindows,
            "LaunchApplication"       => CapabilityId.LaunchApplication,
            "TerminateProcess"        => CapabilityId.TerminateProcess,
            "ListRunningProcesses"    => CapabilityId.ListRunningProcesses,
            "ControlMediaPlayback"    => CapabilityId.ControlMediaPlayback,
            "SendApplicationCommand"  => CapabilityId.SendApplicationCommand,
            "NavigateBrowser"         => CapabilityId.NavigateBrowser,
            "ExtractPageContent"      => CapabilityId.ExtractPageContent,
            "FillWebForm"             => CapabilityId.FillWebForm,
            "SubmitWebForm"           => CapabilityId.SubmitWebForm,
            "LocalSearch"             => CapabilityId.LocalSearch,
            "WebSearch"               => CapabilityId.WebSearch,
            "CreateReminder"          => CapabilityId.CreateReminder,
            "CancelSchedule"          => CapabilityId.CancelSchedule,
            "RecallMemory"            => CapabilityId.RecallMemory,
            "CorrectMemory"           => CapabilityId.CorrectMemory,
            "DeleteMemory"            => CapabilityId.DeleteMemory,
            "ExportMemory"            => CapabilityId.ExportMemory,
            "SummarizeText"           => CapabilityId.SummarizeText,
            "GenerateText"            => CapabilityId.GenerateText,
            "GetSystemHealthReport"   => CapabilityId.GetSystemHealthReport,
            "ExportDiagnosticLogs"    => CapabilityId.ExportDiagnosticLogs,
            "GetCpuInfo"              => CapabilityId.GetCpuInfo,
            "GetMemoryInfo"           => CapabilityId.GetMemoryInfo,
            "GetDiskInfo"             => CapabilityId.GetDiskInfo,
            "GetBatteryInfo"          => CapabilityId.GetBatteryInfo,
            "ListProcesses"           => CapabilityId.ListProcesses,
            "GetNetworkInfo"          => CapabilityId.GetNetworkInfo,
            "GetConfigValue"          => CapabilityId.GetConfigValue,
            "SetConfigValue"          => CapabilityId.SetConfigValue,
            "InstallPlugin"           => CapabilityId.InstallPlugin,
            "EnableDisablePlugin"     => CapabilityId.EnableDisablePlugin,
            "GetWeather"              => CapabilityId.GetWeather,
            "ComposeEmailDraft"       => CapabilityId.ComposeEmailDraft,
            "SendEmail"               => CapabilityId.SendEmail,
            "RunWorkflow"             => CapabilityId.RunWorkflow,
            "CancelWorkflowRun"       => CapabilityId.CancelWorkflowRun,
            "ListWorkflows"           => CapabilityId.ListWorkflows,
            "CaptureClipboardNote"    => CapabilityId.CaptureClipboardNote,
            "CreateQuickNote"         => CapabilityId.CreateQuickNote,
            "SetVoicePersona"         => CapabilityId.SetVoicePersona,
            "SetWakeWordSensitivity"  => CapabilityId.SetWakeWordSensitivity,
            "GetCurrentTime"          => CapabilityId.GetCurrentTime,
            _                         => new CapabilityId(string.Empty)
        };

    // Canonical capability name (the CapabilityId static field name, e.g. "ReadFileContent")
    // keyed by id value. Intent names reaching the formatter vary by route (DCM name,
    // AI display name "Read File Content", snake_case), so the formatter keys on this instead.
    private static readonly Dictionary<string, string> CanonicalCapabilityNames =
        typeof(CapabilityId).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.FieldType == typeof(CapabilityId))
            .Select(f => (Id: ((CapabilityId)f.GetValue(null)!).Value, f.Name))
            .Where(x => !string.IsNullOrEmpty(x.Id))
            .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

    private readonly record struct ReplyPart(string Text, bool Verbatim = false);

    internal static string WithStepReplies(ExecutionPlanResult? result, string summary)
    {
        if (result is null || result.StepResults.Count == 0) return summary;
        IEnumerable<ReplyPart> Parts(StepExecutionResult step) => step.Iterations is { } iterations
            ? iterations.Count == 0
                ? [new ReplyPart("There were no items to process.")]
                : iterations.Select(item => ComposeStepReplyPart(item))
            : [ComposeStepReplyPart(step)];
        return ComposeAssistantReply(result.StepResults.SelectMany(Parts));
    }

    private static ReplyPart ComposeStepReplyPart(StepExecutionResult step, string? intentName = null)
    {
        if (step.CapabilityResult is { Outcome: not CapabilityResultOutcome.Success } incomplete)
            return new ReplyPart(ComposeIncompleteResult(incomplete));
        if (step.Status != StepExecutionStatus.Completed || step.CapabilityResult is not { } result)
            return new ReplyPart(step.ErrorMessage ??
                (step.Status == StepExecutionStatus.Skipped ? "I skipped that action." : "I couldn't complete that action."));

        return new ReplyPart(
            ComposeCapabilityResponseFor(step.CapabilityId, intentName, result),
            Verbatim: step.CapabilityId == CapabilityId.ReadFileContent);
    }

    private static string ComposeStepReply(StepExecutionResult step, string? intentName = null) =>
        ComposeStepReplyPart(step, intentName).Text;

    private static string ComposeAssistantReply(IEnumerable<string> messages) =>
        ComposeAssistantReply(messages.Select(message => new ReplyPart(message)));

    private static string ComposeAssistantReply(IEnumerable<ReplyPart> parts)
    {
        var replies = new List<string>();
        var actions = new List<string>();
        var hasVerbatim = false;

        void FlushActions()
        {
            if (actions.Count == 0) return;
            var joined = actions.Count == 1
                ? actions[0]
                : string.Join(", ", actions.Take(actions.Count - 1)) + " and " + actions[^1];
            replies.Add($"Sir, I've {joined}.");
            actions.Clear();
        }

        foreach (var part in parts)
        {
            if (part.Verbatim)
            {
                if (part.Text.Length == 0) continue;
                FlushActions();
                hasVerbatim = true;
                replies.Add(part.Text);
                continue;
            }

            var message = part.Text.Trim();
            if (message.Length == 0) continue;
            var clause = message.TrimEnd('.');
            if (message is "Playing." or "Paused.")
            {
                actions.Add(message == "Playing." ? "started playback" : "paused playback");
                continue;
            }
            if (!message.Contains('\n') && (clause.StartsWith("Opened ", StringComparison.Ordinal)
                || clause.StartsWith("Entered the requested text", StringComparison.Ordinal)
                || clause.StartsWith("Created ", StringComparison.Ordinal)
                || clause.StartsWith("Closed ", StringComparison.Ordinal)
                || clause.StartsWith("Paused ", StringComparison.Ordinal)
                || clause.StartsWith("Waited ", StringComparison.Ordinal)
                || clause.StartsWith("Found ", StringComparison.Ordinal)))
            {
                actions.Add(char.ToLowerInvariant(clause[0]) + clause[1..]);
                continue;
            }

            FlushActions();
            replies.Add(message.EndsWith('.') || message.EndsWith('!') || message.EndsWith('?')
                || message.Contains('\n') ? message : message + ".");
        }

        FlushActions();
        if (replies.Count == 0) return "I couldn't confirm a result, sir.";
        return string.Join(hasVerbatim ? Environment.NewLine : " ", replies);
    }

    private static string ComposeCapabilityResponseFor(CapabilityId capabilityId, string? intentName, CapabilityResult result)
    {
        var intent = !string.IsNullOrEmpty(capabilityId.Value) &&
                     CanonicalCapabilityNames.TryGetValue(capabilityId.Value, out var canonical)
            ? canonical
            : intentName ?? "command";
        return ComposeCapabilityResponse(intent, result);
    }

    internal static string ComposeCapabilityResponse(string intent, CapabilityResult result)
    {
        if (result.Outcome != CapabilityResultOutcome.Success)
            return ComposeIncompleteResult(result);

        var response = intent switch
        {
            "SetSystemVolume"         => GetProp(result.OutputPayload, "mute") is { } muted
                                           ? (muted.Equals("True", StringComparison.OrdinalIgnoreCase) ? "Muted." : "Unmuted.")
                                           : GetProp(result.OutputPayload, "level") is { } vol ? $"Volume set to {vol}%." : "Volume adjusted.",
            "SetDisplayBrightness"    => GetProp(result.OutputPayload, "level") is { } bri ? $"Brightness set to {bri}%." : "Brightness adjusted.",
            "SetPowerState"           => "Power state change initiated.",
            "ToggleSystemSetting"     => GetProp(result.OutputPayload, "message") ?? (GetProp(result.OutputPayload, "setting") ?? "").ToLowerInvariant() switch
                                         {
                                             "darkmode" or "dark-mode" or "appsdarkmode" => "Dark mode setting updated.",
                                             "showfileextensions" or "fileextensions"   => "File extensions setting updated.",
                                             "showhiddenfiles" or "hiddenfiles"         => "Hidden files setting updated.",
                                             _                                          => "Setting toggled."
                                         },
            "TakeScreenshot"          => GetProp(result.OutputPayload, "message") ?? "Screenshot taken.",
            "AnalyzeScreenshot"       => FormatAnalyzeScreenshotResult(result.OutputPayload),
            "CloseWindow"             => ExtractTextPayload(result.OutputPayload) ?? "Done",
            "MinimizeWindow"          => GetProp(result.OutputPayload, "message") is { Length: > 0 } minMessage
                                           ? minMessage
                                           : GetProp(result.OutputPayload, "windowTitle") is { Length: > 0 } minTitle ? $"Minimized {minTitle}." : "Done",
            "MaximizeWindow"          => GetProp(result.OutputPayload, "message") is { Length: > 0 } maxMessage ? maxMessage : "Window maximized.",
            "RestoreWindow"           => GetProp(result.OutputPayload, "message") is { Length: > 0 } restoreMessage ? restoreMessage : "Window restored.",
            "ShowDesktop"             => GetProp(result.OutputPayload, "message") is { Length: > 0 } desktopMessage ? desktopMessage : "Desktop shown.",
            "FocusWindow"             => GetProp(result.OutputPayload, "message") ?? FormatFocusWindowResult(result.OutputPayload),
            "LaunchApplication"       => GetProp(result.OutputPayload, "target") is { Length: > 0 } target
                                           ? GetProp(result.OutputPayload, "pid") is { Length: > 0 }
                                               ? $"Opened {ExtractAppName(target)}."
                                               : $"Asked Windows to open {ExtractAppName(target)}."
                                           : "Sent the application launch request.",
            "TerminateProcess"        => GetProp(result.OutputPayload, "count") is { } killed && killed != "0"
                                           ? $"Ended {killed} process{(killed == "1" ? "" : "es")}." : "No matching process was running.",
            "ControlMediaPlayback"    => GetProp(result.OutputPayload, "status") switch
                                         {
                                             "alreadyPlaying" => "It's already playing.",
                                             "alreadyPaused"  => "Nothing is playing right now.",
                                             "noPlayer"       => "I sent play, but nothing started. Open the player or press play in it once.",
                                             _ => GetProp(result.OutputPayload, "command") switch
                                         {
                                             "Play"     => "Playing.",
                                             "Pause"    => "Paused.",
                                             "Stop"     => "Playback stopped.",
                                             "Next"     => "Skipped to the next track.",
                                             "Previous" => "Back to the previous track.",
                                             _          => "Toggled play/pause."
                                         }
                                         },
            "SendKeyboardShortcut"    => GetProp(result.OutputPayload, "shortcut") is { Length: > 0 } keys ? $"Pressed {keys.TrimStart('+')}." : "Keys pressed.",
            "SendKeystrokes"          => "Keys sent.",
            "TypeText"                => GetProp(result.OutputPayload, "contentVerified") == "True"
                                           ? "Entered the requested text."
                                           : "I sent the text, but couldn't verify what appeared.",
            "ScrollMouse"             => GetProp(result.OutputPayload, "amount") is { } amt && amt.StartsWith('-') ? "Scrolled down." : "Scrolled up.",
            "ClickMouse"              => (GetProp(result.OutputPayload, "doubleClick") == "True" ? "Double-clicked" : "Clicked")
                                         + (GetProp(result.OutputPayload, "button") is { } btn && btn != "Left" ? $" ({btn.ToLowerInvariant()} button)." : "."),
            "MoveMouse"               => GetProp(result.OutputPayload, "x") is { } mx && GetProp(result.OutputPayload, "y") is { } my
                                           ? $"Moved the mouse to {mx}, {my}." : "Mouse moved.",
            "SendApplicationCommand"  => "Command sent to application.",
            "CreateReminder"          => ExtractTextPayload(result.OutputPayload) is { Length: > 0 } r ? r : "Reminder set.",
            "SearchFiles"             => FormatSearchFilesResult(result.OutputPayload),
            "LocalSearch" or "Local Search" => FormatLocalSearchResult(result.OutputPayload),
            "OpenFile"                => GetProp(result.OutputPayload, "path") is { } path
                                           ? GetProp(result.OutputPayload, "documentWindowVerified") == "True"
                                               ? $"Opened {Path.GetFileName(path)}."
                                               : $"Asked Windows to open {Path.GetFileName(path)}."
                                           : "Sent the open-file request.",
            "IntelligentSystemControl"=> ExtractTextPayload(result.OutputPayload) ?? "Task completed.",
            "ListOpenWindows"         => FormatListWindowsResult(result.OutputPayload),
            "WebSearch"               => FormatWebSearchResult(result.OutputPayload),
            "GetWeather"              => FormatWeatherResult(result.OutputPayload),
            "GetSystemHealthReport"   => FormatSystemHealthResult(result.OutputPayload),
            "ExportDiagnosticLogs"    => "Diagnostic logs exported.",
            "NavigateBrowser"         => FormatNavigateBrowserResult(result.OutputPayload),
            "ExtractPageContent"      => FormatPageContent(result.OutputPayload),
            "FillWebForm"             => GetProp(result.OutputPayload, "visibleFieldsFilled") == "True"
                ? "I filled the form in your browser. Nothing has been submitted yet."
                : "Nothing was typed on the page, because your browser isn't connected to JARVIS. Choose Copy Browser Pairing Token in my tray menu, paste it into the JARVIS browser extension, then ask me to fill the form again.",
            "SubmitWebForm"           => GetProp(result.OutputPayload, "message") ?? "Web form submitted.",
            "ComposeEmailDraft"       => "Email draft saved.",
            // F16: the handler opens a mailto draft; nothing is sent until the user sends it.
            "SendEmail"               => "Opened your mail app with the message ready to send.",
            "CaptureClipboardNote"    => "Clipboard note saved.",
            "GetConfigValue" or "Get Config Value" => FormatConfigValue(result.OutputPayload),
            "SetConfigValue" or "Set Config Value" => GetProp(result.OutputPayload, "restartRequired") == "True"
                ? "Setting saved. It will take effect when JARVIS restarts."
                : "Setting saved and applied.",
            "VerifyContent" or "VerifyFileContent" or "Verify File Content" => GetProp(result.OutputPayload, "matched") switch
                                         {
                                             "True" => "The file contents match the expected text.",
                                             "False" => "The file contents do not match the expected text.",
                                             _ => "I could not verify the file contents."
                                         },
            "SummarizeText"           => ExtractTextPayload(result.OutputPayload) ?? "Summary complete.",
            "GenerateText"            => ExtractTextPayload(result.OutputPayload) ?? "Text generated.",
            "MoveFile"                => "File moved.",
            "DeleteFile"              => GetProp(result.OutputPayload, "recycled") == "True"
                                           ? "File moved to the Recycle Bin." : "File deleted.",
            "CreateFolder"            => GetProp(result.OutputPayload, "existed") == "True"
                                           ? "The folder already exists." : "Folder created.",
            "DeleteFolder"            => "Folder moved to the Recycle Bin.",
            "GetFileInfo"             => FormatFileInfoResult(result.OutputPayload),
            "CreateFile"              => "File created.",
            "RenameFile"              => "File renamed.",
            "CopyFile"                => "File copied.",
            "ArrangeWindows"          => ExtractTextPayload(result.OutputPayload) ?? "Windows arranged.",
            "SetRadioState"           => ExtractTextPayload(result.OutputPayload) ?? "Done.",
            "SearchYouTube"           => ExtractTextPayload(result.OutputPayload) ?? "Opened YouTube.",
            "CloseAllWindows"         => ExtractTextPayload(result.OutputPayload) ?? "Closed the windows.",
            "CorrectMemory"           => "Memory record corrected.",
            "ExportMemory"            => ExtractTextPayload(result.OutputPayload) ?? "Memory exported.",
            "ReadFileContent"         => FormatReadFileContentResult(result.OutputPayload),
            "InstallPlugin"           => "Plugin installation initiated.",
            "RunWorkflow"             => GetProp(result.OutputPayload, "message") ?? "Workflow started.",
            "ListWorkflows"           => GetProp(result.OutputPayload, "message") ?? "No workflows found.",
            "EnableDisablePlugin"     => "Plugin state updated.",
            "CancelWorkflowRun"       => "Workflow run cancelled.",
            "SetVoicePersona"         => GetProp(result.OutputPayload, "applied") == "True"
                ? "Voice persona selected."
                : "Voice persona preference saved.",
            "SetWakeWordSensitivity"  => GetProp(result.OutputPayload, "applied") == "True"
                ? "Wake-word sensitivity updated. It takes effect when wake-word listening is enabled."
                : "Saved your wake-word sensitivity preference. The detector still uses its built-in sensitivity.",
            "CreateQuickNote"         => GetProp(result.OutputPayload, "sessionOnly") == "True"
                                           ? "I'll remember that for this session." : "Note saved.",
            "RecallMemory"            => FormatRecallMemoryResult(result.OutputPayload),
            "DeleteMemory"            => ExtractTextPayload(result.OutputPayload) ?? "Memory deleted.",
            "ModifyReminder"          => FormatModifyReminderResult(result),
            "CancelSchedule"          => FormatCancelScheduleResult(result),
            "SnoozeReminder"          => FormatSnoozeReminderResult(result),
            "GetReminder"             => FormatGetReminderResult(result),
            "ListReminders"           => FormatListRemindersResult(result.OutputPayload),
            "GetCurrentTime"          => FormatTimeResult(result.OutputPayload),
            "GetCpuInfo"              => FormatCpuInfoResult(result.OutputPayload),
            "GetMemoryInfo"           => FormatMemoryInfoResult(result.OutputPayload),
            "GetDiskInfo"             => FormatDiskInfoResult(result.OutputPayload),
            "GetBatteryInfo"          => FormatBatteryInfoResult(result.OutputPayload),
            "ListProcesses"           => FormatListProcessesResult(result.OutputPayload),
            "CheckInternetConnection" => FormatInternetConnectionResult(result.OutputPayload),
            "GetNetworkInfo"          => FormatNetworkInfoResult(result.OutputPayload),
            "ListRunningProcesses"    => FormatRunningProcessesResult(result.OutputPayload),
            "GetPublicIp"             => GetProp(result.OutputPayload, "publicIp") is { Length: > 0 } ip
                                           ? $"Your public IP is {ip}." : "Public IP not available.",
            "PingHost"                => FormatPingResult(result.OutputPayload),
            "GetActiveWindowInfo"     => GetProp(result.OutputPayload, "title") is { Length: > 0 } t
                                           ? $"Active window: {t} ({GetProp(result.OutputPayload, "processName")})."
                                           : "No active window.",
            "FindUiElement"          => FormatUiElementMatches(result.OutputPayload),
            _                         => ExtractTextPayload(result.OutputPayload) ?? "Done."
        };
        
        Console.WriteLine($"[TurnOrch] ComposeCapabilityResponse - Intent: '{intent}', Response: '{response}'");
        return response;
    }

    private static string FormatFocusWindowResult(object? payload)
    {
        try
        {
            if (payload == null) return "Window focused.";
            
            // Try reflection to get windowTitle property
            var type = payload.GetType();
            var prop = type.GetProperty("windowTitle");
            if (prop != null)
            {
                var title = prop.GetValue(payload)?.ToString();
                if (!string.IsNullOrWhiteSpace(title))
                    return $"Focused window: {title}";
            }
            
            return "Window focused.";
        }
        catch { return "Window focused."; }
    }

    private static string FormatAnalyzeScreenshotResult(object? payload)
    {
        try
        {
            if (payload == null) return "Screenshot analyzed.";
            
            var type = payload.GetType();
            var analysisProp = type.GetProperty("Analysis");
            
            if (analysisProp != null)
            {
                var analysis = analysisProp.GetValue(payload)?.ToString();
                if (!string.IsNullOrWhiteSpace(analysis))
                    return analysis; // Return the AI's description directly
            }
            
            return "Screenshot analyzed.";
        }
        catch { return "Screenshot analyzed."; }
    }

    private static string FormatListWindowsResult(object? payload)
    {
        try
        {
            if (payload == null) return "Windows listed.";
            
            // Payload is now a List<WindowInfo> directly
            if (payload is System.Collections.IList list)
            {
                var count = list.Count;
                if (count == 0)
                    return "No open windows found.";
                
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(count == 1 ? "Found 1 open window:" : $"Found {count} open windows:");
                sb.AppendLine();
                
                foreach (var item in list)
                {
                    var type = item.GetType();
                    var titleProp = type.GetProperty("Title");
                    var processProp = type.GetProperty("ProcessName");
                    
                    var title = titleProp?.GetValue(item) as string ?? "Unknown";
                    var process = processProp?.GetValue(item) as string ?? "Unknown";
                    
                    sb.AppendLine($"• {title} ({process})");
                }
                
                return sb.ToString().TrimEnd();
            }
            
            return "Windows listed.";
        }
        catch (Exception ex)
        {
            return $"Windows listed (formatting error: {ex.Message}).";
        }
    }

    private static string FormatSystemHealthResult(object? payload)
    {
        try
        {
            dynamic d = AsDynamic(payload!);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("System Health Report:");
            sb.AppendLine($"  CPU Usage: {d.CpuUsagePercent}%");
            sb.AppendLine($"  RAM: {d.RamUsedMb} MB / {d.RamTotalMb} MB used");
            
            if (d.Drives != null && ((System.Collections.IEnumerable)d.Drives).Cast<object>().Any())
            {
                sb.AppendLine("  Drives:");
                foreach (var drive in d.Drives)
                {
                    sb.AppendLine($"    {drive.Name} {drive.UsedPercent}% used ({drive.FreeGb} GB free)");
                }
            }
            
            if (d.Battery != null && d.Battery.IsPresent)
            {
                sb.AppendLine($"  Battery: {d.Battery.ChargePercent}% {(d.Battery.IsCharging ? "(charging)" : "")}");
            }
            
            var uptimeHours = (long)d.UptimeSeconds / 3600;
            sb.Append($"  Uptime: {uptimeHours} hours");
            
            return sb.ToString();
        }
        catch { return "System health report retrieved."; }
    }

    private static string FormatWebSearchResult(object? payload)
    {
        try
        {
            // First try to extract the "message" field which has formatted results
            var messageValue = ExtractTextPayload(payload);
            if (!string.IsNullOrEmpty(messageValue))
                return messageValue;
            
            // Fallback: try dynamic extraction
            dynamic d = AsDynamic(payload!);
            
            // Check if there's a message property
            try
            {
                if (d.message != null)
                    return d.message.ToString();
            }
            catch { /* message property doesn't exist */ }
            
            // Last resort: basic info
            return $"Search complete for '{d.query}' — found {d.resultCount} results.";
        }
        catch { return "Search complete."; }
    }

    private static string FormatNavigateBrowserResult(object? payload)
    {
        try
        {
            dynamic d = AsDynamic(payload!);
            var url = d.url?.ToString() ?? "the requested URL";
            return $"Opened {url}";
        }
        catch { return "Browser navigated."; }
    }

    internal static string FormatWeatherResult(object? payload)
    {
        try
        {
            // Use reflection to handle property name variations
            var payloadType = payload?.GetType();
            if (payloadType == null) return "Weather information is currently unavailable.";

            if (payloadType.GetProperty("forecast")?.GetValue(payload) is true &&
                payloadType.GetProperty("summary")?.GetValue(payload) is string forecast)
                return forecast;

            var locationProp = payloadType.GetProperty("location") ?? payloadType.GetProperty("Location");
            var summaryProp = payloadType.GetProperty("summary") ?? payloadType.GetProperty("Summary");

            if (locationProp != null && summaryProp != null)
            {
                var location = locationProp.GetValue(payload)?.ToString() ?? "your location";
                var summary = summaryProp.GetValue(payload)?.ToString() ?? "No data";
                
                // Parse summary format: "Location: emoji temperature"
                // Example: "Sonipat: ☁️  +19°C" or "(Offline — weather unavailable)"
                if (summary.Contains("Offline") || summary.Contains("unavailable"))
                {
                    return $"I'm offline right now, so I can't fetch the latest weather for {location}.";
                }
                
                // Extract temperature and condition from summary
                // Remove location prefix if present
                var weatherPart = summary;
                if (summary.Contains(":"))
                {
                    weatherPart = summary.Substring(summary.IndexOf(":") + 1).Trim();
                }
                
                // Clean up emojis and symbols for natural speech
                // wttr.in "format=3" text, e.g. "⛅️  +11°C": emoji (with U+FE0F variation
                // selectors) read aloud as symbol names. These literals were garbled before (F9)
                // and never matched.
                weatherPart = weatherPart.Replace("\uFE0F", "")
                    .Replace("☀", "sunny").Replace("⛅", "partly cloudy").Replace("☁", "cloudy")
                    .Replace("🌦", "showers").Replace("🌧", "rainy").Replace("⛈", "stormy").Replace("🌩", "thundery")
                    .Replace("🌨", "snowy").Replace("🌫", "foggy").Replace("❄", "cold").Replace("🌡", "")
                    .Replace("°C", " degrees celsius").Replace("°F", " degrees fahrenheit")
                    .Replace("+", "").Trim();
                weatherPart = System.Text.RegularExpressions.Regex.Replace(weatherPart, @"\s{2,}", " ");
                
                return $"The weather in {location} is {weatherPart}.";
            }

            // Fallback to dynamic
            dynamic d = AsDynamic(payload!);
            var summaryText = d.summary?.ToString() ?? "unknown";
            var locationText = d.location?.ToString() ?? "your location";
            
            if (summaryText.Contains("Offline") || summaryText.Contains("unavailable"))
            {
                return $"I'm offline right now, so I can't fetch the latest weather for {locationText}.";
            }
            
            return $"The weather in {locationText} is {summaryText}.";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Weather Format Error] {ex.Message}");
            return "I couldn't retrieve the weather information right now.";
        }
    }

    private static string FormatTimeResult(object? payload)
    {
        try
        {
            dynamic d = AsDynamic(payload!);
            var result = payload as JARVIS.CapabilityPlatform.Handlers.CurrentTimeResult;
            var zone = string.IsNullOrWhiteSpace(result?.RequestedZone) ? "" : $" in {result.RequestedZone}";
            return result?.Component switch
            {
                "time" => $"It's {d.LocalTime12h}{zone}.",
                "date" or "day" => $"It's {d.DayOfWeek}, {d.LongDate}{zone}.",
                _ => $"It's {d.LocalTime12h} on {d.DayOfWeek}, {d.LongDate}."
            };
        }
        catch { return "Time retrieved."; }
    }

    private static string FormatPageContent(object? payload)
    {
        var text = ExtractTextPayload(payload) ?? "I found no text on that page.";
        return GetProp(payload, "note") is { Length: > 0 } note ? $"{text}\n\n{note}" : text;
    }

    private static string FormatReadFileContentResult(object? payload)
    {
        if (payload is null) return "No file content was returned.";
        var path = GetProp(payload, "path");
        var text = GetProp(payload, "text");
        var truncated = string.Equals(GetProp(payload, "truncated"), "True", StringComparison.OrdinalIgnoreCase);

        var body = text switch
        {
            null => "No file content was returned.",
            "" => "The file is empty.",
            var content when string.IsNullOrWhiteSpace(content) =>
                "The file contains only whitespace (no visible text).",
            var content => content
        };

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(path)) parts.Add($"File: {path}");
        parts.Add(body);
        if (truncated)
            parts.Add("Truncated: this file is larger than 64 KiB, so only the first 64 KiB is shown.");
        return string.Join(Environment.NewLine, parts);
    }

    private static string? ExtractTextPayload(object? payload)
    {
        if (payload is string s && !string.IsNullOrWhiteSpace(s))
            return s;
        
        // Handle payload objects carrying their text under a common property name
        // (handlers use message / text / summary / content / result).
        foreach (var name in new[] { "message", "text", "summary", "content", "result" })
        {
            if (GetProp(payload, name) is { } value && !string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    /// <summary>Reads a property (case-insensitive) from a payload object as a string; null when absent.</summary>
    private static string? GetProp(object? payload, string name)
    {
        if (payload == null || payload is string) return null;
        try
        {
            if (payload is IReadOnlyDictionary<string, object> values && values.TryGetValue(name, out var scalar))
                return scalar is string or bool or int or long or double or decimal
                    ? Convert.ToString(scalar, System.Globalization.CultureInfo.InvariantCulture) : null;
            var prop = payload.GetType().GetProperty(name,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.IgnoreCase);
            var value = prop?.GetValue(payload);
            // Scalars only: collections/objects are not text.
            return value is string s ? s
                 : value is null || value is System.Collections.IEnumerable ? null
                 : value.GetType().IsPrimitive || value is decimal ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
                 : null;
        }
        catch { return null; }
    }

    /// <summary>Extracts a friendly application name from an executable path or URI.</summary>
    private static string ExtractAppName(string target)
    {
        // Handle ms-settings: URIs
        if (target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
            return "Settings";
        
        // Handle other URIs
        if (target.Contains("://") || (target.Contains(":") && !target.Contains("\\")))
            return target;
        
        // Extract filename from path
        var fileName = System.IO.Path.GetFileNameWithoutExtension(target);
        
        // Clean up common patterns
        return fileName switch
        {
            "notepad" => "Notepad",
            "calc" => "Calculator",
            "mspaint" => "Paint",
            "explorer" => "File Explorer",
            "WINWORD" => "Word",
            "EXCEL" => "Excel",
            "POWERPNT" => "PowerPoint",
            "OUTLOOK" => "Outlook",
            "chrome" => "Chrome",
            "msedge" => "Edge",
            "firefox" => "Firefox",
            "brave" => "Brave",
            _ => fileName
        };
    }

    private static string FormatUiElementMatches(object? payload)
    {
        if (payload?.GetType().GetProperty("elements")?.GetValue(payload) is not System.Collections.IEnumerable elements)
            return "UI search results are unavailable.";

        var matches = elements.Cast<object>().ToArray();
        if (matches.Length == 0)
            return "No matching UI elements found.";

        var labels = matches.Select(element => GetProp(element, "name") ?? GetProp(element, "automationId"))
            .OfType<string>().Where(label => !string.IsNullOrWhiteSpace(label)).Distinct().Take(5).ToArray();
        var count = matches.Length == 1 ? "1 matching UI element" : $"{matches.Length} matching UI elements";
        return labels.Length == 0 ? $"Found {count}." : $"Found {count}, including {string.Join(", ", labels)}.";
    }

    private static string FormatRunningProcessesResult(object? payload)
    {
        if (payload == null) return "Process list not available.";
        try
        {
            if (payload.GetType().GetProperty("processes")?.GetValue(payload) is not System.Collections.IEnumerable rows)
                return "No processes found.";
            var names = new List<string>();
            foreach (var r in rows)
                if (r?.GetType().GetProperty("ProcessName")?.GetValue(r) is string n) names.Add(n);
            if (names.Count == 0) return "No processes found.";
            var distinct = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var shown = string.Join(", ", distinct.Take(15));
            return $"Showing {names.Count} processes ({distinct.Count} distinct): {shown}{(distinct.Count > 15 ? ", …" : "")}.";
        }
        catch { return "(response error: process list)"; }
    }

    private static string FormatPingResult(object? payload)
    {
        var host = GetProp(payload, "host");
        if (host == null) return "Ping complete.";
        var sent = GetProp(payload, "sent");
        var received = GetProp(payload, "received");
        var avg = GetProp(payload, "avgRoundTripMs");
        return received == "0"
            ? $"{host} did not respond ({sent} sent, 0 received)."
            : $"{host} replied to {received}/{sent} pings, average {avg} ms.";
    }

    private static string FormatSearchFilesResult(object? payload)
    {
        if (payload == null) return "Search complete.";
        try
        {
            var files = payload.GetType().GetProperty("Files")?.GetValue(payload) as IEnumerable<string>
                        ?? payload as IEnumerable<string>;
            if (files == null) return "Search complete.";
            var list = files.ToList();
            if (list.Count == 0) return "No matching files found.";
            if (list.Count == 1) return $"Found {Path.GetFileName(list[0])}.";
            var total = GetProp(payload, "TotalFound") ?? list.Count.ToString();
            var names = list.Take(5).Select(Path.GetFileName);
            return $"Found {total} files, including {string.Join(", ", names)}.";
        }
        catch { return "Search complete."; }
    }

    private static string FormatLocalSearchResult(object? payload)
    {
        if (payload?.GetType().GetProperty("files")?.GetValue(payload) is not System.Collections.IEnumerable files ||
            payload.GetType().GetProperty("memoryHits")?.GetValue(payload) is not System.Collections.IEnumerable memories)
            return "Local search results are unavailable.";

        var names = files.Cast<object>().Select(file => GetProp(file, "name")).OfType<string>().ToArray();
        var memoryCount = memories.Cast<object>().Count();
        if (names.Length == 0 && memoryCount == 0)
            return "No local matches found.";

        var matches = new List<string>();
        if (names.Length > 0)
        {
            var fileList = string.Join(", ", names.Take(5));
            matches.Add(names.Length > 5 ? $"{names.Length} files, including {fileList}" : fileList);
        }
        if (memoryCount > 0)
            matches.Add(memoryCount == 1 ? "1 saved memory" : $"{memoryCount} saved memories");

        return $"Found {string.Join(" and ", matches)}.";
    }

    private static string FormatConfigValue(object? payload)
    {
        var key = GetProp(payload, "key");
        return GetProp(payload, "found") switch
        {
            "True" when GetProp(payload, "value") is { } value => $"{key} is set to {value}.",
            "False" => $"No configuration value is set for {key}.",
            _ => "The configuration value is unavailable."
        };
    }

    private static string FormatCpuInfoResult(object? payload)
    {
        if (payload == null) return "CPU info not available.";
        try
        {
            var t   = payload.GetType();
            var cpu = t.GetProperty("cpuUsagePercent")?.GetValue(payload);
            if (cpu == null) return "CPU info not available.";
            return $"CPU usage: {Math.Round(Convert.ToDouble(cpu), 1)}%";
        }
        catch { return "(response error: cpu info)"; }
    }

    /// <summary>
    /// Handlers often return anonymous types, which are internal to their assembly, so
    /// `dynamic` member access on them from here throws RuntimeBinderException (and the
    /// formatter silently fell back to a generic reply). Copies anonymous objects,
    /// recursively, into ExpandoObjects; public types are returned unchanged.
    /// </summary>
    private static object AsDynamic(object value)
    {
        var type = value.GetType();
        if (type.Name.Contains("AnonymousType", StringComparison.Ordinal))
        {
            IDictionary<string, object?> expando = new System.Dynamic.ExpandoObject();
            foreach (var p in type.GetProperties())
            {
                var v = p.GetValue(value);
                expando[p.Name] = v is null ? null : AsDynamic(v);
            }
            return expando;
        }
        if (value is not string && value is System.Collections.IEnumerable items &&
            ((type.IsGenericType && type.GetGenericArguments()[0].Name.Contains("AnonymousType", StringComparison.Ordinal)) ||
             (type.IsArray && type.GetElementType()!.Name.Contains("AnonymousType", StringComparison.Ordinal))))
        {
            return items.Cast<object>().Select(AsDynamic).ToList();
        }
        return value;
    }

    private static string FormatFileInfoResult(object? payload)
    {
        if (GetProp(payload, "path") is not { } path ||
            payload?.GetType().GetProperty("modifiedUtc")?.GetValue(payload) is not DateTime modified)
            return "File info retrieved.";

        var name = System.IO.Path.GetFileName(path);
        var localModified = modified.ToLocalTime();
        if (GetProp(payload, "type") == "directory")
            return $"Directory: {name}, Modified: {localModified:yyyy-MM-dd HH:mm}";
        if (long.TryParse(GetProp(payload, "size"), out var bytes))
            return $"File: {name}, Size: {bytes} bytes, Modified: {localModified:yyyy-MM-dd HH:mm}";
        return $"File: {name}, Modified: {localModified:yyyy-MM-dd HH:mm}";
    }

    private static string FormatMemoryInfoResult(object? payload)
    {
        if (payload == null) return "Memory info not available.";
        try
        {
            var t       = payload.GetType();
            var usedMb  = Convert.ToDouble(t.GetProperty("ramUsedMb")?.GetValue(payload)  ?? throw new InvalidOperationException("ramUsedMb missing"));
            var totalMb = Convert.ToDouble(t.GetProperty("ramTotalMb")?.GetValue(payload) ?? throw new InvalidOperationException("ramTotalMb missing"));
            var usedGb  = Math.Round(usedMb  / 1024.0, 1);
            var totalGb = Math.Round(totalMb / 1024.0, 1);
            var freeGb  = Math.Round((totalMb - usedMb) / 1024.0, 1);
            var pct     = totalMb > 0 ? Math.Round(100.0 * usedMb / totalMb, 1) : 0.0;
            return $"RAM: {usedGb} GB used of {totalGb} GB ({pct}%), {freeGb} GB free";
        }
        catch { return "(response error: memory info)"; }
    }
    private static string FormatRecallMemoryResult(object? payload)
    {
        if (payload?.GetType().GetProperty("items")?.GetValue(payload) is not System.Collections.IEnumerable items)
            return "I couldn't read your saved memories.";
        bool partial = GetProp(payload, "isPartial") == "True";
        var topic = GetProp(payload, "query");
        // The query can keep the question's own "about".
        if (topic?.StartsWith("about ", StringComparison.OrdinalIgnoreCase) == true) topic = topic[6..];
        var facts = items.Cast<object>().Select(item => GetProp(item, "Content")?.Trim())
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!.StartsWith("my ", StringComparison.OrdinalIgnoreCase)
                ? "Your " + text[3..] : text)
            .Select(text => text.TrimEnd('.')).Distinct(StringComparer.Ordinal).ToList();
        if (facts.Count == 0)
            return partial ? "I couldn't finish checking your memories."
                : GetProp(payload, "expired") == "True" ? "The saved memory about that has expired."
                : string.IsNullOrWhiteSpace(topic) ? "You have no saved facts."
                : $"I don't remember you telling me about {topic.TrimEnd('.', '?')}.";
        var reply = string.Join(". ", facts) + ".";
        if (partial) return reply + " I couldn't finish checking the other memories.";
        return facts.Count > 1 && !string.IsNullOrWhiteSpace(topic)
            ? reply + " Which one did you mean?" : reply;
    }

    private static string FormatListRemindersResult(object? payload)
    {
        try
        {
            if (payload == null)
                return "You have no reminders set.";

            var payloadType = payload.GetType();
            var remindersProp = payloadType.GetProperty("reminders");
            var countProp = payloadType.GetProperty("count");
            var messageProp = payloadType.GetProperty("message");

            // If there's a pre-formatted message, use it
            if (messageProp != null)
            {
                var message = messageProp.GetValue(payload)?.ToString();
                if (!string.IsNullOrWhiteSpace(message))
                    return message;
            }

            // Try to extract reminders array
            if (remindersProp != null)
            {
                var reminders = remindersProp.GetValue(payload);
                if (reminders is System.Collections.IEnumerable enumerable)
                {
                    var list = enumerable.Cast<object>().ToList();
                    if (list.Count == 0)
                        return "You have no reminders set.";

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"Here are your {list.Count} reminder(s):");
                    sb.AppendLine();

                    foreach (var item in list)
                    {
                        try
                        {
                            var itemType = item.GetType();
                            var idProp = itemType.GetProperty("id");
                            var messageItemProp = itemType.GetProperty("message");
                            var nextFireTimeProp = itemType.GetProperty("nextFireTime");
                            var isRecurringProp = itemType.GetProperty("isRecurring");
                            var recurrenceProp = itemType.GetProperty("recurrence");
                            var isEnabledProp = itemType.GetProperty("isEnabled");

                            var id = idProp?.GetValue(item)?.ToString() ?? "unknown";
                            var messageText = messageItemProp?.GetValue(item)?.ToString() ?? "(no message)";
                            var nextFireTime = nextFireTimeProp?.GetValue(item)?.ToString() ?? "";
                            var isRecurring = isRecurringProp?.GetValue(item) as bool? ?? false;
                            var recurrence = recurrenceProp?.GetValue(item)?.ToString() ?? "";
                            var isEnabled = isEnabledProp?.GetValue(item) as bool? ?? true;

                            var status = isEnabled ? "active" : "inactive";
                            var timeInfo = isRecurring
                                ? $" (recurring: {recurrence})"
                                : $" (fires: {nextFireTime})";

                            sb.AppendLine($"• [{id}] {messageText} — {status}{timeInfo}");
                        }
                        catch
                        {
                            // Skip malformed items
                        }
                    }

                    return sb.ToString().TrimEnd();
                }
            }

            // Fallback: use dynamic
            dynamic d = AsDynamic(payload!);
            var dynamicReminders = d.reminders as System.Collections.IEnumerable;
            var dynamicCount = d.count as int? ?? 0;

            if (dynamicReminders != null)
            {
                if (dynamicCount == 0)
                    return "You have no reminders set.";
                return $"I found {dynamicCount} reminder(s).";
            }

            return "Reminders retrieved.";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FormatListReminders Error] {ex.Message}");
            return "I had trouble retrieving reminders. Please try again.";
        }
    }

    private static string FormatModifyReminderResult(CapabilityResult result)
    {
        if (result.Outcome == CapabilityResultOutcome.Success)
            return ExtractTextPayload(result.OutputPayload) ?? "Reminder updated.";
        if (result.Outcome == CapabilityResultOutcome.Failure)
            return result.FailureMessage ?? "Could not update the reminder. The time may be invalid or the reminder not found.";
        return "Reminder update was inconclusive. Please try again.";
    }

    private static string FormatCancelScheduleResult(CapabilityResult result)
    {
        if (result.Outcome == CapabilityResultOutcome.Success)
            return ExtractTextPayload(result.OutputPayload) ?? "Reminder cancelled.";
        if (result.Outcome == CapabilityResultOutcome.Failure)
            return result.FailureMessage ?? "Could not cancel the reminder. It may not exist or already be cancelled.";
        return "Reminder cancellation was inconclusive. Please try again.";
    }

    private static string FormatSnoozeReminderResult(CapabilityResult result)
    {
        if (result.Outcome == CapabilityResultOutcome.Success)
            return ExtractTextPayload(result.OutputPayload) ?? "Reminder snoozed.";
        if (result.Outcome == CapabilityResultOutcome.Failure)
            return result.FailureMessage ?? "Could not snooze the reminder.";
        return "Reminder snooze was inconclusive. Please try again.";
    }

    private static string FormatGetReminderResult(CapabilityResult result)
    {
        // The reminder handlers word their own replies ("Your reminder to call mom is set for today at 5:00 PM, sir.").
        if (result.Outcome == CapabilityResultOutcome.Success)
            return ExtractTextPayload(result.OutputPayload) ?? "Here's that reminder.";
        if (result.Outcome == CapabilityResultOutcome.Failure)
            return result.FailureMessage ?? "I couldn't find that reminder.";
        return "Could not retrieve reminder details.";
    }

    private static string FormatDiskInfoResult(object? payload)
    {
        if (payload == null) return "Disk info not available.";
        try
        {
            var drives = ReadMember(payload, "drives") as System.Collections.IEnumerable;
            if (drives == null) return "No drives found.";
            var metric = ReadMember(payload, "requestedMetric")?.ToString()?.ToLowerInvariant();
            var lines = new System.Collections.Generic.List<string>();
            foreach (var drive in drives)
            {
                if (drive is null) continue;
                var name    = ReadMember(drive, "Name")?.ToString() ?? "?";
                var totalGb = Math.Round(Convert.ToDouble(ReadMember(drive, "TotalGb") ?? 0), 1);
                var freeGb  = Math.Round(Convert.ToDouble(ReadMember(drive, "FreeGb") ?? 0), 1);
                var usedPct = Math.Round(Convert.ToDouble(ReadMember(drive, "UsedPercent") ?? 0), 1);
                var usedRaw = ReadMember(drive, "UsedGb");
                var usedGb  = usedRaw is null
                    ? Math.Round(Math.Max(0, totalGb - freeGb), 1)
                    : Math.Round(Convert.ToDouble(usedRaw), 1);
                lines.Add(metric switch
                {
                    "used"       => $"{name} {usedGb} GB used of {totalGb} GB ({usedPct}% used)",
                    "free"       => $"{name} {freeGb} GB free of {totalGb} GB ({usedPct}% used)",
                    "total"      => $"{name} {totalGb} GB total capacity ({freeGb} GB free, {usedPct}% used)",
                    "percentage" => $"{name} {usedPct}% used ({freeGb} GB free of {totalGb} GB)",
                    _            => $"{name} {freeGb} GB free of {totalGb} GB ({usedPct}% used)"
                });
            }
            var missing = ReadStringList(payload, "missingDrives");
            var excluded = ReadStringList(payload, "excludedDrives");
            if (lines.Count == 0)
            {
                if (missing.Count > 0) return MissingDrivesMessage(missing);
                if (excluded.Count > 0)
                    return $"No drives remain after excluding {string.Join(", ", excluded.Select(JARVIS.Contracts.Capabilities.DriveLabel.Display))}.";
                return "No drives found.";
            }
            var text = string.Join(", ", lines);
            if (missing.Count > 0) text += ". " + MissingDrivesMessage(missing);
            return text;
        }
        catch { return "(response error: disk info)"; }
    }

    private static string MissingDrivesMessage(System.Collections.Generic.IReadOnlyList<string> missing)
    {
        var displays = missing.Select(JARVIS.Contracts.Capabilities.DriveLabel.Display).ToArray();
        return displays.Length == 1
            ? $"Drive {displays[0]} is not available on this system."
            : $"Drives {string.Join(", ", displays)} are not available on this system.";
    }

    private static object? ReadMember(object? instance, string name)
    {
        if (instance is null) return null;
        if (instance is System.Collections.IDictionary dictionary)
        {
            foreach (System.Collections.DictionaryEntry entry in dictionary)
                if (string.Equals(entry.Key?.ToString(), name, StringComparison.OrdinalIgnoreCase))
                    return entry.Value;
            return null;
        }
        var property = instance.GetType().GetProperty(name,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
        return property?.GetValue(instance);
    }

    private static System.Collections.Generic.List<string> ReadStringList(object payload, string name) =>
        ReadMember(payload, name) is System.Collections.IEnumerable items and not string
            ? items.Cast<object?>().Select(item => item?.ToString())
                .Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text!).ToList()
            : [];
    private static string FormatBatteryInfoResult(object? payload)
    {
        try
        {
            dynamic d = AsDynamic(payload!);
            if (!d.IsPresent)
                return "No battery detected (desktop system or battery not present).";
            
            // F37: plugged in but not charging (e.g. full) is not "discharging", and an unknown
            // level (-1) must not be read out as a percentage.
            string status = d.IsCharging ? "charging" : d.IsOnAcPower ? "plugged in, not charging" : "on battery";
            int percent = d.ChargePercent;
            return percent < 0
                ? $"Battery level unknown ({status})."
                : $"Battery: {percent}% ({status})";
        }
        catch { return "Battery info retrieved."; }
    }

    private static string FormatListProcessesResult(object? payload)
    {
        if (payload == null) return "Process list not available.";
        try
        {
            var outerT    = payload.GetType();
            var processes = outerT.GetProperty("processes")?.GetValue(payload) as System.Collections.IEnumerable;
            if (processes == null) return "No processes found.";
            var list = new System.Collections.Generic.List<object>();
            foreach (var p in processes) list.Add(p);
            if (list.Count == 0) return "No processes found.";
            var top   = list[0];
            var tt    = top.GetType();
            var pName = tt.GetProperty("Name")?.GetValue(top)?.ToString() ?? "?";
            var memMb = Math.Round(Convert.ToDouble(tt.GetProperty("MemoryMb")?.GetValue(top) ?? 0), 1);
            // "which processes use the most memory" asks for a few: name each of them.
            if (list.Count is > 1 and <= 10)
                return "Using the most memory: " + string.Join(", ", list.Select(p =>
                    $"{p.GetType().GetProperty("Name")?.GetValue(p)} ({Math.Round(Convert.ToDouble(p.GetType().GetProperty("MemoryMb")?.GetValue(p) ?? 0), 1)} MB)")) + ".";
            return $"Found {list.Count} processes. Top by memory: {pName} ({memMb} MB)";
        }
        catch { return "(response error: process list)"; }
    }
    private static string FormatNetworkInfoResult(object? payload)
    {
        if (payload == null) return "Network info not available.";
        try
        {
            var outerT   = payload.GetType();
            var adapters = outerT.GetProperty("adapters")?.GetValue(payload) as System.Collections.IEnumerable;
            if (adapters == null) return "No network adapters found.";
            // Materialise once so we can short-circuit on empty and iterate later
            var allAdapters = new System.Collections.Generic.List<object>();
            foreach (var x in adapters) allAdapters.Add(x);
            if (allAdapters.Count == 0) return "No network adapters found.";

            // Classify each adapter: physical, virtual (Hyper-V/WSL/Wi-Fi Direct/WAN),
            // tunnel/VPN, or unknown.  Classification is based on the Type string
            // (NetworkInterfaceType.ToString()) and Description stored by the handler.
            var physical   = new System.Collections.Generic.List<string>();
            var physical_up = 0;
            var virtual_up  = 0;
            var virtual_tot = 0;
            var tunnel_tot  = 0;

            foreach (var a in allAdapters)
            {
                var at   = a.GetType();
                var name = at.GetProperty("Name")?.GetValue(a)?.ToString()        ?? "?";
                var desc = at.GetProperty("Description")?.GetValue(a)?.ToString() ?? "";
                var type = at.GetProperty("Type")?.GetValue(a)?.ToString()        ?? "";
                var stat = at.GetProperty("Status")?.GetValue(a)?.ToString()      ?? "";
                var ips  = at.GetProperty("IpAddresses")?.GetValue(a) as System.Collections.Generic.List<string>;

                // Tunnel / VPN types — never user-facing connections
                if (type == "Tunnel" || type == "Ppp" || type == "Slip" ||
                    desc.IndexOf("VPN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("TAP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("TUN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("WireGuard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("OpenVPN", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    tunnel_tot++;
                    continue;
                }

                // Virtual adapter detection via description keywords.
                // Covers: Hyper-V/WSL/Wi-Fi Direct/WAN Miniport stubs (existing),
                // NDIS lightweight filter adapters (WFP/QoS/802.3 Filter),
                // and Bluetooth PAN (reports as Ethernet type in .NET).
                bool isVirtual =
                    desc.IndexOf("Virtual",    StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Hyper-V",    StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("WSL",        StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Wi-Fi Direct",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Miniport",   StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Kernel Debug", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Filter",     StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Scheduler",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Multiplexor",StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Bluetooth",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase);

                if (isVirtual)
                {
                    virtual_tot++;
                    if (stat == "Up") virtual_up++;
                    continue;
                }

                // Physical / user-facing adapter
                var ipList = ips != null && ips.Count > 0
                    ? string.Join(", ", ips
                        .Where(ip => !ip.StartsWith("169.254") && !ip.StartsWith("fe80"))
                        .Take(2))
                    : "";
                if (string.IsNullOrEmpty(ipList) && ips != null && ips.Count > 0)
                    ipList = ips.Take(2).First(); // fall back to link-local if nothing else

                var label = stat == "Up"
                    ? (string.IsNullOrEmpty(ipList) ? $"{name} (connected, no IP)" : $"{name}: {ipList}")
                    : $"{name} (disconnected)";
                physical.Add(label);
                if (stat == "Up") physical_up++;
            }

            if (physical.Count == 0 && virtual_up == 0 && tunnel_tot == 0)
                return "No physical network adapters found.";

            var sb = new System.Text.StringBuilder();
            if (physical.Count > 0)
            {
                sb.Append(string.Join("; ", physical));
            }
            else
            {
                sb.Append("No physical adapters detected");
            }
            if (virtual_tot > 0)
                sb.Append($" (+{virtual_tot} virtual)");
            if (tunnel_tot > 0)
                sb.Append($" (+{tunnel_tot} tunnel/VPN)");
            return sb.ToString();
        }
        catch { return "(response error: network info)"; }
    }
    private static string FormatInternetConnectionResult(object? payload)
    {
        if (payload == null) return "Connection status not available.";
        try
        {
            var t          = payload.GetType();
            var connected  = Convert.ToBoolean(t.GetProperty("connected")?.GetValue(payload)  ?? false);
            var host       = t.GetProperty("testedHost")?.GetValue(payload)?.ToString()       ?? "unknown";
            var latencyMs  = Convert.ToInt64(t.GetProperty("latencyMs")?.GetValue(payload)    ?? -1L);
            var method     = t.GetProperty("method")?.GetValue(payload)?.ToString()           ?? "";
            if (connected)
            {
                var latencyStr = latencyMs >= 0 ? $", {latencyMs}ms" : "";
                var methodStr  = !string.IsNullOrEmpty(method) ? $" via {method}" : "";
                return $"Connected{methodStr} to {host}{latencyStr}.";
            }
            return $"Not connected (tested {host}).";
        }
        catch { return "(response error: internet connection)"; }
    }
}



