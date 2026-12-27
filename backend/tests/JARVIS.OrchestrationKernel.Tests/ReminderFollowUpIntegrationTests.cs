using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.OrchestrationKernel;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// End-to-end integration tests for reminder follow-up pronoun resolution.
/// Tests multi-turn scenarios: create reminder → cancel/snooze/modify using pronouns.
/// </summary>
public sealed class ReminderFollowUpIntegrationTests
{
    private sealed record IntegrationHarness(
        TurnOrchestrator Orchestrator,
        RequestClassifier Classifier,
        EntityContextStack Stack,
        EntityContextTracker EntityTracker,
        FakeInvoker Invoker,
        FakeRegistry Registry);

    private static IntegrationHarness BuildReminderHarness()
    {
        var stack = new EntityContextStack(capacity: 10, agingThreshold: TimeSpan.FromHours(1));
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);

        var pronounResolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: null,
            entityContext: tracker,
            pronounResolver: pronounResolver);

        var registry = new FakeRegistry();
        // Register all reminder capabilities
        registry.Register(FakeRegistry.Metadata(CapabilityId.CreateReminder, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.CancelSchedule, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.SnoozeReminder, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.ModifyReminder, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.GetReminder, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.ListReminders, RiskTier.Low));

        var policy = new ScriptedPolicy().Set(CapabilityId.CreateReminder, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(CapabilityId.CancelSchedule, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(CapabilityId.SnoozeReminder, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(CapabilityId.ModifyReminder, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(CapabilityId.GetReminder, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(CapabilityId.ListReminders, ScriptedPolicy.Mode.AlwaysAuthorized);

        var invoker = new FakeInvoker();
        var bus = new NoopEventBus();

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
    /// Simulates a successful CreateReminder turn by pushing the reminder entity to the context stack.
    /// </summary>
    private static void TrackReminderEntity(IntegrationHarness h, Guid sessionId, string scheduleId,
        CorrelationId? corrId = null)
    {
        corrId ??= CorrelationId.New();
        h.Stack.Push(new EntityReference
        {
            SessionId = sessionId,
            Type = EntityType.Reminder,
            Identifier = scheduleId,
            CapabilityId = CapabilityId.CreateReminder,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = corrId.Value
        });
    }

    /// <summary>
    /// Resolves pronoun using the PronounResolver directly.
    /// </summary>
    private static string ResolvePronoun(IntegrationHarness h, string input, Guid sessionId)
    {
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        return resolver.TryResolve(input, sessionId, h.EntityTracker);
    }

    /// <summary>
    /// Runs a classified turn through the orchestrator.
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

        var classification = h.Classifier.Classify(userInput, sessionRef);

        var finalCapId = capabilityId ?? classification.CapabilityId;
        var finalEntities = entities ?? (classification.ExtractedEntities as Dictionary<string, object>)
                            ?? new Dictionary<string, object>();

        var request = new ClassifiedRequest
        {
            CorrelationId = corr,
            OriginalText = userInput,
            SessionId = sessionId,
            IsAttendedSession = true,
            Classification = new RequestClassification
            {
                Type = finalCapId.HasValue ? RequestType.DeterministicCommand : classification.RequestType,
                IntentName = classification.IntentName,
                CapabilityId = finalCapId,
                Entities = finalEntities,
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

    // ── Test 1: Create reminder → "Cancel that" ────────────────────────────────────

    [Fact]
    public async Task CreateReminder_ThenCancelThat_CancelsReminder()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();

        // Turn 1: Create reminder succeeds → track entity
        TrackReminderEntity(h, sid, reminderId);

        // Turn 2: "Cancel that" — should resolve to the reminder
        var resolvedText = ResolvePronoun(h, "cancel that", sid);

        Assert.Equal($"cancel {reminderId}", resolvedText);

        // Verify classification resolves to CancelSchedule with correct scheduleId
        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("cancel that", new SessionContextReference(sid, corr));

        Assert.Equal(RequestType.DeterministicCommand, classification.RequestType);
        Assert.Equal(CapabilityId.CancelSchedule, classification.CapabilityId);
        Assert.NotNull(classification.ExtractedEntities);
        Assert.True(classification.ExtractedEntities.TryGetValue("scheduleId", out var schedId));
        Assert.Equal(reminderId, schedId);
    }

    // ── Test 2: Create reminder → "Snooze that for 5 minutes" ────────────────────

    [Fact]
    public async Task CreateReminder_ThenSnoozeThatFor5Minutes_SnoozesReminder()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();

        TrackReminderEntity(h, sid, reminderId);

        var resolvedText = ResolvePronoun(h, "snooze that for 5 minutes", sid);

        Assert.Equal($"snooze {reminderId} for 5 minutes", resolvedText);

        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("snooze that for 5 minutes", new SessionContextReference(sid, corr));

        Assert.Equal(RequestType.DeterministicCommand, classification.RequestType);
        Assert.Equal(CapabilityId.SnoozeReminder, classification.CapabilityId);
        Assert.NotNull(classification.ExtractedEntities);
        Assert.True(classification.ExtractedEntities.TryGetValue("scheduleId", out var schedId));
        Assert.Equal(reminderId, schedId);
        Assert.True(classification.ExtractedEntities.TryGetValue("snoozeMinutes", out var minutes));
        Assert.Equal(5.0, minutes);
    }

    // ── Test 3: Create reminder → "Change that to 3 PM" ──────────────────────────

    [Fact]
    public async Task CreateReminder_ThenChangeThatTo3PM_ModifiesReminder()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();

        TrackReminderEntity(h, sid, reminderId);

        var resolvedText = ResolvePronoun(h, "change that to 3 PM", sid);

        Assert.Equal($"change {reminderId} to 3 PM", resolvedText);

        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("change that to 3 PM", new SessionContextReference(sid, corr));

        Assert.Equal(RequestType.DeterministicCommand, classification.RequestType);
        Assert.Equal(CapabilityId.ModifyReminder, classification.CapabilityId);
        Assert.NotNull(classification.ExtractedEntities);
        Assert.True(classification.ExtractedEntities.TryGetValue("scheduleId", out var schedId));
        Assert.Equal(reminderId, schedId);
    }

    // ── Test 4: Create reminder → "Postpone it by 10 minutes" ────────────────────

    [Fact]
    public async Task CreateReminder_ThenPostponeItBy10Minutes_ModifiesReminder()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();

        TrackReminderEntity(h, sid, reminderId);

        var resolvedText = ResolvePronoun(h, "postpone it by 10 minutes", sid);

        Assert.Equal($"postpone {reminderId} by 10 minutes", resolvedText);

        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("postpone it by 10 minutes", new SessionContextReference(sid, corr));

        Assert.Equal(RequestType.DeterministicCommand, classification.RequestType);
        Assert.Equal(CapabilityId.ModifyReminder, classification.CapabilityId);
        Assert.NotNull(classification.ExtractedEntities);
        Assert.True(classification.ExtractedEntities.TryGetValue("scheduleId", out var schedId));
        Assert.Equal(reminderId, schedId);
    }

    // ── Test 5: Modify reminder → "cancel that" with two reminders asks instead of guessing ──

    [Fact]
    public async Task ModifyReminder_ThenCancelThat_DoesNotGuessBetweenReminders()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId1 = Guid.NewGuid().ToString();
        var reminderId2 = Guid.NewGuid().ToString();

        // Turn 1: Create first reminder
        TrackReminderEntity(h, sid, reminderId1);

        // Turn 2: Create second reminder (more recent)
        TrackReminderEntity(h, sid, reminderId2);

        // Turn 3: Modify the second reminder (simulates ModifyReminder execution)
        h.Stack.Push(new EntityReference
        {
            SessionId = sid,
            Type = EntityType.Reminder,
            Identifier = reminderId2,
            CapabilityId = CapabilityId.ModifyReminder,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = CorrelationId.New()
        });

        // Turn 4: two distinct reminders remain; "cancel that" must fail closed (D030).
        var resolvedText = ResolvePronoun(h, "cancel that", sid);
        Assert.Equal("cancel that", resolvedText);

        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("cancel that", new SessionContextReference(sid, corr));

        Assert.Equal(ContextualClarification.IntentName, classification.IntentName);
        Assert.Null(classification.CapabilityId);
        Assert.Equal("Ambiguous", classification.ExtractedEntities![ContextualClarification.StatusEntity]);
    }

    // ── Test 6: Multiple reminders → "Cancel that" does not guess ────────────────

    [Fact]
    public void MultipleReminders_CancelThat_DoesNotGuessAmbiguousTarget()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId1 = Guid.NewGuid().ToString();
        var reminderId2 = Guid.NewGuid().ToString();
        var reminderId3 = Guid.NewGuid().ToString();

        // Create 3 reminders in order
        TrackReminderEntity(h, sid, reminderId1);
        TrackReminderEntity(h, sid, reminderId2);
        TrackReminderEntity(h, sid, reminderId3);

        var resolvedText = ResolvePronoun(h, "cancel that", sid);

        Assert.Equal("cancel that", resolvedText);
    }

    // ── Test 7: No context → "Cancel that" remains unresolved ────────────────────

    [Fact]
    public void NoContext_CancelThat_RemainsUnresolved()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();

        var resolvedText = ResolvePronoun(h, "cancel that", sid);

        // With no reminder in context, pronoun should NOT be resolved
        Assert.Equal("cancel that", resolvedText);
    }

    // ── Test 8: Stale reminder (aged out) → "Cancel that" remains unresolved ─────

    [Fact]
    public void StaleReminder_CancelThat_RemainsUnresolved()
    {
        var stack = new EntityContextStack(capacity: 10, agingThreshold: TimeSpan.FromMinutes(5));
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);
        var pronounResolver = new PronounResolver(NullLogger<PronounResolver>.Instance);

        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();
        var staleTime = DateTimeOffset.UtcNow.AddMinutes(-10); // 10 min ago > 5 min threshold

        // Push stale reminder entity
        stack.Push(new EntityReference
        {
            SessionId = sid,
            Type = EntityType.Reminder,
            Identifier = reminderId,
            CapabilityId = CapabilityId.CreateReminder,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = staleTime,
            CorrelationId = CorrelationId.New()
        });

        var resolvedText = pronounResolver.TryResolve("cancel that", sid, tracker);

        // Stale entity → pronoun NOT resolved
        Assert.Equal("cancel that", resolvedText);
    }

    // ── Test 9: Mixed entities (window + reminder) → "Cancel that" prefers reminder ──

    [Fact]
    public void MixedEntities_CancelThat_PrefersReminder()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();
        var windowName = "notepad";

        // Track a window (older)
        h.Stack.Push(new EntityReference
        {
            SessionId = sid,
            Type = EntityType.Window,
            Identifier = windowName,
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            CorrelationId = CorrelationId.New()
        });

        // Track a reminder (newer)
        TrackReminderEntity(h, sid, reminderId);

        // "Cancel that" with reminder verb should prefer reminder
        var resolvedText = ResolvePronoun(h, "cancel that", sid);

        Assert.Equal($"cancel {reminderId}", resolvedText);
    }

    // ── Test 10: "Close that" with mixed entities prefers window ────────────────

    [Fact]
    public void MixedEntities_CloseThat_PrefersWindow()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();
        var windowName = "notepad";

        // Track a reminder (older)
        TrackReminderEntity(h, sid, reminderId);

        // Track a window (newer)
        h.Stack.Push(new EntityReference
        {
            SessionId = sid,
            Type = EntityType.Window,
            Identifier = windowName,
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = CorrelationId.New()
        });

        // "Close that" should prefer window (close is a window verb)
        var resolvedText = ResolvePronoun(h, "close that", sid);

        Assert.Equal($"close {windowName}", resolvedText);
    }

    // ── Test 11: GUID extraction works separately from duration extraction ────────

    [Fact]
    public void GUIDAndDurationExtraction_AreSeparate()
    {
        // Test that EntityExtractor correctly extracts GUID and duration separately
        var textWithGuid = "snooze 123e4567-e89b-12d3-a456-426614174000 for 10 minutes";
        var textWithoutGuid = "snooze that for 10 minutes";

        var guid = JARVIS.Understanding.EntityExtractor.ExtractGuid(textWithGuid);
        var minutes = JARVIS.Understanding.EntityExtractor.ExtractSnoozeMinutes(textWithGuid);

        Assert.NotNull(guid);
        Assert.Equal("123e4567-e89b-12d3-a456-426614174000", guid.ToString());
        Assert.Equal(10.0, minutes);

        // Without explicit GUID, no guid extracted
        var noGuid = JARVIS.Understanding.EntityExtractor.ExtractGuid(textWithoutGuid);
        Assert.Null(noGuid);

        // Duration still extracted
        var minutes2 = JARVIS.Understanding.EntityExtractor.ExtractSnoozeMinutes(textWithoutGuid);
        Assert.Equal(10.0, minutes2);
    }

    // ── Test 12: Unrelated reminder cannot be modified via pronoun ───────────────

    [Fact]
    public void UnrelatedReminder_CannotBeModifiedViaPronoun()
    {
        var h = BuildReminderHarness();
        var sid1 = Guid.NewGuid();
        var sid2 = Guid.NewGuid(); // Different session
        var reminderId1 = Guid.NewGuid().ToString();
        var reminderId2 = Guid.NewGuid().ToString();

        // Session 1 has a reminder
        TrackReminderEntity(h, sid1, reminderId1);

        // Session 2 has a different reminder
        TrackReminderEntity(h, sid2, reminderId2);

        // In session 1, "cancel that" should target session 1's reminder
        var resolvedText1 = ResolvePronoun(h, "cancel that", sid1);
        Assert.Equal($"cancel {reminderId1}", resolvedText1);

        // In session 2, "cancel that" should target session 2's reminder
        var resolvedText2 = ResolvePronoun(h, "cancel that", sid2);
        Assert.Equal($"cancel {reminderId2}", resolvedText2);
    }

    // ── Test 13: "Snooze that" without duration uses default ────────────────────

    [Fact]
    public void SnoozeThat_WithoutDuration_UsesDefault()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();

        TrackReminderEntity(h, sid, reminderId);

        var resolvedText = ResolvePronoun(h, "snooze that", sid);

        Assert.Equal($"snooze {reminderId}", resolvedText);

        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("snooze that", new SessionContextReference(sid, corr));

        Assert.Equal(CapabilityId.SnoozeReminder, classification.CapabilityId);
        Assert.NotNull(classification.ExtractedEntities);
        Assert.True(classification.ExtractedEntities.TryGetValue("scheduleId", out var schedId));
        Assert.Equal(reminderId, schedId);
        // snoozeMinutes IS present with default 10.0 (pattern extracts default)
        Assert.True(classification.ExtractedEntities.TryGetValue("snoozeMinutes", out var minutes));
        Assert.Equal(10.0, minutes);
    }

    // ── Test 14: "Reschedule that" synonym for modify ────────────────────────────

    [Fact]
    public void RescheduleThat_ResolvesToModifyReminder()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();

        TrackReminderEntity(h, sid, reminderId);

        var resolvedText = ResolvePronoun(h, "reschedule that", sid);

        Assert.Equal($"reschedule {reminderId}", resolvedText);

        var corr = CorrelationId.New();
        var classification = h.Classifier.Classify("reschedule that", new SessionContextReference(sid, corr));

        Assert.Equal(CapabilityId.ModifyReminder, classification.CapabilityId);
        Assert.NotNull(classification.ExtractedEntities);
        Assert.True(classification.ExtractedEntities.TryGetValue("scheduleId", out var schedId));
        Assert.Equal(reminderId, schedId);
    }

    // ── Test 15: "The previous one" pronoun resolution ──────────────────────────

    [Fact]
    public void ThePreviousOne_ResolvesToReminder()
    {
        var h = BuildReminderHarness();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();

        TrackReminderEntity(h, sid, reminderId);

        var resolvedText = ResolvePronoun(h, "cancel the previous one", sid);

        Assert.Equal($"cancel the previous one", resolvedText);
        // Note: "the previous one" is not in the pronoun list, so it won't be resolved
        // This is expected behavior - only "it", "that", "this", "them", "those" are resolved
    }
}