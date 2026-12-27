using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using JARVIS.CapabilityPlatform;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.OrchestrationKernel;
using JARVIS.ResultIntelligence;
using JARVIS.ResultIntelligence.Context;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.Understanding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Offline/simulated-provider harness for Batch 7F-6. It wires the real production
/// understanding, planning, validation, authorization, dispatch and verification
/// components with REAL capability handlers (file/system operations in a disposable
/// fixture folder under the user profile) and a scripted online-provider boundary
/// (IGenerate / IProposePlan). No network or credential is used.
/// </summary>
internal sealed class Batch7F6Harness : IDisposable
{
    public sealed record SimulatedUsage(int Call, long InputTokens, long OutputTokens, long TotalTokens);

    public sealed class SimulatedProvider : IGenerate
    {
        public Queue<string> IntentResponses { get; } = new();
        public Queue<string> ConversationResponses { get; } = new();
        public Queue<string> ReasoningResponses { get; } = new();
        public Queue<AIGatewayError> Errors { get; } = new();
        public int IntentCallCount { get; private set; }
        public int ConversationCallCount { get; private set; }
        public int ReasoningCallCount { get; private set; }
        public string? LastPrompt { get; private set; }
        public List<GenerationRequest> Requests { get; } = new();
        public List<SimulatedUsage> Usage { get; } = new();

        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (request.Modality == GenerationModality.FreeText && request.IsInternalTask)
            {
                var promptText = string.Join("\n", request.Context.Items.Select(i => i.Content ?? ""));
                if (promptText.Contains("<grounded_data>", StringComparison.Ordinal))
                {
                    ReasoningCallCount++;
                    LastPrompt = promptText;
                    if (Errors.Count > 0)
                    {
                        var reasoningError = Errors.Dequeue();
                        yield return new GenerationFragment
                        {
                            Kind = GenerationFragmentKind.FinalResult,
                            FinalResult = new GenerationResult
                            {
                                FullText = string.Empty,
                                ProviderUsed = "simulated",
                                TotalTokensConsumed = 0,
                                Error = reasoningError
                            }
                        };
                        yield break;
                    }
                    var assessment = ReasoningResponses.Count > 0
                        ? ReasoningResponses.Dequeue()
                        : "Simulated provider reply.";
                    var assessmentInput = Math.Max(1, promptText.Length / 4);
                    var assessmentOutput = Math.Max(1, assessment.Length / 4);
                    Usage.Add(new SimulatedUsage(ReasoningCallCount, assessmentInput, assessmentOutput, assessmentInput + assessmentOutput));
                    yield return new GenerationFragment { Kind = GenerationFragmentKind.TextChunk, TextChunk = assessment };
                    yield return new GenerationFragment
                    {
                        Kind = GenerationFragmentKind.FinalResult,
                        FinalResult = new GenerationResult
                        {
                            FullText = assessment,
                            ProviderUsed = "simulated",
                            TotalTokensConsumed = (int)(assessmentInput + assessmentOutput)
                        }
                    };
                    yield break;
                }
                IntentCallCount++;
                var prompt = string.Join("\n", request.Context.Items.Select(i => i.Content ?? ""));
                LastPrompt = prompt;
                if (Errors.Count > 0)
                {
                    var error = Errors.Dequeue();
                    yield return new GenerationFragment
                    {
                        Kind = GenerationFragmentKind.FinalResult,
                        FinalResult = new GenerationResult
                        {
                            FullText = string.Empty,
                            ProviderUsed = "simulated",
                            TotalTokensConsumed = 0,
                            Error = error
                        }
                    };
                    yield break;
                }
                var json = IntentResponses.Count > 0
                    ? IntentResponses.Dequeue()
                    : """{"intent":null,"confidence":0.9,"args":{}}""";
                var inputTokens = Math.Max(1, prompt.Length / 4);
                var outputTokens = Math.Max(1, json.Length / 4);
                Usage.Add(new SimulatedUsage(IntentCallCount, inputTokens, outputTokens, inputTokens + outputTokens));
                yield return new GenerationFragment { Kind = GenerationFragmentKind.TextChunk, TextChunk = json };
                yield return new GenerationFragment
                {
                    Kind = GenerationFragmentKind.FinalResult,
                    FinalResult = new GenerationResult
                    {
                        FullText = json,
                        ProviderUsed = "simulated",
                        TotalTokensConsumed = (int)(inputTokens + outputTokens)
                    }
                };
                yield break;
            }

            ConversationCallCount++;
            await Task.CompletedTask;
            var reply = ConversationResponses.Count > 0
                ? ConversationResponses.Dequeue()
                : "Simulated provider reply.";
            var conversationInput = Math.Max(1, request.Context.Items.Sum(i => i.Content?.Length ?? 0) / 4);
            var conversationOutput = Math.Max(1, reply.Length / 4);
            Usage.Add(new SimulatedUsage(
                IntentCallCount + ConversationCallCount,
                conversationInput,
                conversationOutput,
                conversationInput + conversationOutput));
            yield return new GenerationFragment { Kind = GenerationFragmentKind.TextChunk, TextChunk = reply };
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                {
                    FullText = reply,
                    ProviderUsed = "simulated",
                    TotalTokensConsumed = conversationInput + (int)conversationOutput
                }
            };
        }
    }

    public sealed class ScriptedProposePlan : IProposePlan
    {
        public ActionPlan? PlanToReturn { get; set; }
        public Queue<ActionPlan> Plans { get; } = new();
        public bool Fail { get; set; }
        public string? FailureReason { get; set; }
        public int CallCount { get; private set; }
        public IReadOnlyList<CapabilityMetadataSummary>? LastCapabilities { get; private set; }
        public ActionPlan? LastPlan { get; private set; }
        public long LastPlanningMs { get; private set; }

        public Task<PlanProposalResult> ProposePlanAsync(
            ContextPackage context,
            IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
            ActionPlanConstraints constraints,
            ActionPlan? nonAuthoritativeDraftSeed,
            CancellationToken ct = default)
        {
            CallCount++;
            LastCapabilities = availableCapabilities;
            var sw = Stopwatch.StartNew();
            ActionPlan? plan = Plans.Count > 0 ? Plans.Dequeue() : PlanToReturn;
            sw.Stop();
            LastPlanningMs = sw.ElapsedMilliseconds;
            if (plan is not null)
            {
                LastPlan = plan;
                return Task.FromResult(new PlanProposalResult { Plan = plan });
            }
            return Task.FromResult(new PlanProposalResult
            {
                Failed = true,
                FailureReason = FailureReason ?? "Simulated planner has no plan."
            });
        }
    }

    public sealed class RecordingEventBus : IEventBus
    {
        public List<JarvisEventBase> Published { get; } = new();
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase => Published.Add(evt);
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new Dummy();
        private sealed class Dummy : IDisposable { public void Dispose() { } }
    }

    private sealed class TestTokenValidator : ITokenValidator
    {
        public string? Validate(AuthorizationToken token, CapabilityId expectedCapabilityId, object arguments) => null;
    }

    private sealed class InMemoryPlanPersistence : IPlanPersistence
    {
        private readonly Dictionary<string, ExecutionPlan> _plans = new();
        private readonly Dictionary<string, List<StepExecutionResult>> _steps = new();
        public Task SaveAsync(ExecutionPlan plan, PlanExecutionState state, CancellationToken ct = default)
        {
            _plans[plan.PlanId] = plan;
            return Task.CompletedTask;
        }
        public Task SaveStepResultAsync(string planId, StepExecutionResult result, CancellationToken ct = default)
        {
            if (!_steps.TryGetValue(planId, out var list)) _steps[planId] = list = new();
            list.Add(result);
            return Task.CompletedTask;
        }
        public Task<ExecutionPlan?> LoadAsync(string planId, CancellationToken ct = default) =>
            Task.FromResult(_plans.GetValueOrDefault(planId));
        public Task<IReadOnlyList<StepExecutionResult>> LoadStepResultsAsync(string planId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StepExecutionResult>>(_steps.GetValueOrDefault(planId) ?? []);
    }

    public sealed record TurnObservation(
        ClassificationResult Classification,
        TurnOutcome? Outcome,
        IReadOnlyList<TurnState> States,
        IReadOnlyList<CapabilityInvoked> Invocations,
        IReadOnlyList<CapabilityCompleted> Completions,
        int ProviderCalls,
        int PlanCalls,
        long ClassificationLatencyMs,
        long PlanningLatencyMs,
        long TotalLatencyMs,
        long SimulatedTokens,
        IReadOnlyList<SimulatedUsage> UsageDetails,
        string? LastPrompt);

    public sealed record HarnessServices(
        TurnOrchestrator Orchestrator,
        RequestClassifier Classifier,
        ICapabilityRegistry Registry,
        CapabilityHandlerResolver Resolver,
        ScriptedPolicy Policy,
        ScriptedPromptSurface PromptSurface,
        SimulatedProvider Provider,
        ScriptedProposePlan Planner,
        RecordingEventBus Bus,
        ICapabilityAvailability Availability,
        ServiceProvider Services) : IDisposable
    {
        public void Dispose() => Services.Dispose();
    }

    public static HarnessServices Build(bool browserEnabled = true)
    {
        var provider = new SimulatedProvider();
        var planner = new ScriptedProposePlan();
        var bus = new RecordingEventBus();
        var policy = new ScriptedPolicy();
        var promptSurface = new ScriptedPromptSurface { Result = PermissionGrantScope.AllowOnce };
        var resolver = new CapabilityHandlerResolver();
        var availability = new BrowserBridgeCapabilityAvailability(browserEnabled);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCapabilityPlatform();
        services.AddSingleton<CapabilityHandlerResolver>(resolver);
        services.AddSingleton<ICapabilityHandlerResolver>(resolver);
        services.AddSingleton<ICapabilityAvailability>(availability);
        services.AddSingleton<IAuthorizeExecution>(policy);
        services.AddSingleton<ITokenValidator, TestTokenValidator>();
        services.AddSingleton<IEventBus>(bus);
        services.AddSingleton<IJarvisLogger, NoopLogger>();
        services.AddSingleton<IAssembleContext, FakeContextAssembler>();
        services.AddSingleton<IGenerate>(provider);
        services.AddSingleton<IProposePlan>(planner);
        services.AddSingleton<IPlanProposalDraft, NoopPlannerDraft>();
        services.AddSingleton<IPermissionPromptSurface>(promptSurface);
        services.AddSingleton<IActionPlanValidation, ActionPlanValidator>();
        services.AddSingleton<IExecutionPlanValidator>(sp => new ExecutionPlanValidator(
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IActionPlanValidation>(),
            NullLogger<ExecutionPlanValidator>.Instance,
            resolver));
        services.AddSingleton<IPlanPersistence, InMemoryPlanPersistence>();
        services.AddSingleton<IVerificationEngine, DefaultVerificationEngine>();
        services.AddSingleton<IAuthorizationGate>(sp => new DefaultAuthorizationGate(
            NullLogger<DefaultAuthorizationGate>.Instance,
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IAuthorizeExecution>()));
        services.AddSingleton<ITaskPlanner, AiTaskPlanner>();
        services.AddSingleton<ITaskOrchestrator>(sp => new LocalTaskOrchestrator(
            sp.GetRequiredService<IInvokeCapability>(),
            sp.GetRequiredService<IExecutionPlanValidator>(),
            sp.GetRequiredService<IAuthorizationGate>(),
            sp.GetRequiredService<IAuthorizeExecution>(),
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IPlanPersistence>(),
            sp.GetRequiredService<IVerificationEngine>(),
            NullLogger<LocalTaskOrchestrator>.Instance));
        services.AddSingleton<EntityContextStack>(new EntityContextStack(capacity: 16));
        services.AddSingleton<IEntityContextTracker>(sp => new EntityContextTracker(
            sp.GetRequiredService<EntityContextStack>(),
            NullLogger<EntityContextTracker>.Instance));
        services.AddSingleton<RequestClassifier>(sp => new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: new AIIntentClassifier(
                sp.GetRequiredService<IGenerate>(),
                sp.GetRequiredService<ICapabilityRegistry>(),
                NullLogger<AIIntentClassifier>.Instance,
                resolver,
                sp.GetRequiredService<ICapabilityAvailability>()),
            entityContext: sp.GetRequiredService<IEntityContextTracker>(),
            pronounResolver: new PronounResolver(NullLogger<PronounResolver>.Instance)));
        services.AddSingleton<IRequestClassifier>(sp => sp.GetRequiredService<RequestClassifier>());
        services.AddSingleton<ResultReasoningOptions>(_ => new ResultReasoningOptions());
        services.AddSingleton(sp => new RecentResultStore(sp.GetRequiredService<ResultReasoningOptions>()));
        services.AddSingleton(sp => new ResultReasoner(
            sp.GetRequiredService<IGenerate>(),
            sp.GetRequiredService<ResultReasoningOptions>(),
            sp.GetRequiredService<RecentResultStore>(),
            time: null,
            policy: null,
            logger: NullLogger<ResultReasoner>.Instance));
        services.AddSingleton<IOrchestrateTurn>(sp => new TurnOrchestrator(
            sp.GetRequiredService<IRequestClassifier>(),
            sp.GetRequiredService<IPlanProposalDraft>(),
            sp.GetRequiredService<IActionPlanValidation>(),
            sp.GetRequiredService<IAuthorizeExecution>(),
            sp.GetRequiredService<IInvokeCapability>(),
            sp.GetRequiredService<IAssembleContext>(),
            sp.GetRequiredService<IGenerate>(),
            sp.GetRequiredService<IProposePlan>(),
            sp.GetRequiredService<IJarvisLogger>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<IPermissionPromptSurface>(),
            sp.GetRequiredService<ICapabilityRegistry>(),
            NullLogger<TurnOrchestrator>.Instance,
            sp.GetRequiredService<IEntityContextTracker>(),
            fallbackService: null,
            analytics: null,
            aiDecomposer: null,
            compoundCompiler: null,
            taskPlanner: sp.GetRequiredService<ITaskPlanner>(),
            executionPlanValidator: sp.GetRequiredService<IExecutionPlanValidator>(),
            taskOrchestrator: sp.GetRequiredService<ITaskOrchestrator>(),
            authorizationGate: sp.GetRequiredService<IAuthorizationGate>(),
            planPersistence: sp.GetRequiredService<IPlanPersistence>(),
            verificationEngine: sp.GetRequiredService<IVerificationEngine>(),
            argumentSchemas: resolver,
            approvalDetails: null,
            capabilityAvailability: sp.GetRequiredService<ICapabilityAvailability>(),
            resultReasoner: sp.GetRequiredService<ResultReasoner>()));

        var serviceProvider = services.BuildServiceProvider();
        var registry = serviceProvider.GetRequiredService<ICapabilityRegistry>();

        var handlers = new (CapabilityId Id, ICapabilityHandler Handler, CapabilityMetadata Meta)[]
        {
            (CapabilityId.SearchFiles, new SearchFilesHandler(NullLogger<SearchFilesHandler>.Instance), SearchFilesHandler.Metadata),
            (CapabilityId.ReadFileContent, new ReadFileContentHandler(NullLogger<ReadFileContentHandler>.Instance), ReadFileContentHandler.Metadata),
            (CapabilityId.MoveFile, new MoveFileHandler(NullLogger<MoveFileHandler>.Instance), MoveFileHandler.Metadata),
            (CapabilityId.CreateFolder, new CreateFolderHandler(NullLogger<CreateFolderHandler>.Instance), CreateFolderHandler.Metadata),
            (CapabilityId.GetFileInfo, new GetFileInfoHandler(NullLogger<GetFileInfoHandler>.Instance), GetFileInfoHandler.Metadata),
            (CapabilityId.CreateFile, new CreateFileHandler(NullLogger<CreateFileHandler>.Instance), CreateFileHandler.Metadata),
            (CapabilityId.RenameFile, new RenameFileHandler(NullLogger<RenameFileHandler>.Instance), RenameFileHandler.Metadata),
            (CapabilityId.CopyFile, new CopyFileHandler(NullLogger<CopyFileHandler>.Instance), CopyFileHandler.Metadata),
            (CapabilityId.GetCpuInfo, new GetCpuInfoHandler(NullLogger<GetCpuInfoHandler>.Instance), GetCpuInfoHandler.Metadata),
            (CapabilityId.GetMemoryInfo, new GetMemoryInfoHandler(NullLogger<GetMemoryInfoHandler>.Instance), GetMemoryInfoHandler.Metadata),
            (CapabilityId.GetDiskInfo, new GetDiskInfoHandler(NullLogger<GetDiskInfoHandler>.Instance), GetDiskInfoHandler.Metadata),
            (CapabilityId.GetBatteryInfo, new GetBatteryInfoHandler(NullLogger<GetBatteryInfoHandler>.Instance), GetBatteryInfoHandler.Metadata),
            (CapabilityId.ListProcesses, new ListProcessesHandler(NullLogger<ListProcessesHandler>.Instance), ListProcessesHandler.Metadata),
            (CapabilityId.GetCurrentTime, new GetCurrentTimeHandler(NullLogger<GetCurrentTimeHandler>.Instance), GetCurrentTimeHandler.Metadata),
            (CapabilityId.GetSystemHealthReport, new GetSystemHealthReportHandler(NullLogger<GetSystemHealthReportHandler>.Instance), GetSystemHealthReportHandler.Metadata),
        };
        foreach (var (id, handler, meta) in handlers)
        {
            resolver.Register(id, handler);
            registry.Register(meta);
        }
        registry.Register(NavigateBrowserHandler.Metadata);
        registry.Register(ExtractPageContentHandler.Metadata);
        registry.Register(FillWebFormHandler.Metadata);
        registry.Register(SubmitWebFormHandler.Metadata);

        return new HarnessServices(
            serviceProvider.GetRequiredService<IOrchestrateTurn>() as TurnOrchestrator
                ?? throw new InvalidOperationException("production orchestrator missing"),
            serviceProvider.GetRequiredService<RequestClassifier>(),
            registry,
            resolver,
            policy,
            promptSurface,
            provider,
            planner,
            bus,
            availability,
            serviceProvider);
    }

    public static async Task<TurnObservation> RunTurnAsync(
        HarnessServices h,
        string text,
        Guid? sessionId = null,
        bool attended = true,
        CancellationToken ct = default)
    {
        sessionId ??= Guid.NewGuid();
        var corr = CorrelationId.New();
        var planningBudget = new TaskPlanningBudget(TimeSpan.FromSeconds(30), maxRequests: 4);
        var sessionRef = new SessionContextReference(sessionId.Value, corr) { PlanningBudget = planningBudget };

        var providerBefore = h.Provider.IntentCallCount;
        var conversationBefore = h.Provider.ConversationCallCount;
        var reasoningBefore = h.Provider.ReasoningCallCount;
        var planBefore = h.Planner.CallCount;
        var eventBefore = h.Bus.Published.Count;
        var usageBefore = h.Provider.Usage.Count;

        var total = Stopwatch.StartNew();
        var turnBudget = new AiTurnBudget();
        using var budgetScope = turnBudget.Enter();

        var classify = Stopwatch.StartNew();
        var ticket = await h.Classifier.ClassifyAsync(text, sessionRef, ct);
        classify.Stop();

        var request = new ClassifiedRequest
        {
            CorrelationId = corr,
            OriginalText = text,
            SessionId = sessionId.Value,
            IsAttendedSession = attended,
            PlanningBudget = planningBudget,
            Classification = new RequestClassification
            {
                Type = ticket.RequestType,
                IntentName = ticket.IntentName,
                CapabilityId = ticket.CapabilityId,
                Entities = ticket.ExtractedEntities as IReadOnlyDictionary<string, object>,
                Confidence = ticket.Confidence,
                IsAiClassified = ticket.IsAiClassified
            }
        };

        TurnOutcome? outcome = null;
        var states = new List<TurnState>();
        await foreach (var update in h.Orchestrator.OrchestrateAsync(request, ct))
        {
            states.Add(update.State);
            if (update.FinalOutcome is not null) outcome = update.FinalOutcome;
        }
        total.Stop();

        var events = h.Bus.Published.Skip(eventBefore).ToList();
        var usageDetails = h.Provider.Usage.Skip(usageBefore).ToList();
        var usage = usageDetails.Sum(u => u.TotalTokens);
        var providerCalls = (h.Provider.IntentCallCount + h.Provider.ConversationCallCount + h.Provider.ReasoningCallCount)
            - (providerBefore + conversationBefore + reasoningBefore);
        return new TurnObservation(
            ticket,
            outcome,
            states,
            events.OfType<CapabilityInvoked>().ToList(),
            events.OfType<CapabilityCompleted>().ToList(),
            providerCalls,
            h.Planner.CallCount - planBefore,
            classify.ElapsedMilliseconds,
            h.Planner.LastPlanningMs,
            total.ElapsedMilliseconds,
            usage,
            usageDetails,
            h.Provider.LastPrompt);
    }

    public static ActionPlan Plan(string id, params ActionPlanStep[] steps) => new()
    {
        PlanId = id,
        Steps = steps,
        IsNonAuthoritative = true,
        MaxStepBudget = 10,
        TimeBudget = TimeSpan.FromSeconds(60)
    };

    public static ActionPlanStep Step(
        int index,
        string id,
        CapabilityId capability,
        IDictionary<string, object>? arguments = null,
        RiskTier risk = RiskTier.Medium,
        IReadOnlyList<StepInputBinding>? bindings = null,
        StepInputBinding? forEach = null,
        IReadOnlyList<string>? dependsOn = null) => new()
    {
        StepIndex = index,
        StepId = id,
        CapabilityId = capability,
        Arguments = arguments is null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(arguments),
        DeclaredRiskTier = risk,
        IdempotencyKey = $"b7f6-{id}",
        InputBindings = bindings ?? [],
        ForEach = forEach,
        DependsOn = dependsOn ?? []
    };

    public void Dispose() { }
}
