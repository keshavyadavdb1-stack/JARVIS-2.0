using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>Fake tracker that also exposes aged-out entries via IEntityContextAging.</summary>
internal sealed class AgingFakeTracker : IEntityContextTracker, IEntityContextAging
{
    private readonly List<(EntityReference Entity, bool Active)> _entries = [];

    public void Add(Guid sessionId, string identifier, EntityType type, bool active = true) =>
        _entries.Add((new EntityReference
        {
            SessionId = sessionId,
            Type = type,
            Identifier = identifier,
            CapabilityId = CapabilityId.LaunchApplication,
            PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = CorrelationId.New()
        }, active));

    public Task TrackEntityAsync(Guid sessionId, CapabilityId capabilityId, object? outputPayload,
        CorrelationId correlationId, CancellationToken ct = default) => Task.CompletedTask;

    public IReadOnlyList<EntityReference> Query(Guid sessionId, EntityType? typeFilter = null, int limit = 5) =>
        _entries.Where(entry => entry.Active && entry.Entity.SessionId == sessionId)
            .Where(entry => typeFilter is null || entry.Entity.Type == typeFilter)
            .Take(limit).Select(entry => entry.Entity).ToList();

    public IReadOnlyList<EntityReference> QueryIncludingStale(Guid sessionId, EntityType? typeFilter = null, int limit = 5) =>
        _entries.Where(entry => entry.Entity.SessionId == sessionId)
            .Where(entry => typeFilter is null || entry.Entity.Type == typeFilter)
            .Take(limit).Select(entry => entry.Entity).ToList();

    public void ClearSession(Guid sessionId) => _entries.RemoveAll(entry => entry.Entity.SessionId == sessionId);
}

/// <summary>
/// D030 contextual reference intelligence: typed referent resolution, ambiguity, expiry,
/// session isolation, multilingual grammar (English / Hindi / Hinglish), ordinals and plurals,
/// and deterministic targeted clarification without provider calls.
/// </summary>
public sealed class D030ContextualReferenceTests
{
    private static readonly ContextualReferenceResolver Resolver = new();
    private static readonly PronounResolver Pronouns = new(NullLogger<PronounResolver>.Instance);

    private static FakeEntityContextTracker Tracker(params (Guid Session, string Id, EntityType Type)[] entities)
    {
        var tracker = new FakeEntityContextTracker();
        foreach (var (session, id, type) in entities)
            tracker.AddEntity(session, id, type);
        return tracker;
    }

    private static RequestClassifier Classifier(IEntityContextTracker tracker) =>
        new(NullLogger<RequestClassifier>.Instance,
            aiIntent: null, entityContext: tracker, pronounResolver: Pronouns);

    private static Task<ClassificationResult> Classify(RequestClassifier classifier, string text, Guid session) =>
        classifier.ClassifyAsync(text, new SessionContextReference(session, CorrelationId.New()));

    [Fact]
    public void ContextReference_None_IsNotAReference()
    {
        ContextReference none = ContextReference.None;
        Assert.False(none.IsReference);
        Assert.False(none.NeedsClarification);
    }

    // ── 1. Unique compatible referent ─────────────────────────────────────────

    [Fact]
    public void UniqueFileReference_ResolvesToExactIdentity()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\report.txt", EntityType.File));

        var reference = Resolver.Analyze("delete that file", sid, tracker);

        Assert.Equal(ContextReferenceStatus.Resolved, reference.Status);
        Assert.Equal(EntityType.File, reference.ResolvedType);
        Assert.Equal(@"C:\Temp\report.txt", reference.Identifier);
    }

    [Fact]
    public void UniqueFolderReference_HindiAndHinglishResolveToExactIdentity()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\Notes", EntityType.Folder));

        var hindi = Resolver.Analyze("woh folder dikhao", sid, tracker);
        var hinglish = Resolver.Analyze("us folder ko kholo", sid, tracker);
        var wala = Resolver.Analyze("woh wala folder", sid, tracker);

        Assert.Equal(ContextReferenceStatus.Resolved, hindi.Status);
        Assert.Equal(@"C:\Temp\Notes", hindi.Identifier);
        Assert.Equal(ContextReferenceStatus.Resolved, hinglish.Status);
        Assert.Equal(ContextReferenceStatus.Resolved, wala.Status);
    }

    // ── 2. No prior referent → targeted clarification ─────────────────────────

    [Fact]
    public async Task NoPriorReferent_ClassifiesAsTargetedClarification()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker();
        var result = await Classify(Classifier(tracker), "open that folder", sid);

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.Equal(ContextualClarification.IntentName, result.IntentName);
        Assert.Null(result.CapabilityId);
        Assert.False(result.IsAiClassified);
        Assert.Equal("Unresolved", result.ExtractedEntities![ContextualClarification.StatusEntity]);
        Assert.Contains("folder", (string)result.ExtractedEntities[ContextualClarification.QuestionEntity]);
    }

    [Fact]
    public void NoPriorReferent_StatusIsUnresolved()
    {
        var sid = Guid.NewGuid();
        var reference = Resolver.Analyze("what about that file", sid, Tracker());

        Assert.Equal(ContextReferenceStatus.Unresolved, reference.Status);
        Assert.True(reference.NeedsClarification);
        Assert.Contains("don't have a recent file", ContextualClarification.Question(reference));
    }

    // ── 3. Multiple possible referents → bounded, privacy-safe candidates ─────

    [Fact]
    public void MultipleReferents_AreAmbiguousWithBoundedLabels()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker(
            (sid, @"C:\Users\Synthetic\Private\alpha.txt", EntityType.File),
            (sid, @"C:\Users\Synthetic\Private\beta.txt", EntityType.File),
            (sid, @"C:\Users\Synthetic\Private\gamma.txt", EntityType.File),
            (sid, @"C:\Users\Synthetic\Private\delta.txt", EntityType.File));

        var reference = Resolver.Analyze("delete that file", sid, tracker);
        var question = ContextualClarification.Question(reference);

        Assert.Equal(ContextReferenceStatus.Ambiguous, reference.Status);
        Assert.NotEmpty(reference.Candidates);
        Assert.True(reference.Candidates.Count <= ContextualClarification.MaxCandidateLabels);
        Assert.All(reference.Candidates, candidate => Assert.DoesNotContain("Synthetic", candidate.Label));
        Assert.All(reference.Candidates, candidate => Assert.DoesNotContain(@"C:\", candidate.Label));
        Assert.Contains("more than one file", question);
    }

    // ── 4. Wrong entity type ──────────────────────────────────────────────────

    [Fact]
    public void WrongEntityType_IsIncompatibleAndNeverSubstitutesAnotherType()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, "notepad.exe", EntityType.Window));

        var reference = Resolver.Analyze("what about that file", sid, tracker);

        Assert.Equal(ContextReferenceStatus.Incompatible, reference.Status);
        Assert.Null(reference.Identifier);
        Assert.Equal("Tell me the size of that file", Pronouns.TryResolve("Tell me the size of that file", sid, tracker));
    }

    // ── 5. Expired context ────────────────────────────────────────────────────

    [Fact]
    public void ExpiredContext_IsReportedSeparatelyFromMissing()
    {
        var sid = Guid.NewGuid();
        var tracker = new AgingFakeTracker();
        tracker.Add(sid, @"C:\Temp\old.txt", EntityType.File, active: false);

        var reference = Resolver.Analyze("delete that file", sid, tracker);
        var question = ContextualClarification.Question(reference);

        Assert.Equal(ContextReferenceStatus.Expired, reference.Status);
        Assert.Null(reference.Identifier);
        Assert.Contains("expired", question);
    }

    // ── 6. Cross-session isolation ────────────────────────────────────────────

    [Fact]
    public void CrossSessionReference_DoesNotInheritOtherSessionContext()
    {
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var tracker = Tracker((sessionA, @"C:\Temp\a.txt", EntityType.File));

        var reference = Resolver.Analyze("delete that file", sessionB, tracker);

        Assert.Equal(ContextReferenceStatus.Unresolved, reference.Status);
        Assert.Null(reference.Identifier);
    }

    // ── 7. Context reset ──────────────────────────────────────────────────────

    [Fact]
    public void AfterClearSession_ReferenceBecomesUnresolved()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\a.txt", EntityType.File));

        Assert.Equal(ContextReferenceStatus.Resolved, Resolver.Analyze("delete that file", sid, tracker).Status);
        tracker.ClearSession(sid);
        Assert.Equal(ContextReferenceStatus.Unresolved, Resolver.Analyze("delete that file", sid, tracker).Status);
    }

    // ── 8. Explicit target overrides implicit context ─────────────────────────

    [Fact]
    public async Task ExplicitTarget_OverridesTrackedContext()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, "calculator", EntityType.Window));
        var result = await Classify(Classifier(tracker), "close notepad", sid);

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal("notepad", result.ExtractedEntities!["windowPattern"]);
        Assert.NotEqual(ContextualClarification.IntentName, result.IntentName);
    }

    // ── 9-11. English, Hindi and Hinglish reference grammar ───────────────────

    [Theory]
    [InlineData("delete that file", EntityType.File)]
    [InlineData("delete those files", EntityType.File)]
    [InlineData("usko band karo", EntityType.Window)]
    [InlineData("us file ko delete karo", EntityType.File)]
    [InlineData("woh folder dikhao", EntityType.Folder)]
    [InlineData("us application ko minimize karo", EntityType.Window)]
    public void ReferenceGrammar_RecognisesLanguageAndType(string input, EntityType tracked)
    {
        var sid = Guid.NewGuid();
        var identifier = tracked switch
        {
            EntityType.File => @"C:\Temp\single.txt",
            EntityType.Folder => @"C:\Temp\single",
            _ => "notepad.exe"
        };
        var tracker = Tracker((sid, identifier, tracked));

        var reference = Resolver.Analyze(input, sid, tracker);

        Assert.NotEqual(ContextReferenceStatus.None, reference.Status);
        Assert.Contains(tracked, reference.CompatibleTypes);
    }

    [Fact]
    public void ThisWindow_IsForegroundNotBackReference()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, "notepad.exe", EntityType.Window));

        Assert.Equal(ContextReferenceStatus.None, Resolver.Analyze("minimize this window", sid, tracker).Status);
        Assert.Equal(ContextReferenceStatus.None, Resolver.Analyze("close this tab", sid, tracker).Status);
    }

    [Fact]
    public void ReferenceWordsInsidePathsAndQuotes_AreNotReferences()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\a.txt", EntityType.File));

        Assert.Equal(ContextReferenceStatus.None, Resolver.Analyze(@"open C:\that folder\notes.txt", sid, tracker).Status);
        Assert.Equal(ContextReferenceStatus.None, Resolver.Analyze(@"read ""us file.txt""", sid, tracker).Status);
        Assert.Equal(ContextReferenceStatus.None, Resolver.Analyze("what is it", sid, tracker).Status);
    }

    // ── 12. Informational follow-up routing ───────────────────────────────────

    [Fact]
    public async Task InformationalFollowUp_AboutKnownEntity_IsConversationalNotClarification()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\report.txt", EntityType.File));
        var result = await Classify(Classifier(tracker), "what about that file", sid);

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.Null(result.CapabilityId);
        Assert.NotEqual(ContextualClarification.IntentName, result.IntentName);
    }

    [Fact]
    public async Task HinglishInformationalFollowUp_RoutesWithoutClarificationWhenResolved()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\report.txt", EntityType.File));
        var result = await Classify(Classifier(tracker), "us file ke baare mein batao", sid);

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.Null(result.CapabilityId);
        Assert.False(result.IsAiClassified);
    }

    // ── 13-14. Application and window references ──────────────────────────────

    [Fact]
    public async Task PreviousApplicationReference_ResolvesThroughUniqueEntity()
    {
        var sid = Guid.NewGuid();
        // EntityContextTracker records a launched app as both Application and Window.
        var tracker = Tracker((sid, "notepad", EntityType.Window), (sid, "notepad", EntityType.Application));
        var result = await Classify(Classifier(tracker), "close that application", sid);

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.CloseWindow, result.CapabilityId);
        Assert.Equal("notepad", result.ExtractedEntities!["windowPattern"]);
    }

    [Fact]
    public void AmbiguousWindowReference_IsAmbiguousAndPronounResolverDoesNotGuess()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, "notepad", EntityType.Window), (sid, "calculator", EntityType.Window));

        var reference = Resolver.Analyze("minimize that window", sid, tracker);

        Assert.Equal(ContextReferenceStatus.Ambiguous, reference.Status);
        Assert.Equal(2, reference.Candidates.Count);
        Assert.Equal("minimize it", Pronouns.TryResolve("minimize it", sid, tracker));
    }

    // ── 17-18. Plurals and ordinals ───────────────────────────────────────────

    [Fact]
    public void PluralReferences_AreNeverCollapsedToASingleTarget()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\a.txt", EntityType.File), (sid, @"C:\Temp\b.txt", EntityType.File));

        var those = Resolver.Analyze("delete those files", sid, tracker);
        var both = Resolver.Analyze("open both files", sid, tracker);

        Assert.Equal(ContextReferenceStatus.Ambiguous, those.Status);
        Assert.True(those.Plural);
        Assert.Equal(ContextReferenceStatus.Ambiguous, both.Status);
        Assert.True(both.Plural);
        Assert.Null(those.Identifier);
    }

    [Fact]
    public void OrdinalReferences_ResolveOnlyWithOneCandidateOrAsk()
    {
        var sid = Guid.NewGuid();
        var single = Tracker((sid, @"C:\Temp\only.txt", EntityType.File));
        var multiple = Tracker((sid, @"C:\Temp\a.txt", EntityType.File), (sid, @"C:\Temp\b.txt", EntityType.File));

        var resolved = Resolver.Analyze("delete the second one", sid, single);
        var ambiguous = Resolver.Analyze("delete the second one", sid, multiple);
        var hinglish = Resolver.Analyze("dusra wala delete karo", sid, multiple);

        Assert.Equal(ContextReferenceStatus.Resolved, resolved.Status);
        Assert.True(resolved.Ordinal);
        Assert.Equal(ContextReferenceStatus.Ambiguous, ambiguous.Status);
        Assert.Contains("more than one", ContextualClarification.Question(ambiguous));
        Assert.Equal(ContextReferenceStatus.Ambiguous, hinglish.Status);
    }

    [Fact]
    public void OtherOne_ResolvesOnlyWhenExactlyTwoCandidatesExist()
    {
        var sid = Guid.NewGuid();
        var two = Tracker((sid, @"C:\Temp\recent.txt", EntityType.File), (sid, @"C:\Temp\older.txt", EntityType.File));
        var three = Tracker((sid, @"C:\Temp\a.txt", EntityType.File), (sid, @"C:\Temp\b.txt", EntityType.File),
            (sid, @"C:\Temp\c.txt", EntityType.File));

        var other = Resolver.Analyze("delete the other one", sid, two);

        Assert.Equal(ContextReferenceStatus.Resolved, other.Status);
        Assert.Equal(@"C:\Temp\older.txt", other.Identifier);
        Assert.Equal(ContextReferenceStatus.Ambiguous, Resolver.Analyze("delete the other one", sid, three).Status);
    }

    // ── Negative constraints and compounds stay intact ────────────────────────

    [Fact]
    public async Task NegatedReferenceCommand_IsNotTurnedIntoAnAction()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\report.txt", EntityType.File));
        var result = await Classify(Classifier(tracker), "don't delete that file", sid);

        Assert.True(result.CapabilityId is null || result.CapabilityId.Value.IsEmpty);
        Assert.Equal("NegatedCommand", result.IntentName);
    }

    [Fact]
    public void CompoundWithOwnAntecedent_IsNotResolvedFromSessionContext()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\unrelated.txt", EntityType.File));

        var reference = Resolver.Analyze("create a folder X and then delete it", sid, tracker);

        Assert.Equal(ContextReferenceStatus.None, reference.Status);
    }

    // ── Deterministic path — no provider dependency ───────────────────────────

    [Fact]
    public async Task Clarification_IsDeterministicWithoutProvider()
    {
        var sid = Guid.NewGuid();
        var classifier = new RequestClassifier(NullLogger<RequestClassifier>.Instance,
            aiIntent: null, entityContext: Tracker(), pronounResolver: Pronouns);

        var result = await classifier.ClassifyAsync("delete that file", new SessionContextReference(sid, CorrelationId.New()));

        Assert.Equal(ContextualClarification.IntentName, result.IntentName);
        Assert.False(result.IsAiClassified);
        Assert.Equal(0.95, result.Confidence);
    }
}
