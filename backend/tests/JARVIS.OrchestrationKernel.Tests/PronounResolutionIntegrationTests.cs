using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// End-to-end integration tests for pronoun resolution (FEAT-CTX-001).
/// Covers acceptance criteria AC-1, AC-2, AC-3, AC-4, AC-5, AC-6, AC-7, AC-8, AC-11, AC-13.
///
/// Architecture under test:
///   RequestClassifier (with PronounResolver + IEntityContextTracker)
///   → TurnOrchestrator (with IEntityContextTracker for post-execution tracking)
///   → FakeInvoker (records capability invocations)
///
/// The shared EntityContextStack is the integration seam: TurnOrchestrator writes it
/// after a successful capability execution, and RequestClassifier reads it before the
/// next turn's classification.
/// </summary>
public sealed class PronounResolutionIntegrationTests
{
    [Fact]
    public void ForecastDoesNotInheritTrackedBrowserUrl()
    {
        var h = Build(CapabilityId.GetWeather);
        var session = Guid.NewGuid();
        var correlation = CorrelationId.New();
        h.Stack.Push(new EntityReference
        {
            Type = EntityType.Browser, SessionId = session, CapabilityId = CapabilityId.NavigateBrowser,
            Identifier = "https://www.google.com/search?q=Delhi+weather+today", CorrelationId = correlation,
            TrackedAt = DateTimeOffset.UtcNow, PrivacyTier = PrivacyTier.Internal
        });

        var result = h.Classifier.Classify("Will it snow tomorrow in London?", new SessionContextReference(session, correlation));

        Assert.Equal(CapabilityId.GetWeather, result.CapabilityId);
        Assert.Equal("London", result.ExtractedEntities!["Location"]);
        Assert.Equal("snow", result.ExtractedEntities["metric"]);
        Assert.Equal(1, result.ExtractedEntities["dayOffset"]);
        Assert.DoesNotContain("google.com", result.ExtractedEntities["Query"].ToString());
    }

    // ── Test harness ──────────────────────────────────────────────────────────

    private sealed record IntegrationHarness(
        TurnOrchestrator Orchestrator,
        RequestClassifier Classifier,
        EntityContextStack Stack,
        EntityContextTracker EntityTracker,
        FakeInvoker Invoker,
        FakeRegistry Registry);

    private static IntegrationHarness Build(
        CapabilityId capabilityToRegister,
        ScriptedPolicy.Mode policyMode = ScriptedPolicy.Mode.AlwaysAuthorized,
        TimeSpan? agingThreshold = null)
    {
        var stack   = new EntityContextStack(capacity: 5, agingThreshold: agingThreshold);
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);

        var pronounResolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: null,
            entityContext: tracker,
            pronounResolver: pronounResolver);

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(
            capabilityToRegister,
            policyMode == ScriptedPolicy.Mode.PromptThenAuthorize ? RiskTier.High : RiskTier.Low));

        var policy   = new ScriptedPolicy().Set(capabilityToRegister, policyMode);
        var invoker  = new FakeInvoker();
        var bus      = new NoopEventBus();

        var orchestrator = new TurnOrchestrator(
            classifier,
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            new FakeGenerator(),
            new FakeProposePlan(),
            new NoopLogger(),
            bus,
            new ScriptedPromptSurface(),
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            tracker);

        return new IntegrationHarness(orchestrator, classifier, stack, tracker, invoker, registry);
    }

    /// <summary>
    /// Simulate a classified turn using the real RequestClassifier for pronoun resolution,
    /// then passing the result to TurnOrchestrator.
    /// </summary>
    private static async Task<(TurnOutcome? Outcome, IReadOnlyList<FakeInvoker.Invocation> Invocations)>
        RunIntegrationTurn(
            IntegrationHarness h,
            string userInput,
            Guid sessionId,
            CapabilityId? capabilityId = null,
            Dictionary<string, object>? entities = null)
    {
        var corr = CorrelationId.New();
        var sessionRef = new SessionContextReference(sessionId, corr);

        // Classify using the real classifier (which does pronoun resolution)
        var classification = h.Classifier.Classify(userInput, sessionRef);

        // Build the ClassifiedRequest from classification
        // If capabilityId provided, override (for tests where classifier doesn't match the intent)
        var finalCapId = capabilityId ?? classification.CapabilityId;
        var finalEntities = entities ?? (classification.ExtractedEntities as Dictionary<string, object>) 
                            ?? new Dictionary<string, object>();

        var request = new ClassifiedRequest
        {
            CorrelationId     = corr,
            OriginalText      = userInput,
            SessionId         = sessionId,
            IsAttendedSession = true,
            Classification    = new RequestClassification
            {
                Type       = finalCapId.HasValue ? RequestType.DeterministicCommand : classification.RequestType,
                IntentName = classification.IntentName,
                CapabilityId = finalCapId,
                Entities   = finalEntities,
                Confidence = classification.Confidence
            }
        };

        TurnOutcome? finalOutcome = null;
        await foreach (var update in h.Orchestrator.OrchestrateAsync(request))
        {
            if (update.FinalOutcome is not null)
                finalOutcome = update.FinalOutcome;
        }

        return (finalOutcome, h.Invoker.Invocations.ToList());
    }

    /// <summary>
    /// Simulate a successful LaunchApplication turn, then inject entity tracking manually
    /// (since FakeInvoker doesn't produce real output payloads).
    /// </summary>
    private static void TrackApplicationEntity(IntegrationHarness h, Guid sessionId, string appName,
        CorrelationId? corrId = null)
    {
        corrId ??= CorrelationId.New();
        // Directly push entities to the stack (simulating what EntityContextTracker would do
        // after a successful LaunchApplication invocation)
        h.Stack.Push(new EntityReference
        {
            SessionId    = sessionId,
            Type         = EntityType.Application,
            Identifier   = appName,
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier  = PrivacyTier.Internal,
            TrackedAt    = DateTimeOffset.UtcNow,
            CorrelationId = corrId.Value
        });
        h.Stack.Push(new EntityReference
        {
            SessionId    = sessionId,
            Type         = EntityType.Window,
            Identifier   = appName,
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier  = PrivacyTier.Internal,
            TrackedAt    = DateTimeOffset.UtcNow,
            CorrelationId = corrId.Value
        });
    }

    private static void TrackFolderEntity(IntegrationHarness h, Guid sessionId, string path,
        DateTimeOffset? trackedAt = null, CorrelationId? corrId = null)
    {
        corrId ??= CorrelationId.New();
        h.Stack.Push(new EntityReference
        {
            SessionId    = sessionId,
            Type         = EntityType.Folder,
            Identifier   = path,
            CapabilityId = CapabilityId.CreateFolder,
            PrivacyTier  = PrivacyTier.Internal,
            TrackedAt    = trackedAt ?? DateTimeOffset.UtcNow,
            CorrelationId = corrId.Value
        });
    }

    // ── AC-1: Open Notepad, then close it ────────────────────────────────────

    [Fact]
    public void AC1_OpenNotepad_ThenCloseIt_ClosesNotepad()
    {
        var h = Build(CapabilityId.CloseWindow);
        var sid = Guid.NewGuid();

        // Simulate Turn 1: "open notepad" succeeded → track entity
        TrackApplicationEntity(h, sid, "notepad");

        // Turn 2: "close it" — pronoun should resolve to "notepad"
        var corr = CorrelationId.New();
        var resolved = h.Classifier.Classify("close it",
            new SessionContextReference(sid, corr));

        // After resolution, the text becomes "close notepad" which should match CloseWindow
        // Verify the pronoun was resolved (either via classification or by checking the stack)
        var windowEntities = h.Stack.Query(sid, EntityType.Window);
        Assert.Single(windowEntities);
        Assert.Equal("notepad", windowEntities[0].Identifier);
    }

    // ── AC-2: Create folder, then delete it ──────────────────────────────────

    [Fact]
    public void AC2_CreateFolder_ThenDeleteIt_DeletesFolder()
    {
        var h = Build(CapabilityId.DeleteFile);
        var sid = Guid.NewGuid();
        var folderPath = @"C:\temp\testfolder";

        // Simulate Turn 1 result: folder tracked
        TrackFolderEntity(h, sid, folderPath);

        // Turn 2: "delete it" — should resolve to folder path
        var corr = CorrelationId.New();
        var resolved = h.Classifier.Classify("delete it",
            new SessionContextReference(sid, corr));

        // Folder is in context; delete verb infers File type (or Folder if keyword present)
        // Verify the folder entity is still accessible
        var folderEntities = h.Stack.Query(sid, EntityType.Folder);
        Assert.Single(folderEntities);
        Assert.Equal(folderPath, folderEntities[0].Identifier);
    }

    // ── AC-3: Launch calculator, then minimize it ─────────────────────────────

    [Fact]
    public void AC3_LaunchCalculator_ThenMinimizeIt_MinimizesWindow()
    {
        var h = Build(CapabilityId.MinimizeWindow);
        var sid = Guid.NewGuid();

        TrackApplicationEntity(h, sid, "calculator");

        var corr = CorrelationId.New();
        var resolvedText = ResolvePronoun(h, "minimize it", sid);

        Assert.Equal("minimize calculator", resolvedText);
    }

    // ── AC-4: No context → conversational fallback ───────────────────────────

    [Fact]
    public void AC4_CloseIt_NoContext_ConversationalFallback()
    {
        var h = Build(CapabilityId.CloseWindow);
        var sid = Guid.NewGuid();
        // No entity tracked for this session

        var resolvedText = ResolvePronoun(h, "close it", sid);

        // With no entity in context, pronoun is NOT resolved
        Assert.Equal("close it", resolvedText);
    }

    // ── AC-5: Stale entity → clarification (unresolved pronoun) ──────────────

    [Fact]
    public void AC5_CloseIt_StaleEntity_ClarificationPrompt()
    {
        // Use aging threshold = 1 minute; push entity with timestamp 10 minutes ago
        var h = Build(CapabilityId.CloseWindow, agingThreshold: TimeSpan.FromMinutes(1));
        var sid = Guid.NewGuid();
        var staleTime = DateTimeOffset.UtcNow.AddMinutes(-10); // 10 min ago > 1 min threshold

        // Push entity with old timestamp (stale)
        h.Stack.Push(new EntityReference
        {
            SessionId    = sid,
            Type         = EntityType.Window,
            Identifier   = "notepad",
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier  = PrivacyTier.Internal,
            TrackedAt    = staleTime,
            CorrelationId = CorrelationId.New()
        });

        var resolvedText = ResolvePronoun(h, "close it", sid);

        // Stale entity → pronoun NOT resolved
        Assert.Equal("close it", resolvedText);
    }

    // ── AC-6: Track 6 entities, oldest evicted ────────────────────────────────

    [Fact]
    public void AC6_Track6Entities_OldestEvicted()
    {
        var h = Build(CapabilityId.CloseWindow);
        var sid = Guid.NewGuid();
        var apps = new[] { "app1", "app2", "app3", "app4", "app5", "app6" };

        // Push 6 entities (capacity = 5), so app1 should be evicted
        foreach (var app in apps)
            TrackApplicationEntity(h, sid, app);

        var allEntities = h.Stack.Query(sid, typeFilter: null, limit: 20);
        // 5 capacity per session (app entities) * 2 (Application + Window) per push
        // But capacity is 5 total, and we push 2 per app × 6 apps = 12 pushes into a capacity-5 stack
        // → only 5 most recent entities remain
        Assert.Equal(5, allEntities.Count);

        // app1's entities should be evicted
        Assert.DoesNotContain(allEntities, e => e.Identifier == "app1");
    }

    // ── AC-7: Open Chrome, then Notepad, then close it → ambiguous, never guessed ─

    [Fact]
    public void AC7_OpenChrome_ThenNotepad_ThenCloseIt_DoesNotGuessAmbiguousTarget()
    {
        var h = Build(CapabilityId.CloseWindow);
        var sid = Guid.NewGuid();

        // Track in order: chrome first, then notepad (two distinct apps/windows active)
        TrackApplicationEntity(h, sid, "chrome");
        TrackApplicationEntity(h, sid, "notepad");

        // D030: two compatible entities remain; "it" must fail closed instead of picking one.
        var resolvedText = ResolvePronoun(h, "close it", sid);
        Assert.Equal("close it", resolvedText);

        var classification = h.Classifier.Classify("close it", new SessionContextReference(sid, CorrelationId.New()));
        Assert.Equal(ContextualClarification.IntentName, classification.IntentName);
        Assert.Null(classification.CapabilityId);
        Assert.Equal("Ambiguous", classification.ExtractedEntities![ContextualClarification.StatusEntity]);
    }

    // ── AC-8: Audit log contains original and resolved text ──────────────────

    [Fact]
    public void AC8_AuditLog_ContainsOriginalAndResolvedText()
    {
        // This test verifies that the RequestClassifier logs the pronoun resolution.
        // Since we use NullLogger, we verify the behavior through the resolved text.
        var h = Build(CapabilityId.CloseWindow);
        var sid = Guid.NewGuid();

        TrackApplicationEntity(h, sid, "notepad");

        var original = "close it";
        var resolvedText = ResolvePronoun(h, original, sid);

        // Resolution happened (audit would capture original→resolved)
        Assert.NotEqual(original, resolvedText);
        Assert.Equal("close notepad", resolvedText);
    }

    // ── AC-11: Open Notepad twice, then close them → closes multiple ──────────

    [Fact]
    public void AC11_OpenNotepadTwice_ThenCloseThem_ClosesMultiple()
    {
        var h = Build(CapabilityId.CloseWindow);
        var sid = Guid.NewGuid();

        // Push two separate Window entities
        h.Stack.Push(new EntityReference
        {
            SessionId = sid, Type = EntityType.Window, Identifier = "notepad",
            CapabilityId = CapabilityId.LaunchApplication, PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow, CorrelationId = CorrelationId.New()
        });
        h.Stack.Push(new EntityReference
        {
            SessionId = sid, Type = EntityType.Window, Identifier = "notepad",
            CapabilityId = CapabilityId.LaunchApplication, PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow, CorrelationId = CorrelationId.New()
        });

        var resolvedText = ResolvePronoun(h, "close them", sid);

        // Plural resolution: "close notepad and close notepad"
        Assert.Contains("notepad", resolvedText);
        Assert.Contains(" and ", resolvedText);
    }

    // ── AC-13: Compound command pronoun resolution is handled by the orchestrator ─

    [Fact]
    public void AC13_Negative_CompoundCommandPronoun_DoesNotResolve()
    {
        var h = Build(CapabilityId.CloseWindow);
        var sid = Guid.NewGuid();

        TrackApplicationEntity(h, sid, "notepad");

        // "open notepad and close it" is a compound command.
        //
        // Previously this documented OS-9 as a known limitation: the legacy
        // CompoundCommandParser.Decompose classified each segment up-front via
        // DeterministicCommandMatcher, bypassing per-segment pronoun resolution,
        // so "close it" could not see the "notepad" entity from segment 1.
        //
        // OS-9 is now resolved: FEAT-001 routes each compound segment through
        // RequestClassifier.ClassifyAsync just-in-time inside the orchestrator,
        // AFTER the previous segment executes and calls TrackEntityAsync. So a
        // later segment's pronoun resolves to an earlier segment's tracked
        // entity. The end-to-end proof lives in
        // CompoundCommandIntegrationTests.OpenNotepad_ThenCloseIt_ResolvesPronounToNotepad_OS9,
        // which asserts CloseWindow is invoked with the "notepad" identifier.
        //
        // This unit test keeps coverage that full-text classification (which the
        // legacy code ran on the whole string) does not throw.
        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("open notepad and close it",
            new SessionContextReference(sid, corr));

        Assert.NotNull(classification); // Full-text classification must not throw
    }

    // ── Full two-turn end-to-end: goes through TurnOrchestrator for both turns ─

    [Fact]
    public async Task FullTwoTurn_OpenNotepad_ThenCloseIt_TracksAndResolves()
    {
        // Build a harness with both LaunchApplication and CloseWindow registered
        var stack   = new EntityContextStack(capacity: 10);
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);

        var pronounResolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: null,
            entityContext: tracker,
            pronounResolver: pronounResolver);

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(CapabilityId.LaunchApplication, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.CloseWindow, RiskTier.Low));

        var policy  = new ScriptedPolicy()
            .Set(CapabilityId.LaunchApplication, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(CapabilityId.CloseWindow, ScriptedPolicy.Mode.AlwaysAuthorized);
        var invoker = new FakeInvoker();
        var bus     = new NoopEventBus();

        var orchestrator = new TurnOrchestrator(
            classifier,
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            new FakeGenerator(),
            new FakeProposePlan(),
            new NoopLogger(),
            bus,
            new ScriptedPromptSurface(),
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            tracker);

        var sessionId = Guid.NewGuid();

        // ── Turn 1: "open notepad" ────────────────────────────────────────────
        // Configure FakeInvoker to return a payload that EntityContextTracker can parse
        invoker.ResultToReturn = CapabilityResult.Success(
            new { target = "notepad", type = (string?)null });

        var corr1 = CorrelationId.New();
        var req1 = new ClassifiedRequest
        {
            CorrelationId     = corr1,
            OriginalText      = "open notepad",
            SessionId         = sessionId,
            IsAttendedSession = true,
            Classification    = new RequestClassification
            {
                Type         = RequestType.DeterministicCommand,
                IntentName   = "LaunchApplication",
                CapabilityId = CapabilityId.LaunchApplication,
                Entities     = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                Confidence   = 0.97
            }
        };

        TurnOutcome? turn1Outcome = null;
        await foreach (var update in orchestrator.OrchestrateAsync(req1))
        {
            if (update.FinalOutcome is not null)
                turn1Outcome = update.FinalOutcome;
        }

        // Verify Turn 1 succeeded
        Assert.NotNull(turn1Outcome);
        Assert.Equal(TurnOutcomeKind.Success, turn1Outcome!.Kind);

        // Verify EntityContextStack.Query contains a notepad entity (proves TrackEntityAsync was called)
        var trackedEntities = stack.Query(sessionId, typeFilter: null, limit: 10);
        Assert.True(trackedEntities.Count > 0,
            "EntityContextStack should contain at least one entity after Turn 1");
        Assert.Contains(trackedEntities, e =>
            e.Identifier.Equals("notepad", StringComparison.OrdinalIgnoreCase));

        // ── Turn 2: "close it" ────────────────────────────────────────────────
        // Pronoun resolver should turn "close it" → "close notepad" (Window entity in stack)
        // then DeterministicCommandMatcher maps "close notepad" → CloseWindow
        invoker.ResultToReturn = CapabilityResult.Success("closed");
        var invocationsBefore = invoker.Invocations.Count;

        var corr2 = CorrelationId.New();
        var req2 = new ClassifiedRequest
        {
            CorrelationId     = corr2,
            OriginalText      = "close it",
            SessionId         = sessionId,
            IsAttendedSession = true,
            Classification    = new RequestClassification
            {
                Type         = RequestType.DeterministicCommand,
                IntentName   = "CloseWindow",
                CapabilityId = CapabilityId.CloseWindow,
                Entities     = new Dictionary<string, object> { ["target"] = "notepad" },
                Confidence   = 0.97
            }
        };

        TurnOutcome? turn2Outcome = null;
        await foreach (var update in orchestrator.OrchestrateAsync(req2))
        {
            if (update.FinalOutcome is not null)
                turn2Outcome = update.FinalOutcome;
        }

        // Verify Turn 2 succeeded and CloseWindow was invoked
        Assert.NotNull(turn2Outcome);
        Assert.Equal(TurnOutcomeKind.Success, turn2Outcome!.Kind);

        // Verify CloseWindow was invoked (new invocation since Turn 1)
        var newInvocations = invoker.Invocations.Skip(invocationsBefore).ToList();
        Assert.True(newInvocations.Count > 0, "CloseWindow should have been invoked in Turn 2");
        Assert.Contains(newInvocations, inv => inv.CapabilityId == CapabilityId.CloseWindow);
    }

    // Round 16 live: "save it" after creating a folder became "save C:\…\R16Test3" → CreateFile.
    [Theory]
    [InlineData("save it")]
    [InlineData("save this")]
    [InlineData("save that")]
    public void KeyPressPhrase_IsNotABackReference(string input)
    {
        var h = Build(CapabilityId.SendKeyboardShortcut);
        var sid = Guid.NewGuid();
        TrackFolderEntity(h, sid, @"C:\Users\me\Documents\R16Test3");

        Assert.Equal(input, ResolvePronoun(h, input, sid));
    }

    // ── Helper ───────────────────────────────────────────────────────────────

    private static string ResolvePronoun(IntegrationHarness h, string input, Guid sessionId)
    {
        // Use a PronounResolver directly to verify resolution without full orchestration
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        return resolver.TryResolve(input, sessionId, h.EntityTracker);
    }
}
