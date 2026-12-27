using JARVIS.CapabilityPlatform;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// D030 closure end-to-end: resolved folder references reach the existing CAP-SYS-010 folder
/// contract through normal authorization; ambiguity/expiry/failed actions never dispatch;
/// selection corrections answer deterministically without a provider.
/// </summary>
public sealed class D030ClosureOrchestrationTests
{
    private sealed record Harness(
        TurnOrchestrator Orchestrator,
        RequestClassifier Classifier,
        EntityContextStack Stack,
        EntityContextTracker Tracker,
        FakeInvoker Invoker,
        ScriptedPolicy Policy,
        ScriptedPromptSurface Prompt,
        FakeGenerator Generator);

    private static Harness Build(params CapabilityId[] capabilities)
    {
        var stack = new EntityContextStack(capacity: 10);
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: null,
            entityContext: tracker,
            pronounResolver: new PronounResolver(NullLogger<PronounResolver>.Instance));
        var registry = new FakeRegistry();
        var policy = new ScriptedPolicy();
        foreach (var capability in capabilities)
        {
            registry.Register(FakeRegistry.Metadata(capability, RiskTier.Low));
            policy.Set(capability, ScriptedPolicy.Mode.AlwaysAuthorized);
        }

        var invoker = new FakeInvoker();
        var prompt = new ScriptedPromptSurface();
        var generator = new FakeGenerator();
        var orchestrator = new TurnOrchestrator(
            classifier,
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            generator,
            new FakeProposePlan(),
            new NoopLogger(),
            new NoopEventBus(),
            prompt,
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            tracker);

        return new Harness(orchestrator, classifier, stack, tracker, invoker, policy, prompt, generator);
    }

    private static void Track(Harness harness, Guid sessionId, string identifier, EntityType type,
        DateTimeOffset? trackedAt = null) =>
        harness.Stack.Push(new EntityReference
        {
            SessionId = sessionId,
            Type = type,
            Identifier = identifier,
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = trackedAt ?? DateTimeOffset.UtcNow,
            CorrelationId = CorrelationId.New()
        });

    private static async Task<(TurnOutcome? Outcome, IReadOnlyList<string> Messages)> RunTurn(
        Harness harness, string text, Guid sessionId)
    {
        var correlation = CorrelationId.New();
        var classification = await harness.Classifier.ClassifyAsync(
            text, new SessionContextReference(sessionId, correlation));
        var request = new ClassifiedRequest
        {
            CorrelationId = correlation,
            OriginalText = text,
            SessionId = sessionId,
            IsAttendedSession = true,
            Classification = new RequestClassification
            {
                Type = classification.RequestType,
                IntentName = classification.IntentName,
                CapabilityId = classification.CapabilityId,
                Entities = classification.ExtractedEntities as IReadOnlyDictionary<string, object>
                    ?? new Dictionary<string, object>(),
                Confidence = classification.Confidence
            }
        };

        TurnOutcome? outcome = null;
        var messages = new List<string>();
        await foreach (var update in harness.Orchestrator.OrchestrateAsync(request))
        {
            if (update.FinalOutcome is not null)
            {
                outcome = update.FinalOutcome;
                if (update.FinalOutcome.AssistantText is not null) messages.Add(update.FinalOutcome.AssistantText);
            }
            if (update.StatusMessage is not null) messages.Add(update.StatusMessage);
        }
        return (outcome, messages);
    }

    private static string? Arg(object arguments, string key)
    {
        if (arguments is IReadOnlyDictionary<string, object> read && read.TryGetValue(key, out var v)) return v as string;
        if (arguments is IDictionary<string, object> dict && dict.TryGetValue(key, out var w)) return w as string;
        return arguments.GetType().GetProperty(key)?.GetValue(arguments) as string;
    }

    [Fact]
    public async Task ResolvedFolder_OpenThatFolder_ExecutesThroughNormalAuthorization()
    {
        var h = Build(CapabilityId.IntelligentSystemControl);
        var session = Guid.NewGuid();
        var folder = Path.Combine(Path.GetTempPath(), "jarvis-d030-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Track(h, session, folder, EntityType.Folder);

            var (outcome, _) = await RunTurn(h, "Open that folder.", session);

            Assert.NotNull(outcome);
            Assert.NotEqual(TurnOutcomeKind.Clarify, outcome!.Kind);
            Assert.True(h.Policy.AuthorizeCallCount >= 1);
            var invocation = Assert.Single(h.Invoker.Invocations);
            Assert.Equal(CapabilityId.IntelligentSystemControl, invocation.CapabilityId);
            Assert.Equal("open folder " + folder, Arg(invocation.Arguments, "Query"));
            Assert.Equal(0, h.Generator.CallCount);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task ResolvedFolder_DeniedAuthorization_ExecutesNothing()
    {
        var h = Build(CapabilityId.IntelligentSystemControl);
        var session = Guid.NewGuid();
        Track(h, session, @"C:\Temp\Denied", EntityType.Folder);
        h.Policy.Set(CapabilityId.IntelligentSystemControl, ScriptedPolicy.Mode.AlwaysDenied);

        var (outcome, _) = await RunTurn(h, "Open that folder.", session);

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Denied, outcome!.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.True(h.Policy.AuthorizeCallCount >= 1);
    }

    [Fact]
    public async Task AmbiguousFolderReference_ClarifiesWithZeroDispatch()
    {
        var h = Build(CapabilityId.IntelligentSystemControl);
        var session = Guid.NewGuid();
        Track(h, session, @"C:\Temp\One", EntityType.Folder);
        Track(h, session, @"C:\Temp\Two", EntityType.Folder);

        var (outcome, _) = await RunTurn(h, "Open that folder.", session);

        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Policy.AuthorizeCallCount);
        Assert.Equal(0, h.Generator.CallCount);
    }

    [Fact]
    public async Task ExpiredReference_CannotAuthorizeAction()
    {
        var h = Build(CapabilityId.CloseWindow);
        var session = Guid.NewGuid();
        Track(h, session, "notepad", EntityType.Window, DateTimeOffset.UtcNow.AddMinutes(-30));

        var (outcome, messages) = await RunTurn(h, "close it", session);

        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Policy.AuthorizeCallCount);
        Assert.Contains("expired", string.Join(" ", messages), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FailedPreviousAction_DoesNotCreateValidReferent()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.CloseWindow);
        var session = Guid.NewGuid();
        h.Invoker.ResultToReturn = CapabilityResult.Failure(CapabilityFailureCause.Unknown, "launch failed");

        var (first, _) = await RunTurn(h, "open notepad", session);
        Assert.NotEqual(TurnOutcomeKind.Success, first!.Kind);
        var authorizationsAfterFirst = h.Policy.AuthorizeCallCount;
        h.Invoker.Invocations.Clear();

        var (second, _) = await RunTurn(h, "close it", session);

        Assert.Equal(TurnOutcomeKind.Clarify, second!.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(authorizationsAfterFirst, h.Policy.AuthorizeCallCount);
    }

    [Fact]
    public async Task SelectionCorrection_OtherApplication_RepliesDeterministically()
    {
        var h = Build();
        var session = Guid.NewGuid();
        Track(h, session, "calculator", EntityType.Window);
        Track(h, session, "notepad", EntityType.Window);

        var (outcome, messages) = await RunTurn(h, "No, I meant the other application.", session);

        Assert.NotNull(outcome);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Generator.CallCount);
        Assert.Equal(0, h.Policy.AuthorizeCallCount);
        Assert.Contains("calculator", string.Join(" ", messages), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// D031 closure end-to-end: natural memory requests run locally, retrieval followed by an
/// assessment binds the memory read to the assessment, and unavailable data or provider is
/// disclosed honestly without fabricated numbers.
/// </summary>
public sealed class D031ClosureIntegrationTests
{
    private sealed class RecordingHandler : ICapabilityHandler
    {
        private readonly Func<object, CapabilityResult> _respond;

        public RecordingHandler(Func<object, CapabilityResult> respond) => _respond = respond;

        public List<object> Calls { get; } = [];

        public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken cancellationToken)
        {
            Calls.Add(arguments);
            return Task.FromResult(_respond(arguments));
        }
    }

    private static RecordingHandler RegisterMemory(Batch7F6Harness.HarnessServices harness, long usedMb, long totalMb)
    {
        var handler = new RecordingHandler(_ => CapabilityResult.Success(new { ramUsedMb = usedMb, ramTotalMb = totalMb }));
        harness.Registry.Register(GetMemoryInfoHandler.Metadata);
        harness.Resolver.Register(CapabilityId.GetMemoryInfo, handler);
        return handler;
    }

    [Fact]
    public async Task NaturalHinglishMemoryQuestion_IsAnsweredLocallyWithoutProvider()
    {
        using var harness = Batch7F6Harness.Build();
        var memory = RegisterMemory(harness, 6800, 8192);

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Mujhe batao mere laptop mein abhi kitni memory available hai.");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Equal(CapabilityId.GetMemoryInfo.Value, Assert.Single(observation.Invocations).CapabilityId);
        Assert.Single(memory.Calls);
        Assert.Contains("RAM:", observation.Outcome.AssistantText);
        Assert.Contains("1.4 GB free", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task CheckMyMemoryAndEnoughRam_ReadsOnceThenAssessesWithGroundedFacts()
    {
        using var harness = Batch7F6Harness.Build();
        var memory = RegisterMemory(harness, 6800, 8192);
        harness.Provider.ReasoningResponses.Enqueue("RAM is 83% used, so there is limited headroom.");

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Check my memory and tell me if I have enough RAM");

        Assert.Equal([CapabilityId.GetMemoryInfo.Value], observation.Invocations.Select(i => i.CapabilityId).ToArray());
        Assert.Single(memory.Calls);
        Assert.Equal(1, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("RAM used: 6800 MB", observation.Outcome.AssistantText);
        Assert.Contains("RAM available: 1392 MB", observation.Outcome.AssistantText);
        Assert.Contains("Assessment:", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task HindiRamSufficiencyQuestion_ReadsMemoryThenAssesses()
    {
        using var harness = Batch7F6Harness.Build();
        var memory = RegisterMemory(harness, 6800, 8192);
        harness.Provider.ReasoningResponses.Enqueue("RAM is 83% used, so there is limited headroom.");

        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Kya RAM kaafi hai multitasking ke liye?");

        Assert.Equal([CapabilityId.GetMemoryInfo.Value], observation.Invocations.Select(i => i.CapabilityId).ToArray());
        Assert.Single(memory.Calls);
        Assert.Equal(1, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("Assessment:", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task RamAssessment_WhenProviderFails_KeepsGroundedFactsAndDisclosesFallback()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterMemory(harness, 6800, 8192);
        harness.Provider.Errors.Enqueue(AIGatewayError.BudgetExceeded);

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Check my memory and tell me if I have enough RAM");

        Assert.Equal(TurnOutcomeKind.PartialSuccess, observation.Outcome!.Kind);
        Assert.Contains("RAM used: 6800 MB", observation.Outcome.AssistantText);
        Assert.Contains("RAM available: 1392 MB", observation.Outcome.AssistantText);
        Assert.DoesNotContain("Assessment:", observation.Outcome.AssistantText);
        Assert.Contains("No AI budget was available", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task MemoryReadFailure_ReportsFailureWithoutFabricatedNumbers()
    {
        using var harness = Batch7F6Harness.Build();
        var handler = new RecordingHandler(_ =>
            CapabilityResult.Failure(CapabilityFailureCause.Unknown, "I couldn't read the memory usage from Windows."));
        harness.Registry.Register(GetMemoryInfoHandler.Metadata);
        harness.Resolver.Register(CapabilityId.GetMemoryInfo, handler);

        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Check available RAM");

        Assert.Equal(CapabilityId.GetMemoryInfo.Value, Assert.Single(observation.Invocations).CapabilityId);
        Assert.Single(handler.Calls);
        Assert.Equal(TurnOutcomeKind.Failed, observation.Outcome!.Kind);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.DoesNotContain("RAM used", observation.Outcome.AssistantText ?? "");
        Assert.DoesNotContain("GB free", observation.Outcome.AssistantText ?? "");
    }
}
