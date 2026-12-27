using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Phase4CAdapter;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;
using JARVIS.Understanding;

namespace JARVIS.ResultIntelligence.Tests;

public class Phase4CAdapterTests
{
    private static RequestStructure Structure(params RequestRequirement[] requirements) => new()
    {
        OriginalText = "dev utterance",
        NormalizedText = "dev utterance",
        Requirements = requirements,
    };

    private static RequestRequirement Read(string id, CapabilityId capability, int clause = 0) =>
        new(id, RequestRequirementKind.InformationRead, clause, id, [], capability);

    private static RequestRequirement ResponseReq(string id, RequestRequirementKind kind, string source, params string[] inputs) =>
        new(id, kind, 0, source, inputs);

    [Fact]
    public void Adapter_MapsReadsAndResponseRequirements_AndBindsLinks()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetBatteryInfo),
            ResponseReq("R1", RequestRequirementKind.Assessment, "whether to charge", "R0"));
        var steps = new[] { DevFixtures.Battery(18, false, false) };

        var request = new Phase4CReasoningAdapter().ToReasoningRequest(structure, steps, Guid.NewGuid(), CorrelationId.New());

        Assert.Equal("dev utterance", request.UserRequestText);
        Assert.Equal(2, request.Requirements.Count);
        Assert.Contains(request.Requirements, r => r.Id == "R0" && r.Kind == ReasoningRequirementKind.InformationRead && r.CapabilityId == CapabilityId.GetBatteryInfo);
        var assessment = Assert.Single(request.Requirements, r => r.Id == "R1");
        Assert.Equal(ReasoningRequirementKind.Assessment, assessment.Kind);
        Assert.Equal(new[] { "R0" }, assessment.InputRequirementIds.ToArray());

        var readLink = Assert.Single(request.Links, l => l.RequirementId == "R0");
        Assert.True(readLink.Satisfied);
        Assert.NotNull(readLink.StepResult);
        Assert.Contains(CapabilityId.GetBatteryInfo, readLink.RequiredReadCapabilities);
        var responseLink = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.Contains(CapabilityId.GetBatteryInfo, responseLink.RequiredReadCapabilities);
    }

    [Fact]
    public async Task Adapter_FailedRead_IsNotSatisfiedAndReasonerFabricatesNothing()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetMemoryInfo),
            ResponseReq("R1", RequestRequirementKind.Comparison, "which is higher", "R0"));
        var failed = DevFixtures.Step(CapabilityId.GetMemoryInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "memory sensor unavailable"), index: 0);
        var request = new Phase4CReasoningAdapter().ToReasoningRequest(structure, [failed], Guid.NewGuid(), CorrelationId.New());

        var readLink = Assert.Single(request.Links, l => l.RequirementId == "R0");
        Assert.False(readLink.Satisfied);
        var reasoner = DevFixtures.Reasoner();
        var outcome = await reasoner.ReasonAsync(request);
        Assert.Contains("failed", outcome.DisplayText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("higher than", outcome.DisplayText);
    }

    [Fact]
    public async Task Adapter_ComparisonAnswersLocallyWithBothReads()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo),
            Read("R1", CapabilityId.GetMemoryInfo),
            ResponseReq("R2", RequestRequirementKind.Comparison, "which is higher, CPU or RAM", "R0", "R1"));
        var steps = new[] { DevFixtures.Cpu(45), DevFixtures.Memory(6800, 8192) };
        var request = new Phase4CReasoningAdapter().ToReasoningRequest(structure, steps, Guid.NewGuid(), CorrelationId.New());
        var link = Assert.Single(request.Links, l => l.RequirementId == "R2");
        Assert.Contains(CapabilityId.GetCpuInfo, link.RequiredReadCapabilities);
        Assert.Contains(CapabilityId.GetMemoryInfo, link.RequiredReadCapabilities);

        var generate = CapturingGenerate.Returning("unused");
        var outcome = await DevFixtures.Reasoner(generate).ReasonAsync(request);
        Assert.Equal(0, generate.Invocations);
        Assert.Contains("lower than", outcome.DisplayText);
        Assert.Equal(ReasoningStrategy.LocalDeterministic, outcome.Strategy);
    }

    [Fact]
    public void Adapter_SkipsNonResponseKindsAndMapsAllResponseKinds()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo),
            new RequestRequirement("R1", RequestRequirementKind.Assessment, 0, "a", ["R0"]),
            new RequestRequirement("R2", RequestRequirementKind.Explanation, 0, "e", ["R0"]),
            new RequestRequirement("R3", RequestRequirementKind.Filtering, 0, "f", ["R0"]),
            new RequestRequirement("R4", RequestRequirementKind.Ranking, 0, "r", ["R0"]),
            new RequestRequirement("R5", RequestRequirementKind.Comparison, 0, "c", ["R0", "R0"]),
            new RequestRequirement("R6", RequestRequirementKind.Condition, 0, "cond", []),
            new RequestRequirement("R7", RequestRequirementKind.ExecutableAction, 1, "act", []),
            new RequestRequirement("R8", RequestRequirementKind.Unresolved, 2, "unclear", [], Unresolved: true));

        var request = new Phase4CReasoningAdapter().ToReasoningRequest(structure, [], Guid.NewGuid(), CorrelationId.New());

        Assert.Equal(new[] { "R0", "R1", "R2", "R3", "R4", "R5" }, request.Requirements.Select(r => r.Id).ToArray());
        Assert.Equal(ReasoningRequirementKind.Filtering, request.Requirements.Single(r => r.Id == "R3").Kind);
        Assert.Equal(ReasoningRequirementKind.Ranking, request.Requirements.Single(r => r.Id == "R4").Kind);
    }

    [Fact]
    public async Task Adapter_HandledByCapabilityRanking_IsNotReRanked()
    {
        var structure = Structure(
            Read("R0", CapabilityId.ListProcesses),
            new RequestRequirement("R0.response", RequestRequirementKind.Ranking, 0, "R0", ["R0"], HandledByCapability: true));
        var request = new Phase4CReasoningAdapter().ToReasoningRequest(structure, [DevFixtures.Processes()], Guid.NewGuid(), CorrelationId.New());
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.NoReasoningRequired, outcome.Status);
        Assert.Equal(string.Empty, outcome.DisplayText);
    }

    [Fact]
    public async Task Adapter_ProvisionalParseStructure_Smoke()
    {
        var structure = CompoundCommandParser.ParseStructure("Check my battery and tell me whether I should charge it now.");
        var request = new Phase4CReasoningAdapter().ToReasoningRequest(structure, [DevFixtures.Battery(18, false, false)], Guid.NewGuid(), CorrelationId.New());

        Assert.Equal(structure.OriginalText, request.UserRequestText);
        Assert.All(request.Requirements, r => Assert.True(Enum.IsDefined(r.Kind)));
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.NotNull(outcome);
        Assert.Equal(0, outcome.ProviderCalls);
    }
}
