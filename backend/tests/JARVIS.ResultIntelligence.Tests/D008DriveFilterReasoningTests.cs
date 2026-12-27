using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.ResultIntelligence.Phase4CAdapter;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;
using JARVIS.Understanding;

namespace JARVIS.ResultIntelligence.Tests;

public sealed class D008DriveFilterReasoningTests
{
    private static ReasoningRequirement LabelFilter(string operatorKind, params string[] labels) => new(
        "R1",
        ReasoningRequirementKind.Filtering,
        ["R0"],
        "select requested drives",
        Filter: new ReasoningFilterSpec(
            "drives", "freeGb",
            LabelField: "name",
            LabelOperator: operatorKind == "notin" ? FilterLabelOperator.NotIn : FilterLabelOperator.In,
            Labels: labels,
            ApplyNumeric: false,
            MetricDisplayName: "free space"));

    [Fact]
    public async Task LabelFilter_SelectsDriveRowLocallyWithNoProvider()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request(
            [DevFixtures.Disks()],
            [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), LabelFilter("in", "D:")]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        var fact = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Filter);
        Assert.Contains("D:\\", fact.TextValue);
        Assert.DoesNotContain("C:\\", fact.TextValue);
    }

    [Fact]
    public async Task LabelFilter_NotIn_ExcludesDriveRow()
    {
        var reasoner = DevFixtures.Reasoner(CapturingGenerate.Returning("unused"));
        var request = DevFixtures.Request(
            [DevFixtures.Disks()],
            [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), LabelFilter("notin", "C:")]);

        var outcome = await reasoner.ReasonAsync(request);

        var fact = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Filter);
        Assert.Contains("D:\\", fact.TextValue);
        Assert.DoesNotContain("C:\\", fact.TextValue);
    }

    [Fact]
    public async Task LabelAndNumericFilter_AreBothApplied()
    {
        var reasoner = DevFixtures.Reasoner(CapturingGenerate.Returning("unused"));
        var disks = DevFixtures.Disks(3, null,
            ("C:\\", 500, 120.5, 75.9), ("D:\\", 1000, 310.2, 69.0), ("E:\\", 600, 50, 91.7));
        var requirement = new ReasoningRequirement(
            "R1", ReasoningRequirementKind.Filtering, ["R0"], "C and D drives with at least 200 GB free",
            Filter: new ReasoningFilterSpec(
                "drives", "freeGb", FilterOperator.GreaterOrEqual, 200,
                LabelField: "name", LabelOperator: FilterLabelOperator.In, Labels: ["C:", "D:"],
                ApplyNumeric: true, MetricDisplayName: "free space"));
        var request = DevFixtures.Request([disks], [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), requirement]);

        var outcome = await reasoner.ReasonAsync(request);

        var fact = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Filter);
        Assert.Contains("D:\\", fact.TextValue);
        Assert.DoesNotContain("C:\\", fact.TextValue);
        Assert.DoesNotContain("E:\\", fact.TextValue);
    }

    [Fact]
    public async Task Ranking_RestrictedToRequestedSubset_IgnoresUnrequestedDrive()
    {
        var reasoner = DevFixtures.Reasoner(CapturingGenerate.Returning("unused"));
        var disks = DevFixtures.Disks(3, null,
            ("C:\\", 500, 120.5, 75.9), ("D:\\", 1000, 310.2, 69.0), ("E:\\", 2000, 900.0, 55.0));
        var requirement = new ReasoningRequirement(
            "R1", ReasoningRequirementKind.Ranking, ["R0"], "which of C and D has most free space",
            Filter: new ReasoningFilterSpec(
                "drives", "freeGb",
                LabelField: "name", LabelOperator: FilterLabelOperator.In, Labels: ["C:", "D:"],
                ApplyNumeric: false, MetricDisplayName: "free space"));
        var request = DevFixtures.Request([disks], [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), requirement]);

        var outcome = await reasoner.ReasonAsync(request);

        var ranking = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Ranking);
        Assert.Equal(new[] { "D:\\" }, ranking.Winners!.ToArray());
        Assert.DoesNotContain("E:\\", string.Join(";", ranking.Entries!.Select(entry => entry.Label)));
    }

    [Fact]
    public async Task Comparison_OfTwoRequestedDriveRows_IsLocalAndDeterministic()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var requirement = new ReasoningRequirement(
            "R1", ReasoningRequirementKind.Comparison, ["R0"], "compare C and D free space",
            Filter: new ReasoningFilterSpec(
                "drives", "freeGb",
                LabelField: "name", LabelOperator: FilterLabelOperator.In, Labels: ["C:", "D:"],
                ApplyNumeric: false, MetricDisplayName: "free space"));
        var request = DevFixtures.Request(
            [DevFixtures.Disks()],
            [DevFixtures.Read("R0", CapabilityId.GetDiskInfo), requirement]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        var comparison = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Comparison);
        Assert.Equal("less", comparison.Relation);
        Assert.Contains("C:\\", comparison.Label);
        Assert.Contains("D:\\", comparison.OtherLabel);
    }

    [Fact]
    public void Adapter_PropagatesNumericFilterFromRequestText()
    {
        var structure = CompoundCommandParser.ParseStructure("Show drives with free space over 100 GB");
        var request = new Phase4CReasoningAdapter().ToReasoningRequest(
            structure, [], Guid.NewGuid(), CorrelationId.New());

        var filtering = Assert.Single(request.Requirements, r => r.Kind == ReasoningRequirementKind.Filtering);
        Assert.NotNull(filtering.Filter);
        Assert.Equal("drives", filtering.Filter!.ListField);
        Assert.Equal("freeGb", filtering.Filter.MetricField);
        Assert.Equal(FilterOperator.GreaterThan, filtering.Filter.Operator);
        Assert.Equal(100, filtering.Filter.Threshold);
        Assert.True(filtering.Filter.ApplyNumeric);
    }

    [Fact]
    public void Adapter_PropagatesDriveLabelSelectionFromScopedRead()
    {
        var structure = CompoundCommandParser.ParseStructure("filter drives to only D");
        var request = new Phase4CReasoningAdapter().ToReasoningRequest(
            structure, [], Guid.NewGuid(), CorrelationId.New());

        var filtering = Assert.Single(request.Requirements, r => r.Kind == ReasoningRequirementKind.Filtering);
        Assert.NotNull(filtering.Filter);
        Assert.Equal(FilterLabelOperator.In, filtering.Filter!.LabelOperator);
        Assert.Equal(["D:"], filtering.Filter.Labels!.ToArray());
        Assert.False(filtering.Filter.ApplyNumeric);
    }
}
