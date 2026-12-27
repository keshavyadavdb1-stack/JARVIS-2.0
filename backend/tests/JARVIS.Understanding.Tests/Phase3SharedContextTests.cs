using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Phase 3 RC-7: conversation-dependent utterances are classified locally and
/// resolved against the expected entity type without contaminating explicit targets.
/// </summary>
public sealed class Phase3SharedContextTests
{
    private static readonly PronounResolver Resolver = new(NullLogger<PronounResolver>.Instance);

    [Theory]
    [InlineData("what did i ask you just now", false, true)]
    [InlineData("abhi maine tumse kya pucha tha?", false, true)]
    [InlineData("make your previous answer shorter", true, true)]
    [InlineData("explain the second advantage in more detail", true, true)]
    [InlineData("give me an example of that", true, true)]
    [InlineData("now explain it in Hindi", true, true)]
    [InlineData("explain why the sky is blue", false, false)]
    [InlineData("what is the capital of France", false, false)]
    [InlineData("open calculator", false, false)]
    public void ContextPolicy_ClassifiesConversationDependence(string input, bool transform, bool needsPriorTurns)
    {
        Assert.Equal(transform, ConversationContextPolicy.IsConversationalTransform(input));
        Assert.Equal(needsPriorTurns, ConversationContextPolicy.NeedsPriorTurns(input));
    }

    [Theory]
    [InlineData("what did I ask you just now?")]
    [InlineData("Abhi maine tumse kya pucha tha?")]
    [InlineData("Make your previous answer shorter.")]
    [InlineData("Explain the second advantage in more detail.")]
    [InlineData("Give me an example of that.")]
    [InlineData("Now explain it in Hindi.")]
    public async Task Classifier_RoutesConversationDependentTurnsConversationally_WithoutPronounContamination(string input)
    {
        var tracker = new FakeEntityContextTracker();
        var session = Guid.NewGuid();
        tracker.AddEntity(session, @"C:\Users\Synthetic\Temp\report.txt", EntityType.File);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            entityContext: tracker,
            pronounResolver: new PronounResolver(NullLogger<PronounResolver>.Instance));
        var sessionRef = new SessionContextReference(session, CorrelationId.New());

        var result = await classifier.ClassifyAsync(input, sessionRef);

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.Null(result.CapabilityId);
        Assert.False(result.IsAiClassified);
    }

    [Fact]
    public void PronounResolver_ResolvesThatFileByExpectedEntityType()
    {
        var tracker = new FakeEntityContextTracker();
        var sid = Guid.NewGuid();
        tracker.AddEntity(sid, @"C:\Users\Synthetic\Temp\report.txt", EntityType.File);
        tracker.AddEntity(sid, "notepad.exe", EntityType.Window);

        var resolved = Resolver.TryResolve("Tell me the size of that file", sid, tracker);

        Assert.Equal(@"Tell me the size of C:\Users\Synthetic\Temp\report.txt", resolved);
    }

    [Fact]
    public void PronounResolver_ResolvesTheReminderIJustCreated()
    {
        var tracker = new FakeEntityContextTracker();
        var sid = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();
        tracker.AddEntity(sid, reminderId, EntityType.Reminder);

        var resolved = Resolver.TryResolve("Cancel the reminder I just created", sid, tracker);

        Assert.Equal($"Cancel {reminderId}", resolved);
    }

    [Fact]
    public void PronounResolver_DoesNotSubstituteAnotherTypeForMissingFile()
    {
        var tracker = new FakeEntityContextTracker();
        var sid = Guid.NewGuid();
        tracker.AddEntity(sid, "notepad.exe", EntityType.Window);

        var resolved = Resolver.TryResolve("Tell me the size of that file", sid, tracker);

        Assert.Equal("Tell me the size of that file", resolved);
    }

    [Fact]
    public void PronounResolver_LeavesAmbiguousBarePronounUnresolved()
    {
        var tracker = new FakeEntityContextTracker();
        var sid = Guid.NewGuid();
        tracker.AddEntity(sid, @"C:\Users\Synthetic\Temp\report.txt", EntityType.File);
        tracker.AddEntity(sid, "notepad.exe", EntityType.Window);

        var resolved = Resolver.TryResolve("show it", sid, tracker);

        Assert.Equal("show it", resolved);
    }
}
