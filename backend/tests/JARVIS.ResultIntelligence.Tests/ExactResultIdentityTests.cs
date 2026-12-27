using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Phase4CAdapter;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;
using JARVIS.Understanding;

namespace JARVIS.ResultIntelligence.Tests;

public class ExactResultIdentityTests
{
    private static RequestRequirement Read(string id, CapabilityId capability, int clause = 0, Dictionary<string, object>? entities = null) =>
        new(id, RequestRequirementKind.InformationRead, clause, id, [], capability,
            entities is null ? null : new DeterministicMatch("Read", capability, entities));

    private static RequestRequirement Response(string id, RequestRequirementKind kind, int clause, params string[] inputs) =>
        new(id, kind, clause, id, inputs);

    private static RequestStructure Structure(params RequestRequirement[] requirements) => new()
    {
        OriginalText = "dev identity request",
        NormalizedText = "dev identity request",
        Requirements = requirements,
    };

    private static ResultReasoningRequest Adapt(RequestStructure structure, params StepExecutionResult[] steps) =>
        new Phase4CReasoningAdapter().ToReasoningRequest(structure, steps, Guid.NewGuid(), CorrelationId.New());

    [Fact]
    public void SameCapability_DifferentApplicationTargets_BindsEachRequirementToItsTarget()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0, new() { ["appIdentifier"] = "notepad" }),
            Read("R1", CapabilityId.GetCpuInfo, 1, new() { ["appIdentifier"] = "chrome" }),
            Response("R2", RequestRequirementKind.Comparison, 2, "R0", "R1"));
        var alpha = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(11.5), 0,
            resolvedArgs: new Dictionary<string, object> { ["appIdentifier"] = "notepad.exe" });
        var beta = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(77.25), 1,
            resolvedArgs: new Dictionary<string, object> { ["appIdentifier"] = "chrome" });

        var request = Adapt(structure, beta, alpha);

        var r0 = Assert.Single(request.Links, l => l.RequirementId == "R0");
        var r1 = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.Equal(0, r0.StepResult!.StepIndex);
        Assert.Equal(1, r1.StepResult!.StepIndex);
        Assert.True(r0.Satisfied);
        Assert.True(r1.Satisfied);
    }

    [Fact]
    public void SameCapability_DifferentDrives_KeepsOperandIdentityAndOrder()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetDiskInfo, 0, new() { ["drive"] = "C:" }),
            Read("R1", CapabilityId.GetDiskInfo, 1, new() { ["drive"] = "D:" }),
            Response("R2", RequestRequirementKind.Explanation, 2, "R0", "R1"));
        var cStep = DevFixtures.Step(CapabilityId.GetDiskInfo, new DiskPayload([new DrivePayload("C:\\", 500, 120, 70)]), 0,
            resolvedArgs: new Dictionary<string, object> { ["drive"] = "C:" });
        var dStep = DevFixtures.Step(CapabilityId.GetDiskInfo, new DiskPayload([new DrivePayload("D:\\", 1000, 310, 60)]), 1,
            resolvedArgs: new Dictionary<string, object> { ["drive"] = "D:" });

        var request = Adapt(structure, dStep, cStep);
        var r0 = Assert.Single(request.Links, l => l.RequirementId == "R0");
        var r1 = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.Equal(0, r0.StepResult!.StepIndex);
        Assert.Equal(1, r1.StepResult!.StepIndex);
        Assert.True(r0.Satisfied);
        Assert.True(r1.Satisfied);
    }

    [Fact]
    public async Task SameCapability_DifferentDrives_WrongTargetIsNeverSubstituted()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetDiskInfo, 0, new() { ["drive"] = "C:" }),
            Read("R1", CapabilityId.GetDiskInfo, 1, new() { ["drive"] = "D:" }),
            Response("R2", RequestRequirementKind.Explanation, 2, "R0", "R1"));
        var cStep = DevFixtures.Step(CapabilityId.GetDiskInfo, new DiskPayload([new DrivePayload("C:\\", 500, 120, 70)]), 0,
            resolvedArgs: new Dictionary<string, object> { ["drive"] = "C:" });
        var unrelated = DevFixtures.Step(CapabilityId.GetDiskInfo, new DiskPayload([new DrivePayload("E:\\", 2000, 900, 10)]), 1,
            resolvedArgs: new Dictionary<string, object> { ["drive"] = "E:" });

        var request = Adapt(structure, cStep, unrelated);
        var r1 = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.Null(r1.StepResult);
        Assert.False(r1.Satisfied);
        Assert.Equal("no executed step matches the required target", r1.AssociationReason);
    }

    [Fact]
    public void SameCapability_ExecutedMultipleTimes_BindsByClauseIdentity()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Read("R1", CapabilityId.GetCpuInfo, 1));
        var first = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(11.5), 0);
        var second = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(77.25), 1);

        var request = Adapt(structure, second, first);
        Assert.Equal(0, Assert.Single(request.Links, l => l.RequirementId == "R0").StepResult!.StepIndex);
        Assert.Equal(1, Assert.Single(request.Links, l => l.RequirementId == "R1").StepResult!.StepIndex);
        Assert.Equal(11.5, Assert.Single(request.Links, l => l.RequirementId == "R0").StepResult!.CapabilityResult!
            .OutputPayload is CpuPayload p0 ? p0.cpuUsagePercent : 0);
        Assert.Equal(77.25, Assert.Single(request.Links, l => l.RequirementId == "R1").StepResult!.CapabilityResult!
            .OutputPayload is CpuPayload p1 ? p1.cpuUsagePercent : 0);
    }

    [Fact]
    public async Task OneCompletedAndOneFailedStep_AssociatesEachAndPreservesPartialFacts()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetMemoryInfo, 0),
            Read("R1", CapabilityId.GetMemoryInfo, 1),
            Response("R2", RequestRequirementKind.Comparison, 2, "R0", "R1"));
        var ok = DevFixtures.Step(CapabilityId.GetMemoryInfo, new MemoryPayload(6800, 8192), 0);
        var failed = DevFixtures.Step(CapabilityId.GetMemoryInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "memory sensor offline"), index: 1);

        var request = Adapt(structure, ok, failed);
        var r0 = Assert.Single(request.Links, l => l.RequirementId == "R0");
        var r1 = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.True(r0.Satisfied);
        Assert.False(r1.Satisfied);
        Assert.Equal(1, r1.StepResult!.StepIndex);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Contains("RAM used: 6800 MB", outcome.DisplayText);
        Assert.DoesNotContain("higher than", outcome.DisplayText);
        Assert.DoesNotContain("lower than", outcome.DisplayText);
    }

    [Fact]
    public async Task MissingLinkedResult_DoesNotReuseUnrelatedSuccessfulResult()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetMemoryInfo, 0),
            Read("R1", CapabilityId.GetMemoryInfo, 1, new() { ["path"] = "D:\\missing.txt" }),
            Response("R2", RequestRequirementKind.Explanation, 2, "R0", "R1"));
        var unrelated = DevFixtures.Step(CapabilityId.GetMemoryInfo, new MemoryPayload(1024, 8192), 0);

        var request = Adapt(structure, unrelated);
        var r1 = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.Null(r1.StepResult);
        Assert.False(r1.Satisfied);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Contains(outcome.Missing, m => m.CapabilityId == CapabilityId.GetMemoryInfo.Value);
        Assert.Contains(outcome.Missing, m => m.Reason.Contains("target", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("RAM used: 1024 MB", outcome.Facts.Where(f => f.Label == "RAM used").Skip(1).Select(f => f.TextValue ?? string.Empty));
    }

    [Fact]
    public void TwoIdenticalCapabilityResults_DifferentStepIdentities_AreDistinguishedByOrder()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Read("R1", CapabilityId.GetCpuInfo, 1));
        var low = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(11.5), 5);
        var high = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(77.25), 6);

        var request = Adapt(structure, high, low);
        Assert.Equal(5, Assert.Single(request.Links, l => l.RequirementId == "R0").StepIndex);
        Assert.Equal(6, Assert.Single(request.Links, l => l.RequirementId == "R1").StepIndex);
    }

    [Fact]
    public void ReversedResultOrdering_AssociatesByStepIdentityNotArrayOrder()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 5),
            Read("R1", CapabilityId.GetCpuInfo, 6));
        var step5 = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(22.5), 5);
        var step6 = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(88.75), 6);

        var request = Adapt(structure, step6, step5);
        Assert.Equal(5, Assert.Single(request.Links, l => l.RequirementId == "R0").StepResult!.StepIndex);
        Assert.Equal(6, Assert.Single(request.Links, l => l.RequirementId == "R1").StepResult!.StepIndex);
    }

    [Fact]
    public async Task RepeatedRequests_WithDifferentMeasurements_UseEachRequestsOwnValues()
    {
        var reasoner = DevFixtures.Reasoner();
        var session = Guid.NewGuid();
        var first = DevFixtures.Request(
            [DevFixtures.Cpu(12.5)],
            [DevFixtures.Read("R0", CapabilityId.GetCpuInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Explanation, "R0")],
            sessionId: session);
        var second = DevFixtures.Request(
            [DevFixtures.Cpu(87.5)],
            [DevFixtures.Read("R0", CapabilityId.GetCpuInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Explanation, "R0")],
            sessionId: session);

        var firstOutcome = await reasoner.ReasonAsync(first);
        var secondOutcome = await reasoner.ReasonAsync(second);

        Assert.Contains("CPU usage: 12.5 %", firstOutcome.DisplayText);
        Assert.DoesNotContain("87.5", firstOutcome.DisplayText);
        Assert.Contains("CPU usage: 87.5 %", secondOutcome.DisplayText);
        Assert.DoesNotContain("12.5", secondOutcome.DisplayText);
    }

    [Fact]
    public void MultipleClausesSharingCapability_EachClauseGetsItsOwnStep()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Read("R1", CapabilityId.GetCpuInfo, 1),
            Response("R2", RequestRequirementKind.Explanation, 2, "R0"),
            Response("R3", RequestRequirementKind.Explanation, 3, "R1"));
        var first = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(15.5), 0);
        var second = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(64.5), 1);

        var request = Adapt(structure, second, first);
        var r2 = Assert.Single(request.Links, l => l.RequirementId == "R2");
        var r3 = Assert.Single(request.Links, l => l.RequirementId == "R3");
        Assert.Equal(0, r2.StepIndex);
        Assert.Equal(1, r3.StepIndex);
        Assert.Equal(new[] { CapabilityId.GetCpuInfo }, r2.RequiredReadCapabilities.ToArray());
    }

    [Fact]
    public async Task LegitimateReuse_OfOneVerifiedResult_ForSameRequirement()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetDiskInfo, 0),
            Response("R1", RequestRequirementKind.Ranking, 1, "R0"),
            Response("R2", RequestRequirementKind.Ranking, 2, "R0"));
        var step = DevFixtures.Disks();

        var request = Adapt(structure, step);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.Completed, outcome.Status);
        Assert.Contains(outcome.Facts, f => f.Kind == FactKind.Ranking);
    }

    [Fact]
    public void IncorrectReuse_SameResultIsNotBoundToDistinctTarget()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetDiskInfo, 0, new() { ["drive"] = "C:" }),
            Read("R1", CapabilityId.GetDiskInfo, 1, new() { ["drive"] = "D:" }));
        var cOnly = DevFixtures.Step(CapabilityId.GetDiskInfo, new DiskPayload([new DrivePayload("C:\\", 500, 120, 70)]), 0,
            resolvedArgs: new Dictionary<string, object> { ["drive"] = "C:" });

        var request = Adapt(structure, cOnly);
        var r0 = Assert.Single(request.Links, l => l.RequirementId == "R0");
        var r1 = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.Equal(0, r0.StepResult!.StepIndex);
        Assert.Null(r1.StepResult);
        Assert.False(r1.Satisfied);
    }

    [Fact]
    public async Task AmbiguousAssociation_IsReportedAsMissingNotGuessed()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 2),
            Response("R1", RequestRequirementKind.Explanation, 3, "R0"));
        var first = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(11.5), 0);
        var second = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(77.25), 1);

        var request = Adapt(structure, first, second);
        var link = Assert.Single(request.Links, l => l.RequirementId == "R0");
        Assert.Null(link.StepResult);
        Assert.False(link.Satisfied);
        Assert.Contains("ambiguous", link.AssociationReason);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Contains(outcome.Missing, m => m.Reason.Contains("ambiguous", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WrongCapabilityResult_IsNotUsedAsOperand()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetMemoryInfo, 0),
            Response("R1", RequestRequirementKind.Explanation, 1, "R0"));
        var cpu = DevFixtures.Cpu(45);

        var request = Adapt(structure, cpu);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Contains(outcome.Missing, m => m.CapabilityId == CapabilityId.GetMemoryInfo.Value);
        Assert.DoesNotContain("CPU usage: 45 %", outcome.DisplayText);
    }

    [Fact]
    public async Task ExactLinkedFailedStep_DoesNotFallBackToSuccessfulSameCapability()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Response("R1", RequestRequirementKind.Explanation, 1, "R0"));
        var failed = DevFixtures.Step(CapabilityId.GetCpuInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "cpu sensor offline"), index: 0);
        var other = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(91.5), 4);

        var request = Adapt(structure, failed, other);
        var link = Assert.Single(request.Links, l => l.RequirementId == "R0");
        Assert.Equal(0, link.StepResult!.StepIndex);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Contains(outcome.Missing, m => m.Reason.Contains("failed", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("91.5", outcome.DisplayText);
    }

    [Fact]
    public async Task StaleLinkedResult_IsUsedAndFlagged_NotReplacedByFreshSameCapability()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Response("R1", RequestRequirementKind.Explanation, 1, "R0"));
        var stale = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(12.5), 0, DevFixtures.BaseTime.AddMinutes(-30));
        var freshOther = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(99.5), 7);

        var request = Adapt(structure, stale, freshOther);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Contains("CPU usage: 12.5 %", outcome.DisplayText);
        Assert.DoesNotContain("99.5", outcome.DisplayText);
        Assert.Contains(outcome.Facts, f => f.Label == "CPU usage" && f.IsStale);
    }

    [Fact]
    public async Task MissingOperand_InComparison_UsesMissingInformationOnly_AndPreservesKnownFacts()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Read("R1", CapabilityId.GetMemoryInfo, 1),
            Response("R2", RequestRequirementKind.Comparison, 2, "R0", "R1"));
        var cpu = DevFixtures.Cpu(45);
        var failed = DevFixtures.Step(CapabilityId.GetMemoryInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "memory sensor offline"), index: 1);

        var request = Adapt(structure, cpu, failed);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);

        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Contains("CPU usage: 45 %", outcome.DisplayText);
        Assert.DoesNotContain("higher than", outcome.DisplayText);
        Assert.DoesNotContain("lower than", outcome.DisplayText);
        Assert.DoesNotContain(outcome.Facts, f => f.Kind == FactKind.Comparison);
        Assert.Contains(outcome.Missing, m => m.CapabilityId == CapabilityId.GetMemoryInfo.Value);
    }

    [Fact]
    public async Task PartialSuccess_PreservesIndependentValidConclusion_WhileFlaggingIncompleteRequirement()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Read("R1", CapabilityId.GetMemoryInfo, 1),
            Read("R2", CapabilityId.GetDiskInfo, 2),
            Response("R3", RequestRequirementKind.Comparison, 3, "R0", "R1"),
            Response("R4", RequestRequirementKind.Explanation, 4, "R2"));
        var cpu = DevFixtures.Cpu(45);
        var mem = DevFixtures.Memory(6800, 8192);
        var failedDisk = DevFixtures.Step(CapabilityId.GetDiskInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "disk counter unavailable"), index: 2);

        var request = Adapt(structure, cpu, mem, failedDisk);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);

        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Contains(outcome.Facts, f => f.Kind == FactKind.Comparison);
        Assert.Contains("lower than RAM usage", outcome.DisplayText);
    }

    [Fact]
    public async Task NoValidResults_ReportsMissingInformationOnly_WithNoFabricatedConclusion()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetDiskInfo, 0),
            Response("R1", RequestRequirementKind.Ranking, 1, "R0"));
        var failed = DevFixtures.Step(CapabilityId.GetDiskInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "disk counter unavailable"), index: 0);

        var request = Adapt(structure, failed);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);

        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.Equal(0, outcome.ProviderCalls);
        Assert.Contains("no rankable list was available", outcome.DisplayText);
        Assert.DoesNotContain("310.2", outcome.DisplayText);
    }

    [Fact]
    public async Task MultipleOperandsSharingCapability_ResolveExactLinkedStepsInOrder()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Read("R1", CapabilityId.GetCpuInfo, 1),
            Response("R2", RequestRequirementKind.Comparison, 2, "R0", "R1"));
        var low = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(21.5), 0);
        var high = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(68.5), 1);

        var request = Adapt(structure, high, low);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);

        Assert.Equal(ResultReasoningStatus.Completed, outcome.Status);
        Assert.Contains("CPU usage (21.5 %)", outcome.DisplayText);
        Assert.Contains("lower than", outcome.DisplayText);
        Assert.Contains("CPU usage (68.5 %)", outcome.DisplayText);
        var comparison = Assert.Single(outcome.Facts, f => f.Kind == FactKind.Comparison);
        Assert.Equal(21.5, comparison.NumericValue);
        Assert.Equal(68.5, comparison.OtherNumericValue);
    }

    [Fact]
    public async Task ExactLinkToDifferentStepIdentity_IsNotSatisfiedByLookalikeStep()
    {
        var step = DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(33.5), 0);
        var linkStep = step with { StepId = "step-other" };
        var request = new ResultReasoningRequest
        {
            CorrelationId = CorrelationId.New(),
            UserRequestText = "explain cpu",
            StepResults = [step],
            Requirements =
            [
                DevFixtures.Read("R0", CapabilityId.GetCpuInfo),
                DevFixtures.Response("R1", ReasoningRequirementKind.Explanation, "R0"),
            ],
            Links =
            [
                new RequirementResultLinkView("R0", ReasoningRequirementKind.InformationRead, [], [CapabilityId.GetCpuInfo], 0, linkStep, true),
                new RequirementResultLinkView("R1", ReasoningRequirementKind.Explanation, ["R0"], [CapabilityId.GetCpuInfo], 0, linkStep, true),
            ],
        };

        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.Equal(ResultReasoningStatus.MissingInformationOnly, outcome.Status);
        Assert.DoesNotContain("33.5", outcome.DisplayText);
    }

    [Fact]
    public async Task SameClauseDuplicateReadRequirements_MayReuseOneMeasurement()
    {
        var structure = Structure(
            Read("R0", CapabilityId.GetCpuInfo, 0),
            Read("R1", CapabilityId.GetCpuInfo, 0),
            Response("R2", RequestRequirementKind.Comparison, 0, "R0", "R1"));
        var step = DevFixtures.Cpu(52.5);

        var request = Adapt(structure, step);
        var r0 = Assert.Single(request.Links, l => l.RequirementId == "R0");
        var r1 = Assert.Single(request.Links, l => l.RequirementId == "R1");
        Assert.Equal(0, r0.StepResult!.StepIndex);
        Assert.Equal(0, r1.StepResult!.StepIndex);
        var outcome = await DevFixtures.Reasoner().ReasonAsync(request);
        Assert.DoesNotContain("greater than", outcome.DisplayText);
        Assert.DoesNotContain("lower than", outcome.DisplayText);
    }
}
