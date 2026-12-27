using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.ResultIntelligence.Context;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class ContextFollowUpTests
{
    private static ResultReasoningRequest CpuRamRequest(Guid session) =>
        DevFixtures.Request(
            [DevFixtures.Cpu(45), DevFixtures.Memory(6800, 8192)],
            [DevFixtures.Read("R0", CapabilityId.GetCpuInfo), DevFixtures.Read("R1", CapabilityId.GetMemoryInfo),
             DevFixtures.Response("R2", ReasoningRequirementKind.Comparison, "R0", "R1")],
            sessionId: session,
            text: "Tell me which is higher right now, CPU usage or RAM usage.");

    private static FollowUpRequest FollowUp(Guid session, string text, FollowUpKind? kind = null) => new()
    {
        SessionId = session,
        CorrelationId = CorrelationId.New(),
        UserText = text,
        ExplicitKind = kind,
    };

    [Fact]
    public async Task Snapshot_IsStoredAndExplainedLocally()
    {
        var clock = new FakeTimeProvider(DevFixtures.BaseTime);
        var reasoner = DevFixtures.Reasoner(time: clock);
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "Explain that result."));

        Assert.Equal(FollowUpStatus.AnsweredFromSnapshot, outcome.Status);
        Assert.Equal(FollowUpKind.ExplainResult, outcome.Kind);
        Assert.Contains("earlier reading", outcome.DisplayText);
        Assert.Contains("CPU usage: 45 %", outcome.DisplayText);
        Assert.Contains("RAM usage", outcome.DisplayText);
        Assert.Equal(0, outcome.ProviderCalls);
        Assert.Equal(DevFixtures.BaseTime, outcome.SnapshotCapturedAt);
    }

    [Fact]
    public async Task FollowUp_WhichOneIsBetter_ComparesFromSnapshot()
    {
        var reasoner = DevFixtures.Reasoner();
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "Which one is better?"));

        Assert.Equal(FollowUpStatus.AnsweredFromSnapshot, outcome.Status);
        Assert.Contains("lower than", outcome.DisplayText);
        Assert.Equal(0, outcome.ProviderCalls);
    }

    [Fact]
    public async Task FollowUp_Difference_ComputesFromSnapshot()
    {
        var reasoner = DevFixtures.Reasoner();
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "What was the difference?"));

        Assert.Equal(FollowUpStatus.AnsweredFromSnapshot, outcome.Status);
        Assert.Equal(FollowUpKind.Difference, outcome.Kind);
        Assert.Contains("Difference between", outcome.DisplayText);
        Assert.Equal(0, outcome.ProviderCalls);
    }

    [Fact]
    public async Task FollowUp_WhyDidYouSayThat_UsesGroundedFacts()
    {
        var reasoner = DevFixtures.Reasoner();
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "Why did you say that?"));

        Assert.Equal(FollowUpStatus.AnsweredFromSnapshot, outcome.Status);
        Assert.Contains("CPU usage: 45 %", outcome.DisplayText);
        Assert.Contains("based on the measured facts", outcome.DisplayText);
    }

    [Fact]
    public async Task FollowUp_MakePreviousAnswerShorter_UsesBoundedAssistantText()
    {
        var reasoner = DevFixtures.Reasoner(options: new ResultReasoningOptions { ShortenAnswerMaxChars = 80 });
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "Make the previous answer shorter."));

        Assert.Equal(FollowUpStatus.AnsweredFromSnapshot, outcome.Status);
        Assert.Equal(FollowUpKind.ShortenPreviousAnswer, outcome.Kind);
        Assert.True(outcome.DisplayText.Length <= 90);
        Assert.Equal(0, outcome.ProviderCalls);
    }

    [Fact]
    public void FollowUp_MissingPreviousContext_IsExplicit()
    {
        var reasoner = DevFixtures.Reasoner();
        var outcome = reasoner.AnswerFollowUp(FollowUp(Guid.NewGuid(), "Explain that result."));

        Assert.Equal(FollowUpStatus.MissingContext, outcome.Status);
        Assert.Contains("don't have a recent result", outcome.DisplayText);
        Assert.Equal(0, outcome.ProviderCalls);
    }

    [Fact]
    public void FollowUp_WrongSession_IsIsolated()
    {
        var reasoner = DevFixtures.Reasoner();
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var snapshot = reasoner.RecentResults.CreateSnapshot(sessionA,
            [new ResultGrounder(ResultGroundingPolicy.Default, new ResultReasoningOptions(), new FakeTimeProvider(DevFixtures.BaseTime))
                .Ground(DevFixtures.Cpu(45), DevFixtures.BaseTime)],
            [], "answer", DevFixtures.BaseTime);
        reasoner.RecentResults.Store(snapshot);

        Assert.True(reasoner.RecentResults.TryGetLatest(sessionA, DevFixtures.BaseTime, out _));
        Assert.False(reasoner.RecentResults.TryGetLatest(sessionB, DevFixtures.BaseTime, out _));
        var outcome = reasoner.AnswerFollowUp(FollowUp(sessionB, "Explain that result."));
        Assert.Equal(FollowUpStatus.MissingContext, outcome.Status);
    }

    [Fact]
    public async Task FollowUp_ExpiredSnapshot_IsNotReused()
    {
        var clock = new FakeTimeProvider(DevFixtures.BaseTime);
        var options = new ResultReasoningOptions { SnapshotTtl = TimeSpan.FromMinutes(2) };
        var reasoner = DevFixtures.Reasoner(time: clock, options: options);
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        clock.Now = DevFixtures.BaseTime.AddMinutes(5);
        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "Explain that result."));

        Assert.Equal(FollowUpStatus.MissingContext, outcome.Status);
        Assert.Equal(0, reasoner.RecentResults.SnapshotCount);
    }

    [Fact]
    public async Task FollowUp_CurrentValueRequiresLiveRetrieval_NotStaleSnapshot()
    {
        var reasoner = DevFixtures.Reasoner();
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "What is CPU usage right now?"));

        Assert.Equal(FollowUpStatus.RequiresLiveRetrieval, outcome.Status);
        Assert.True(outcome.NeedsLiveRetrieval);
        Assert.Equal(FollowUpKind.CurrentValueRequest, outcome.Kind);
        Assert.DoesNotContain("45", outcome.DisplayText);
        Assert.Equal(0, outcome.ProviderCalls);
    }

    [Fact]
    public async Task FollowUp_StaleSnapshot_IsLabelledWithCaptureTime()
    {
        var clock = new FakeTimeProvider(DevFixtures.BaseTime);
        var options = new ResultReasoningOptions { SnapshotTtl = TimeSpan.FromMinutes(10), FreshnessWindow = TimeSpan.FromMinutes(1) };
        var reasoner = DevFixtures.Reasoner(time: clock, options: options);
        var session = Guid.NewGuid();
        await reasoner.ReasonAsync(CpuRamRequest(session));

        clock.Now = DevFixtures.BaseTime.AddMinutes(5);
        var outcome = reasoner.AnswerFollowUp(FollowUp(session, "Which one is better?"));

        Assert.Equal(FollowUpStatus.AnsweredFromSnapshot, outcome.Status);
        Assert.True(outcome.SnapshotIsStale);
        Assert.Contains("earlier reading at", outcome.DisplayText);
        Assert.Contains("stale", outcome.DisplayText);
    }

    [Fact]
    public void Store_CapacityAndMemoryAreBounded()
    {
        var options = new ResultReasoningOptions { MaxSnapshotsPerSession = 3, MaxSnapshotSessions = 2, SnapshotTtl = TimeSpan.FromMinutes(5) };
        var clock = new FakeTimeProvider(DevFixtures.BaseTime);
        var store = new RecentResultStore(options, clock);
        var grounded = new ResultGrounder(ResultGroundingPolicy.Default, options, clock).Ground(DevFixtures.Cpu(45), DevFixtures.BaseTime);
        for (var i = 0; i < 10; i++)
        {
            var session = i < 6 ? Guid.Parse("00000000-0000-0000-0000-000000000001") : Guid.Parse($"00000000-0000-0000-0000-{i:D12}");
            var snapshot = store.CreateSnapshot(session, [grounded], [], new string('x', 2000), DevFixtures.BaseTime.AddSeconds(i));
            store.Store(snapshot, DevFixtures.BaseTime.AddSeconds(i));
        }
        Assert.True(store.SnapshotCount <= options.MaxSnapshotsPerSession * options.MaxSnapshotSessions);
        Assert.True(store.SessionCount <= options.MaxSnapshotSessions);
        Assert.True(store.EstimatedBytes < 200_000, $"bytes={store.EstimatedBytes}");
    }

    [Fact]
    public void Store_ClearAndRemove_WorkPerSession()
    {
        var store = new RecentResultStore(new ResultReasoningOptions(), new FakeTimeProvider(DevFixtures.BaseTime));
        var grounded = new ResultGrounder(ResultGroundingPolicy.Default, new ResultReasoningOptions(), new FakeTimeProvider(DevFixtures.BaseTime)).Ground(DevFixtures.Cpu(30), DevFixtures.BaseTime);
        var session = Guid.NewGuid();
        store.Store(store.CreateSnapshot(session, [grounded], [], "answer", DevFixtures.BaseTime));
        Assert.Equal(1, store.RemoveSession(session));
        Assert.Equal(0, store.SnapshotCount);
        store.Store(store.CreateSnapshot(session, [grounded], [], "answer", DevFixtures.BaseTime));
        store.ClearAll();
        Assert.Equal(0, store.SessionCount);
        Assert.Equal(0, store.EstimatedBytes);
    }

    [Fact]
    public void CueDetector_RecognizesFollowUpPhrases()
    {
        Assert.Equal(FollowUpKind.ExplainResult, FollowUpIntentDetector.Detect("Explain that result."));
        Assert.Equal(FollowUpKind.WhichIsBetter, FollowUpIntentDetector.Detect("Which one is better?"));
        Assert.Equal(FollowUpKind.Difference, FollowUpIntentDetector.Detect("What was the difference?"));
        Assert.Equal(FollowUpKind.WhyDidYouSayThat, FollowUpIntentDetector.Detect("Why did you say that?"));
        Assert.Equal(FollowUpKind.ShortenPreviousAnswer, FollowUpIntentDetector.Detect("Make the previous answer shorter."));
        Assert.True(FollowUpIntentDetector.RequiresFreshMeasurement("What is CPU usage right now?"));
        Assert.False(FollowUpIntentDetector.RequiresFreshMeasurement("Explain that result."));
    }
}
