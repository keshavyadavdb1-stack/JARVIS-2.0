using JARVIS.ContextService;
using JARVIS.Contracts.Capabilities;
using JARVIS.MemoryAndKnowledge;
using JARVIS.Understanding;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

public sealed class MemoryContextPrivacyTests
{
    [Fact]
    public async Task ImplicitFactRecallRequiresAnActiveMatchingSessionNote()
    {
        using var working = new WorkingMemory();
        var session = Guid.NewGuid();
        working.Push(new WorkingMemoryEntry
        {
            RecordId = Guid.NewGuid(), SessionId = session, IsSessionNote = true, Role = "user",
            Content = "my synthetic test colour is blue", Sensitivity = PrivacyTier.Sensitive,
            CreatedAt = DateTimeOffset.UtcNow, CorrelationId = CorrelationId.New()
        });
        var classifier = new RequestClassifier(NullLogger<RequestClassifier>.Instance, sessionFactTopics: working);
        var context = new SessionContextReference(session, CorrelationId.New());
        const string recall = "what is my synthetic test color?";
        var route = await classifier.ClassifyAsync(recall, context);
        Assert.Equal(CapabilityId.RecallMemory, route.CapabilityId);
        Assert.Equal(true, route.ExtractedEntities!["sessionNotesOnly"]);
        Assert.NotEqual(CapabilityId.RecallMemory, (await classifier.ClassifyAsync(recall,
            context with { SessionId = Guid.NewGuid() })).CapabilityId);
        Assert.NotEqual(CapabilityId.RecallMemory,
            (await classifier.ClassifyAsync("what is my blue?", context)).CapabilityId);
        Assert.Equal(CapabilityId.GetCpuInfo,
            (await classifier.ClassifyAsync("what is my cpu usage", context)).CapabilityId);
        Assert.Equal(CapabilityId.GetBatteryInfo,
            (await classifier.ClassifyAsync("what is my battery level", context)).CapabilityId);
        working.ClearSession(session);
        Assert.NotEqual(CapabilityId.RecallMemory, (await classifier.ClassifyAsync(recall, context)).CapabilityId);
    }

    [Theory]
    [InlineData("Explain why the sky is blue.", PrivacyTier.Sensitive, false)]
    [InlineData("Explain that more simply.", PrivacyTier.Sensitive, true)]
    [InlineData("Explain that more simply.", PrivacyTier.Internal, false)]
    public async Task CloudContext_UsesHistoryOnlyForEligibleFollowUps(
        string input, PrivacyTier tier, bool expectHistory)
    {
        var history = new RecordingHistory();
        var assembler = new ContextAssembler(new NoMemory(), NullLogger<ContextAssembler>.Instance, history);
        var session = Guid.NewGuid();

        var context = await assembler.AssembleAsync(new ContextAssemblyRequest
        {
            CurrentUserInput = input,
            RequestType = ContextRequestType.Conversational,
            SessionId = session,
            CorrelationId = CorrelationId.New(),
            TargetProviderPrivacyTier = tier,
            TokenBudget = 1000
        });

        Assert.False(context.Degraded);
        Assert.Equal(expectHistory, context.Items.Any(item => item.Source == ContextItemSource.RecentTurns));
        if (expectHistory)
        {
            Assert.Equal(session.ToString(), history.Session);
            Assert.Equal(4, history.MaxRows);
            Assert.Equal(800, history.MaxChars);
        }
        else
        {
            Assert.Null(history.Session);
        }
    }

    [Theory]
    [InlineData("Recommend a Thai dinner based on what you know about me.", true)]
    [InlineData("Use what you remember about me.", false)]
    public async Task Personalization_SharesOnlyRelevantLearnedMemory(string input, bool expected)
    {
        var retrieval = new PersonalMemory();
        var assembler = new ContextAssembler(retrieval, NullLogger<ContextAssembler>.Instance);
        var context = await assembler.AssembleAsync(new ContextAssemblyRequest
        {
            CurrentUserInput = input,
            RequestType = ContextRequestType.Conversational,
            SessionId = Guid.NewGuid(),
            CorrelationId = CorrelationId.New(),
            TargetProviderPrivacyTier = PrivacyTier.Sensitive,
            TokenBudget = 1000
        });

        Assert.Equal(expected, retrieval.WasQueried);
        var memories = context.Items.Where(item => item.Source != ContextItemSource.CurrentTurn).ToList();
        if (expected)
            Assert.Equal("User likes Thai food", Assert.Single(memories).Content);
        else
            Assert.Empty(memories);
    }

    private sealed class PersonalMemory : IMemoryRetrieve
    {
        public bool WasQueried { get; private set; }

        public Task<MemoryRetrievalResult> RetrieveAsync(MemoryRetrievalQuery query, CancellationToken ct = default)
        {
            WasQueried = true;
            return Task.FromResult(new MemoryRetrievalResult
            {
                CorrelationId = query.CorrelationId,
                IsPartialSource = false,
                Candidates =
                [
                    Record("Private Thai dinner note", "user:quick-note"),
                    Record("User likes jazz", "session:abc:fact:def"),
                    Record("Restricted Thai dinner", "session:abc:fact:restricted") with
                    { SensitivityClassification = PrivacyTier.CloudExcluded },
                    Record("Malformed Thai dinner", "session:abc:fact:invalid") with
                    { SensitivityClassification = (PrivacyTier)(-1) },
                    Record("User likes Thai food", "session:abc:fact:def"),
                    Record("User likes Thai food", "session:abc:fact:ghi"),
                    Record("Cloud-excluded Thai fact", "session:abc:fact:jkl", PrivacyTier.CloudExcluded)
                ]
            });
        }

        private static MemoryRecord Record(string content, string source, PrivacyTier tier = PrivacyTier.Sensitive) => new()
        {
            RecordId = Guid.NewGuid(),
            RecordType = MemoryRecordType.ExplicitPreference,
            Content = content,
            SensitivityClassification = tier,
            ProvenanceSource = source,
            Confidence = 1.0,
            CreatedAt = DateTimeOffset.UtcNow,
            LastConfirmedAt = DateTimeOffset.UtcNow
        };
    }

    private sealed class NoMemory : IMemoryRetrieve
    {
        public Task<MemoryRetrievalResult> RetrieveAsync(MemoryRetrievalQuery query, CancellationToken ct = default)
            => throw new InvalidOperationException("These requests should never query durable memory.");
    }

    private sealed class RecordingHistory : IConversationContextBuilder
    {
        public string? Session { get; private set; }
        public int MaxRows { get; private set; }
        public int MaxChars { get; private set; }

        public Task<string> BuildContextAsync(string sessionId, int maxTurns = 10, int maxChars = 2000,
            CancellationToken ct = default)
        {
            Session = sessionId;
            MaxRows = maxTurns;
            MaxChars = maxChars;
            return Task.FromResult("[JARVIS]: Short sample history.");
        }
    }
}
