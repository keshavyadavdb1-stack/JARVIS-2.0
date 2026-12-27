using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// D030 end-to-end: unresolved / ambiguous / cross-session / reset contextual references
/// reach a targeted Clarifying outcome with zero capability dispatch, zero authorization
/// attempts and zero provider calls; a clearly resolved target still takes the normal
/// authorization path and a denial executes nothing.
/// </summary>
public sealed class D030ContextualReferenceOrchestrationTests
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

    private static void Track(Harness harness, Guid sessionId, string identifier, EntityType type) =>
        harness.Stack.Push(new EntityReference
        {
            SessionId = sessionId,
            Type = type,
            Identifier = identifier,
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow,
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

    [Fact]
    public async Task AmbiguousMutatingReference_ClarifiesWithZeroDispatchAndNoProvider()
    {
        var h = Build(CapabilityId.CloseWindow);
        var session = Guid.NewGuid();
        Track(h, session, "notepad", EntityType.Window);
        Track(h, session, "calculator", EntityType.Window);

        var (outcome, _) = await RunTurn(h, "close it", session);

        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Policy.AuthorizeCallCount);
        Assert.Equal(0, h.Prompt.CallCount);
        Assert.Equal(0, h.Generator.CallCount);
    }

    [Fact]
    public async Task NoPriorReferent_ClarifiesWithoutCapabilityOrAuthorization()
    {
        var h = Build(CapabilityId.CloseWindow);
        var session = Guid.NewGuid();

        var (outcome, _) = await RunTurn(h, "close it", session);

        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Equal(0, h.Policy.AuthorizeCallCount);
        Assert.Equal(0, h.Generator.CallCount);
    }

    [Fact]
    public async Task CrossSessionReference_InheritsNoContext()
    {
        var h = Build(CapabilityId.CloseWindow);
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        Track(h, sessionA, "notepad", EntityType.Window);

        var (outcome, _) = await RunTurn(h, "close it", sessionB);

        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(h.Invoker.Invocations);
    }

    [Fact]
    public async Task ContextReset_ClearsReferentBeforeFollowUp()
    {
        var h = Build(CapabilityId.CloseWindow);
        var session = Guid.NewGuid();
        Track(h, session, "notepad", EntityType.Window);
        h.Stack.ClearSession(session);

        var (outcome, _) = await RunTurn(h, "close it", session);

        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(h.Invoker.Invocations);
    }

    [Fact]
    public async Task Clarification_DoesNotLeakPrivateDirectoryPaths()
    {
        var h = Build();
        var session = Guid.NewGuid();
        Track(h, session, @"C:\Users\Synthetic\Private\alpha.txt", EntityType.File);
        Track(h, session, @"C:\Users\Synthetic\Private\beta.txt", EntityType.File);

        var (outcome, messages) = await RunTurn(h, "open that file", session);

        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        var text = string.Join(" ", messages);
        Assert.DoesNotContain("Synthetic", text);
        Assert.DoesNotContain("Private", text);
        Assert.Empty(h.Invoker.Invocations);
    }

    [Fact]
    public async Task ClearResolvedTarget_StillRequiresNormalAuthorizationAndExecutes()
    {
        var h = Build(CapabilityId.CloseWindow);
        var session = Guid.NewGuid();
        Track(h, session, "notepad", EntityType.Window);
        h.Invoker.ResultToReturn = CapabilityResult.Success("closed");

        var (outcome, _) = await RunTurn(h, "close it", session);

        Assert.NotNull(outcome);
        Assert.NotEqual(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.True(h.Policy.AuthorizeCallCount >= 1);
        Assert.Contains(h.Invoker.Invocations, invocation => invocation.CapabilityId == CapabilityId.CloseWindow);
    }

    [Fact]
    public async Task DeniedAuthorization_ExecutesNothing()
    {
        var h = Build(CapabilityId.CloseWindow);
        var session = Guid.NewGuid();
        Track(h, session, "notepad", EntityType.Window);
        h.Policy.Set(CapabilityId.CloseWindow, ScriptedPolicy.Mode.AlwaysDenied);

        var (outcome, _) = await RunTurn(h, "close it", session);

        Assert.NotNull(outcome);
        Assert.Empty(h.Invoker.Invocations);
        Assert.True(h.Policy.AuthorizeCallCount >= 1);
    }
}
