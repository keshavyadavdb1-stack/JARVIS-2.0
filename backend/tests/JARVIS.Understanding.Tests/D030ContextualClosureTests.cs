using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// D030 closure: a resolved folder reference reaches the existing CAP-SYS-010 folder contract,
/// multiple candidates clarify, the other of two applications resolves as a selection, and a
/// Hinglish pronoun close resolves to CloseWindow through session context.
/// </summary>
public sealed class D030ContextualClosureTests
{
    private static RequestClassifier Classifier(IEntityContextTracker tracker) =>
        new(NullLogger<RequestClassifier>.Instance, aiIntent: null, entityContext: tracker,
            pronounResolver: new PronounResolver(NullLogger<PronounResolver>.Instance));

    private static FakeEntityContextTracker Tracker(params (Guid Session, string Id, EntityType Type)[] entities)
    {
        var tracker = new FakeEntityContextTracker();
        foreach (var (session, id, type) in entities) tracker.AddEntity(session, id, type);
        return tracker;
    }

    private static Task<ClassificationResult> Classify(RequestClassifier classifier, string text, Guid session) =>
        classifier.ClassifyAsync(text, new SessionContextReference(session, CorrelationId.New()));

    [Fact]
    public async Task ResolvedFolder_OpenThatFolder_MapsToExistingFolderCapability()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\Notes", EntityType.Folder));

        var result = await Classify(Classifier(tracker), "Open that folder.", sid);

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.IntelligentSystemControl, result.CapabilityId);
        Assert.Equal("open folder C:\\Temp\\Notes", result.ExtractedEntities!["Query"]);
    }

    [Fact]
    public async Task ResolvedFolder_OpenTheSecondOne_MapsToExistingFolderCapability()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\Only", EntityType.Folder));

        var result = await Classify(Classifier(tracker), "Open the second one.", sid);

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.IntelligentSystemControl, result.CapabilityId);
        Assert.Equal("open folder C:\\Temp\\Only", result.ExtractedEntities!["Query"]);
    }

    [Fact]
    public async Task MultipleFolders_OpenThatFolder_IsAmbiguousClarification()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, @"C:\Temp\One", EntityType.Folder), (sid, @"C:\Temp\Two", EntityType.Folder));

        var result = await Classify(Classifier(tracker), "Open that folder.", sid);

        Assert.Equal(ContextualClarification.IntentName, result.IntentName);
        Assert.Equal("Ambiguous", result.ExtractedEntities![ContextualClarification.StatusEntity]);
        Assert.Null(result.CapabilityId);
    }

    [Fact]
    public async Task OtherApplication_WithTwoCandidates_ResolvesAsSelection()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, "notepad", EntityType.Window), (sid, "calculator", EntityType.Window));

        var result = await Classify(Classifier(tracker), "No, I meant the other application.", sid);

        Assert.Equal(ContextualResolution.IntentName, result.IntentName);
        Assert.Equal("calculator", result.ExtractedEntities![ContextualResolution.LabelEntity]);
        Assert.Null(result.CapabilityId);
        Assert.False(result.IsAiClassified);
    }

    [Fact]
    public async Task OtherApplication_WithThreeCandidates_IsAmbiguousClarification()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, "notepad", EntityType.Window), (sid, "calculator", EntityType.Window),
            (sid, "paint", EntityType.Window));

        var result = await Classify(Classifier(tracker), "No, I meant the other application.", sid);

        Assert.Equal(ContextualClarification.IntentName, result.IntentName);
        Assert.Equal("Ambiguous", result.ExtractedEntities![ContextualClarification.StatusEntity]);
    }

    [Fact]
    public async Task HinglishUskoClose_ResolvesThroughSessionContext()
    {
        var sid = Guid.NewGuid();
        var tracker = Tracker((sid, "notepad", EntityType.Window));

        var result = await Classify(Classifier(tracker), "Ab usko band kar do.", sid);

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.CloseWindow, result.CapabilityId);
        Assert.Equal("notepad", ((string)result.ExtractedEntities!["windowPattern"]).ToLowerInvariant());
    }
}
