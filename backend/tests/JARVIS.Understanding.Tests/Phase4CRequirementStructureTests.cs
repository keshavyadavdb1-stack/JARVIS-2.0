using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Tasks;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>Phase 4C (E1/E4): requirement representation and the requirement/result contract.</summary>
public class Phase4CRequirementStructureTests
{
    private static RequestRequirement Requirement(RequestStructure structure, RequestRequirementKind kind) =>
        Assert.Single(structure.Requirements, requirement => requirement.Kind == kind);

    private static string[] CapabilitiesOf(RequestStructure structure, RequestRequirement requirement) =>
        requirement.InputRequirementIds
            .Select(id => structure.Requirements.Single(item => item.Id == id).CapabilityId?.Value ?? "?")
            .ToArray();

    [Fact]
    public void ComparisonOperands_CreateLinkedReadsForBothSides()
    {
        var structure = CompoundCommandParser.ParseStructure(
            "Tell me which is higher right now CPU usage or RAM usage");

        var comparison = Requirement(structure, RequestRequirementKind.Comparison);
        Assert.False(comparison.Unresolved);
        Assert.Equal(2, comparison.InputRequirementIds.Count);
        Assert.Equal(
            [CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value],
            CapabilitiesOf(structure, comparison));
        Assert.All(comparison.InputRequirementIds, id =>
        {
            var read = structure.Requirements.Single(requirement => requirement.Id == id);
            Assert.Equal(RequestRequirementKind.InformationRead, read.Kind);
            Assert.False(read.Unresolved);
            Assert.NotNull(read.Match);
        });
        Assert.False(structure.HasUnresolvedRequirement);
        Assert.Empty(structure.NegativeConstraints);
    }

    [Theory]
    [InlineData("Tell me which is higher right now CPU usage or RAM usage")]
    [InlineData("CPU aur RAM mein kaun zyada hai")]
    [InlineData("CPU और RAM में कौन ज़्यादा है")]
    public void ComparisonGrammar_WorksAcrossEnglishHindiAndHinglish(string text)
    {
        var structure = CompoundCommandParser.ParseStructure(text);

        var comparison = Requirement(structure, RequestRequirementKind.Comparison);
        Assert.False(comparison.Unresolved);
        Assert.Equal(
            [CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value],
            CapabilitiesOf(structure, comparison).OrderBy(value => value).ToArray());
        var reads = structure.RequiredReads;
        Assert.Equal(2, reads.Count);
        Assert.Equal(2, reads.Select(read => read.CapabilityId).Distinct().Count());
    }

    [Fact]
    public void AssessmentRequirement_LinksToItsBatteryRead()
    {
        var structure = CompoundCommandParser.ParseStructure(
            "Check my battery and tell me whether I should charge it now");

        var read = Assert.Single(structure.RequiredReads);
        Assert.Equal(CapabilityId.GetBatteryInfo, read.CapabilityId);
        var assessment = Requirement(structure, RequestRequirementKind.Assessment);
        Assert.False(assessment.Unresolved);
        Assert.Equal([read.Id], assessment.InputRequirementIds);
        Assert.True(structure.HasAssessment);
        Assert.True(structure.HasResponseRequirements);
    }

    [Fact]
    public void ExplanationFilteringAndRanking_EachLinkToTheirRead()
    {
        var explanationStructure = CompoundCommandParser.ParseStructure("Explain why CPU usage is high");
        var explanation = Requirement(explanationStructure, RequestRequirementKind.Explanation);
        Assert.False(explanation.Unresolved);
        Assert.Equal([CapabilityId.GetCpuInfo.Value], CapabilitiesOf(explanationStructure, explanation));

        var filteringStructure = CompoundCommandParser.ParseStructure("Filter CPU usage over 80");
        var filtering = Requirement(filteringStructure, RequestRequirementKind.Filtering);
        Assert.False(filtering.Unresolved);
        Assert.Equal([CapabilityId.GetCpuInfo.Value], CapabilitiesOf(filteringStructure, filtering));

        var rankingStructure = CompoundCommandParser.ParseStructure("Which drive has the most free storage");
        var ranking = Requirement(rankingStructure, RequestRequirementKind.Ranking);
        Assert.False(ranking.Unresolved);
        Assert.Equal([CapabilityId.GetDiskInfo.Value], CapabilitiesOf(rankingStructure, ranking));
    }

    [Fact]
    public void MultipleRequiredInformationReads_KeepTheirIdentityAndOrder()
    {
        var structure = CompoundCommandParser.ParseStructure(
            "Tell me the time, CPU usage and available RAM together");

        Assert.Equal(
            [CapabilityId.GetCurrentTime.Value, CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value],
            structure.RequiredReads.Select(read => read.CapabilityId?.Value).ToArray());
        Assert.All(structure.RequiredReads, read =>
        {
            Assert.StartsWith("R", read.Id, StringComparison.Ordinal);
            Assert.False(read.Unresolved);
            Assert.NotNull(read.Match);
        });
        Assert.Empty(structure.ResponseRequirements);
    }

    [Fact]
    public void OperandToReadRelationships_LinkAssessmentAndComparisonToDistinctReads()
    {
        var battery = CompoundCommandParser.ParseStructure(
            "Check available RAM and assess whether it is sufficient for multitasking");
        var ramRead = Assert.Single(battery.RequiredReads);
        Assert.Equal(CapabilityId.GetMemoryInfo, ramRead.CapabilityId);
        var assessment = Requirement(battery, RequestRequirementKind.Assessment);
        Assert.Equal([ramRead.Id], assessment.InputRequirementIds);

        var comparisonStructure = CompoundCommandParser.ParseStructure(
            "Tell me which is higher, battery level or CPU usage");
        var comparison = Requirement(comparisonStructure, RequestRequirementKind.Comparison);
        Assert.Equal(
            [CapabilityId.GetBatteryInfo.Value, CapabilityId.GetCpuInfo.Value],
            CapabilitiesOf(comparisonStructure, comparison));
        Assert.Equal(
            [CapabilityId.GetBatteryInfo.Value, CapabilityId.GetCpuInfo.Value],
            comparisonStructure.RequiredReads.Select(read => read.CapabilityId?.Value).ToArray());
    }

    [Fact]
    public void UnresolvedRequirements_AreMarkedNotGuessed()
    {
        var oneOperand = CompoundCommandParser.ParseStructure("Compare CPU usage");
        var comparison = Requirement(oneOperand, RequestRequirementKind.Comparison);
        Assert.True(comparison.Unresolved);
        Assert.True(oneOperand.HasUnresolvedRequirement);

        var noRead = CompoundCommandParser.ParseStructure("Explain why this is happening");
        var explanation = Requirement(noRead, RequestRequirementKind.Explanation);
        Assert.True(explanation.Unresolved);
        Assert.Empty(explanation.InputRequirementIds);

        var unknown = CompoundCommandParser.ParseStructure("Tell me the time and make me a sandwich");
        var unresolved = Requirement(unknown, RequestRequirementKind.Unresolved);
        Assert.True(unresolved.Unresolved);
        Assert.True(unknown.HasUnresolvedClause);
        Assert.Equal([CapabilityId.GetCurrentTime.Value],
            unknown.RequiredReads.Select(read => read.CapabilityId?.Value).ToArray());
    }

    [Fact]
    public void RequirementResultLink_ConnectsRequirementToCompletedTypedResult()
    {
        var structure = CompoundCommandParser.ParseStructure(
            "Check my battery and tell me whether I should charge it now");
        var read = Assert.Single(structure.RequiredReads);
        var result = new StepExecutionResult
        {
            StepIndex = 0,
            CapabilityId = CapabilityId.GetBatteryInfo,
            Status = StepExecutionStatus.Completed,
            CapabilityResult = CapabilityResult.Success(new Dictionary<string, object> { ["ChargePercent"] = 80 })
        };

        var link = RequirementResultLink.Bind(read, [CapabilityId.GetBatteryInfo], 0, result);

        Assert.True(link.Satisfied);
        Assert.Equal(read.Id, link.RequirementId);
        Assert.Equal(RequestRequirementKind.InformationRead, link.Kind);
        Assert.Equal(read.InputRequirementIds, link.InputRequirementIds);
        Assert.Equal([CapabilityId.GetBatteryInfo], link.RequiredReadCapabilities);
        Assert.Equal(0, link.StepIndex);
        Assert.Same(result, link.StepResult);
        Assert.Equal(CapabilityResultOutcome.Success, link.StepResult!.CapabilityResult!.Outcome);
    }

    [Fact]
    public void RequirementResultLink_MissingOrFailedResultCannotSatisfy()
    {
        var structure = CompoundCommandParser.ParseStructure("Check battery");
        var read = Assert.Single(structure.RequiredReads);

        var missing = RequirementResultLink.Bind(read, [CapabilityId.GetBatteryInfo], null, null);
        Assert.False(missing.Satisfied);
        Assert.Null(missing.StepResult);

        var failedOutcome = RequirementResultLink.Bind(read, [CapabilityId.GetBatteryInfo], 0,
            new StepExecutionResult
            {
                StepIndex = 0,
                CapabilityId = CapabilityId.GetBatteryInfo,
                Status = StepExecutionStatus.Completed,
                CapabilityResult = CapabilityResult.Failure(CapabilityFailureCause.Unknown, "read failed")
            });
        Assert.False(failedOutcome.Satisfied);

        var failedStatus = RequirementResultLink.Bind(read, [CapabilityId.GetBatteryInfo], 0,
            new StepExecutionResult
            {
                StepIndex = 0,
                CapabilityId = CapabilityId.GetBatteryInfo,
                Status = StepExecutionStatus.Failed,
                CapabilityResult = CapabilityResult.Success("partial")
            });
        Assert.False(failedStatus.Satisfied);

        var wrongCapability = RequirementResultLink.Bind(read, [CapabilityId.GetBatteryInfo], 0,
            new StepExecutionResult
            {
                StepIndex = 0,
                CapabilityId = CapabilityId.GetCpuInfo,
                Status = StepExecutionStatus.Completed,
                CapabilityResult = CapabilityResult.Success("cpu")
            });
        Assert.False(wrongCapability.Satisfied);
    }
}
