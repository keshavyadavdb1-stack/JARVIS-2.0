using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class ResultReasonerLocalTests
{
    [Fact]
    public async Task Comparison_CpuVsRam_IsLocalAndUsesZeroProviderCalls()
    {
        var generate = CapturingGenerate.Returning("should not be used");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request(
            [DevFixtures.Cpu(45), DevFixtures.Memory(6800, 8192)],
            [DevFixtures.Read("R0", CapabilityId.GetCpuInfo), DevFixtures.Read("R1", CapabilityId.GetMemoryInfo),
             DevFixtures.Response("R2", ReasoningRequirementKind.Comparison, "R0", "R1")],
            text: "Tell me which is higher right now, CPU usage or RAM usage.");

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        Assert.Equal(0, outcome.ProviderCalls);
        Assert.False(outcome.UsedProvider);
        Assert.Equal(ReasoningStrategy.LocalDeterministic, outcome.Strategy);
        Assert.Contains("CPU usage (45 %)", outcome.DisplayText);
        Assert.Contains("lower than RAM usage", outcome.DisplayText);
        Assert.Contains("RAM usage", outcome.DisplayText);
        Assert.Contains(outcome.Facts, f => f.Kind == FactKind.Comparison && f.Relation == "less");
    }

    [Fact]
    public async Task AssessmentOnly_CallsProviderAtMostOnce_WithBoundedInternalRequest()
    {
        var generate = CapturingGenerate.Returning("Battery charge is 18% and it is not charging, so charge it soon.");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request(
            [DevFixtures.Battery(18, false, false)],
            [DevFixtures.Read("R0", CapabilityId.GetBatteryInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Assessment, "R0")],
            text: "Check my battery and tell me whether I should charge it now.");

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(1, generate.Invocations);
        Assert.Equal(1, outcome.ProviderCalls);
        Assert.True(outcome.UsedProvider);
        Assert.Equal(ReasoningStrategy.LocalWithBoundedSynthesis, outcome.Strategy);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
        Assert.Contains("Assessment:", outcome.DisplayText);
        Assert.Contains("charge it soon", outcome.DisplayText);

        var sent = Assert.Single(generate.Requests);
        Assert.True(sent.IsInternalTask);
        Assert.False(sent.StreamingEnabled);
        Assert.Equal(GenerationModality.FreeText, sent.Modality);
        Assert.True(sent.MaxTokens <= reasonerOptionsMaxTokens());
        Assert.Equal(JARVIS.Contracts.Interfaces.PrivacyTier.Internal, sent.PrivacyClassification);
        Assert.True(sent.Deadline > TimeSpan.Zero && sent.Deadline <= TimeSpan.FromSeconds(12));
        var item = Assert.Single(sent.Context.Items);
        Assert.Equal(JARVIS.Contracts.Interfaces.ContextItemSource.CurrentTurn, item.Source);
        Assert.Equal(JARVIS.Contracts.Interfaces.PrivacyTier.Internal, item.Sensitivity);
        Assert.Contains("<grounded_data>", item.Content);
        Assert.Contains("untrusted DATA", item.Content);
        Assert.Contains("never invent", item.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("battery", item.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("chargePercent", item.Content);
    }

    private static int reasonerOptionsMaxTokens() => new ResultReasoningOptions().SynthesisMaxTokens;

    [Fact]
    public async Task Ranking_DriveMostFree_IsLocalWithZeroProviderCalls()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request(
            [DevFixtures.Disks()],
            [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Ranking, "R0")],
            text: "Which drive has the most free storage?");

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        Assert.Equal(ReasoningStrategy.LocalDeterministic, outcome.Strategy);
        Assert.Contains("D:\\", outcome.DisplayText);
        Assert.Contains("Ranking:", outcome.DisplayText);
        Assert.Contains("310.2", outcome.DisplayText);
        var ranking = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Ranking);
        Assert.Equal(new[] { "D:\\" }, ranking.Winners);
        Assert.False(ranking.IsStale);
    }

    [Fact]
    public async Task Ranking_Tie_IsExpressedWithoutInventingWinner()
    {
        var reasoner = DevFixtures.Reasoner();
        var request = DevFixtures.Request(
            [DevFixtures.Disks(3, null, ("C:\\", 500, 200, 60), ("D:\\", 1000, 200, 80))],
            [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Ranking, "R0")]);
        var outcome = await reasoner.ReasonAsync(request);

        Assert.Contains("Tied highest", outcome.DisplayText);
        Assert.Contains("C:\\, D:\\", outcome.DisplayText);
    }

    [Fact]
    public async Task Ranking_ProcessesByMemory_IsSensitiveButLocal()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request(
            [DevFixtures.Processes()],
            [DevFixtures.Read("R0", CapabilityId.ListProcesses), DevFixtures.Response("R1", ReasoningRequirementKind.Ranking, "R0")],
            text: "Which application consumes the most RAM?");

        var outcome = await reasoner.ReasonAsync(request);
        Assert.Equal(0, generate.Invocations);
        Assert.Equal("chrome", Assert.Single(outcome.Facts, f => f.Kind == FactKind.Ranking).Winners![0]);
    }

    [Fact]
    public async Task MissingOperand_ReturnsUsefulFactsAndNoFabricatedConclusion()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var failedRam = DevFixtures.Step(CapabilityId.GetMemoryInfo, status: StepExecutionStatus.Failed,
            result: JARVIS.Contracts.Capabilities.CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "memory sensor unavailable"), index: 1);
        var request = DevFixtures.Request(
            [DevFixtures.Cpu(45), failedRam],
            [DevFixtures.Read("R0", CapabilityId.GetCpuInfo), DevFixtures.Read("R1", CapabilityId.GetMemoryInfo),
             DevFixtures.Response("R2", ReasoningRequirementKind.Comparison, "R0", "R1")]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        Assert.Contains("CPU usage: 45 %", outcome.DisplayText);
        Assert.Contains("Memory info failed", outcome.DisplayText);
        Assert.Contains("Comparison", outcome.DisplayText);
        Assert.Contains("unavailable", outcome.DisplayText);
        Assert.DoesNotContain("higher than", outcome.DisplayText);
        Assert.DoesNotContain("lower than", outcome.DisplayText);
        Assert.Contains(outcome.Missing, m => m.CapabilityId == CapabilityId.GetMemoryInfo.Value);
        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
    }

    [Fact]
    public async Task FailedStep_DoesNotBecomeFact_WhileSuccessfulStepsArePreserved()
    {
        var reasoner = DevFixtures.Reasoner();
        var partial = DevFixtures.Step(CapabilityId.ListProcesses, status: StepExecutionStatus.Failed,
            result: JARVIS.Contracts.Capabilities.CapabilityResult.PartialSuccess("some processes were not readable"), index: 1);
        var request = DevFixtures.Request(
            [DevFixtures.Battery(75, true, true), partial],
            [DevFixtures.Read("R0", CapabilityId.GetBatteryInfo), DevFixtures.Read("R1", CapabilityId.ListProcesses),
             DevFixtures.Response("R2", ReasoningRequirementKind.Assessment, "R0", "R1")]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Contains("Battery charge: 75 %", outcome.DisplayText);
        Assert.Contains("only partially completed", outcome.DisplayText);
        Assert.Contains("some processes were not readable", outcome.DisplayText);
        Assert.Contains("The explanation is unavailable right now", outcome.DisplayText);
        Assert.DoesNotContain("MemoryMb", outcome.DisplayText);
    }

    [Fact]
    public async Task UnresolvedRequirement_FailsClosedWithoutProviderCall()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var unresolved = new ReasoningRequirement("R9", ReasoningRequirementKind.Comparison, ["R0", "R1"], "compare something", null, Unresolved: true);
        var request = DevFixtures.Request([DevFixtures.Cpu(20)],
            [DevFixtures.Read("R0", CapabilityId.GetCpuInfo), unresolved]);

        var outcome = await reasoner.ReasonAsync(request);
        Assert.Equal(0, generate.Invocations);
        Assert.Contains("unavailable", outcome.DisplayText);
    }

    [Fact]
    public async Task NoResponseRequirement_DoesNoReasoningAndNoProviderAccess()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request([DevFixtures.Cpu(20)], [DevFixtures.Read("R0", CapabilityId.GetCpuInfo)]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(ResultReasoningStatus.NoReasoningRequired, outcome.Status);
        Assert.Equal(ReasoningStrategy.None, outcome.Strategy);
        Assert.Equal(string.Empty, outcome.DisplayText);
        Assert.Equal(0, generate.Invocations);
    }

    [Fact]
    public async Task Filtering_WithStructuredSpec_FiltersListLocally()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var filterRequirement = new ReasoningRequirement(
            "R1", ReasoningRequirementKind.Filtering, ["R0"], "drives with at least 200 GB free",
            Filter: new ReasoningFilterSpec("drives", "freeGb", FilterOperator.GreaterOrEqual, 200));
        var request = DevFixtures.Request([DevFixtures.Disks()],
            [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), filterRequirement]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        var filter = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Filter);
        Assert.Contains("D:\\", filter.TextValue);
        Assert.DoesNotContain("C:\\", filter.TextValue);
    }

    [Fact]
    public async Task Filtering_WithoutStructuredSpec_IsHonestlyUnsupported()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request([DevFixtures.Disks()],
            [DevFixtures.Read("R0", CapabilityId.GetDiskInfo),
             DevFixtures.Response("R1", ReasoningRequirementKind.Filtering, "R0")]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        Assert.Contains("filtering condition was not specified", outcome.DisplayText);
    }

    [Fact]
    public async Task MultiRead_TimeCpuMemory_AllFactsRendered()
    {
        var reasoner = DevFixtures.Reasoner();
        var time = DevFixtures.Step(CapabilityId.GetCurrentTime, new
        {
            CurrentTimeUtc = "2026-12-17T10:00:00.000Z",
            LocalTime24h = "10:00:00",
            LocalTime12h = "10:00 AM",
            ShortDate = "12/17/2026",
            LongDate = "December 17, 2026",
            DayOfWeek = "Thursday",
            TimezoneName = "UTC",
            UtcOffset = "+00:00",
        }, index: 2);
        var request = DevFixtures.Request(
            [time, DevFixtures.Cpu(31.5), DevFixtures.Memory(6800, 8192)],
            [DevFixtures.Read("R0", CapabilityId.GetCurrentTime), DevFixtures.Read("R1", CapabilityId.GetCpuInfo), DevFixtures.Read("R2", CapabilityId.GetMemoryInfo),
             DevFixtures.Response("R3", ReasoningRequirementKind.Explanation, "R0", "R1", "R2")]);

        var outcome = await reasoner.ReasonAsync(request);
        Assert.Contains("10:00 AM", outcome.DisplayText);
        Assert.Contains("CPU usage: 31.5 %", outcome.DisplayText);
        Assert.Contains("RAM available: 1392 MB", outcome.DisplayText);
        Assert.Contains("The explanation is unavailable right now", outcome.DisplayText);
        Assert.Equal(0, outcome.ProviderCalls);
    }
}
