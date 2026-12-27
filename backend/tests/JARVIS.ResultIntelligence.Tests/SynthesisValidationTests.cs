using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Synthesis;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class SynthesisValidationTests
{
    private static readonly FakeTimeProvider Clock = new(DevFixtures.BaseTime);

    private static GroundedResult Ground(CapabilityId capability, object payload, DateTimeOffset? at = null, StepVerificationStatus verification = StepVerificationStatus.HandlerReported)
    {
        var grounder = new ResultGrounder(ResultGroundingPolicy.Default, new ResultReasoningOptions(), Clock);
        return grounder.Ground(DevFixtures.Step(capability, payload, at: at, verification: verification), DevFixtures.BaseTime);
    }

    private static (GroundedResult[] Grounded, ComputedFact[] Facts) CpuRam(bool stale = false)
    {
        var at = stale ? DevFixtures.BaseTime.AddMinutes(-30) : DevFixtures.BaseTime;
        var cpu = Ground(CapabilityId.GetCpuInfo, new CpuPayload(45.0), at);
        var ram = Ground(CapabilityId.GetMemoryInfo, new MemoryPayload(5120, 8192), at);
        var facts = ResultFactBuilder.BuildMeasurementFacts([cpu, ram], ResultGroundingPolicy.Default).ToList();
        facts.Add(new ComputedFact
        {
            Id = "cmp",
            Kind = FactKind.Comparison,
            Label = "CPU usage",
            NumericValue = 45.0,
            OtherLabel = "RAM usage",
            OtherNumericValue = 62.5,
            Unit = "%",
            Dimension = MeasurementDimension.Percent,
            Relation = "less",
            IsStale = stale,
        });
        return ([cpu, ram], facts.ToArray());
    }

    private static SynthesisValidationResult Validate(string? text, GroundedSynthesisContext context) =>
        new GroundedSynthesisValidator().Validate(text, context);

    [Fact]
    public void ValidGroundedExplanation_IsAccepted()
    {
        var (grounded, facts) = CpuRam();
        var result = Validate("CPU usage is 45% and RAM usage is 62.5%, so RAM usage is under more load than CPU usage.",
            new GroundedSynthesisContext { GroundedResults = grounded, Facts = facts });
        Assert.Equal(SynthesisValidationOutcome.Accepted, result.Outcome);
    }

    [Fact]
    public void ContradictoryNumericClaim_IsRejected()
    {
        var (grounded, facts) = CpuRam();
        var result = Validate("CPU usage is 95% and RAM usage is 62.5%.",
            new GroundedSynthesisContext { GroundedResults = grounded, Facts = facts });
        Assert.Equal(SynthesisValidationOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Violations, v => v.Contains("95"));
    }

    [Fact]
    public void UnitConversion_IsAccepted_ButWrongUnitIsRejected()
    {
        var battery = Ground(CapabilityId.GetBatteryInfo, new BatteryPayload(true, 18, false, false));
        var facts = ResultFactBuilder.BuildMeasurementFacts([battery], ResultGroundingPolicy.Default);
        var context = new GroundedSynthesisContext { GroundedResults = [battery], Facts = facts };

        Assert.Equal(SynthesisValidationOutcome.Accepted, Validate("Battery charge is 18%. Charge it soon.", context).Outcome);
        Assert.Equal(SynthesisValidationOutcome.Accepted, Validate("Battery charge is 18 percent. Charge it soon.", context).Outcome);
        Assert.Equal(SynthesisValidationOutcome.Rejected, Validate("Battery charge is 18 MB.", context).Outcome);
        Assert.Equal(SynthesisValidationOutcome.Rejected, Validate("Battery charge is 81%.", context).Outcome);
    }

    [Fact]
    public void IncorrectComparisonDirection_IsRejected()
    {
        var (grounded, facts) = CpuRam();
        var context = new GroundedSynthesisContext { GroundedResults = grounded, Facts = facts };
        var result = Validate("CPU usage is higher than RAM usage.", context);
        Assert.Equal(SynthesisValidationOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Violations, v => v.Contains("contradicts computed comparison"));
    }

    [Fact]
    public void InventedMeasurement_IsRejected()
    {
        var (grounded, facts) = CpuRam();
        var context = new GroundedSynthesisContext { GroundedResults = grounded, Facts = facts };
        var result = Validate("The fan is spinning at 4200 RPM and CPU temperature is 71 degrees.", context);
        Assert.Equal(SynthesisValidationOutcome.Rejected, result.Outcome);
        Assert.True(result.Violations.Count >= 2);
    }

    [Fact]
    public void FailedResultCannotBeClaimedAsSuccess()
    {
        var failed = new ResultGrounder(ResultGroundingPolicy.Default, new ResultReasoningOptions(), Clock)
            .Ground(DevFixtures.Step(CapabilityId.GetMemoryInfo, status: JARVIS.Contracts.Tasks.StepExecutionStatus.Failed,
                result: JARVIS.Contracts.Capabilities.CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "failed")), DevFixtures.BaseTime);
        var cpu = Ground(CapabilityId.GetCpuInfo, new CpuPayload(45));
        var context = new GroundedSynthesisContext
        {
            GroundedResults = [cpu, failed],
            Facts = ResultFactBuilder.BuildMeasurementFacts([cpu], ResultGroundingPolicy.Default),
            MissingDisclosures = ["Memory info did not return a usable result"],
        };
        Assert.Equal(SynthesisValidationOutcome.Rejected, Validate("Everything succeeded and there are no errors.", context).Outcome);
        Assert.Equal(SynthesisValidationOutcome.Rejected, Validate("All checks succeeded.", context).Outcome);
    }

    [Fact]
    public void ActionClaims_AreRejected()
    {
        var (grounded, facts) = CpuRam();
        var context = new GroundedSynthesisContext { GroundedResults = grounded, Facts = facts };
        var result = Validate("I have opened Notepad for you to help reduce load.", context);
        Assert.Equal(SynthesisValidationOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Violations, v => v.Contains("performed an action"));
    }

    [Fact]
    public void RankingContradiction_IsRejected_CorrectWinnerAccepted()
    {
        var grounder = new ResultGrounder(ResultGroundingPolicy.Default, new ResultReasoningOptions(), Clock);
        var disks = grounder.Ground(DevFixtures.Disks(), DevFixtures.BaseTime);
        var facts = new List<ComputedFact>
        {
            new()
            {
                Id = "rank", Kind = FactKind.Ranking, Label = "free storage", Relation = "descending", Unit = "GB", Dimension = MeasurementDimension.Size,
                Entries = [new("D:\\", 310.2, "GB"), new("C:\\", 120.5, "GB")], Winners = ["D:\\"], Lowest = ["C:\\"],
            },
        };
        var context = new GroundedSynthesisContext { GroundedResults = [disks], Facts = facts };
        var wrong = Validate("Drive C:\\ has the most free storage.", context);
        Assert.Equal(SynthesisValidationOutcome.Rejected, wrong.Outcome);
        Assert.Contains(wrong.Violations, v => v.Contains("contradicts computed ranking"));
        Assert.Equal(SynthesisValidationOutcome.Accepted, Validate("Drive D:\\ has the most free storage.", context).Outcome);
    }

    [Fact]
    public void StalePresentedAsCurrent_IsRejected()
    {
        var (grounded, facts) = CpuRam(stale: true);
        var context = new GroundedSynthesisContext { GroundedResults = grounded, Facts = facts, IsStale = true };
        var result = Validate("CPU usage is currently 45% while RAM usage is 62.5%.", context);
        Assert.Equal(SynthesisValidationOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Violations, v => v.Contains("stale"));
        var okay = Validate("In the earlier reading, CPU usage was 45% and RAM usage was 62.5%.", context);
        Assert.Equal(SynthesisValidationOutcome.Accepted, okay.Outcome);
    }

    [Fact]
    public void MissingDisclosure_IsQualifiedOrRequired()
    {
        var cpu = Ground(CapabilityId.GetCpuInfo, new CpuPayload(45));
        var context = new GroundedSynthesisContext
        {
            GroundedResults = [cpu],
            Facts = ResultFactBuilder.BuildMeasurementFacts([cpu], ResultGroundingPolicy.Default),
            MissingDisclosures = ["Memory info did not return a usable result"],
        };
        var missingNote = Validate("CPU usage is 45%, so the system looks light.", context);
        Assert.Equal(SynthesisValidationOutcome.AcceptedWithQualification, missingNote.Outcome);
        Assert.Contains("Memory info did not return a usable result", missingNote.QualificationText);

        var disclosed = Validate("CPU usage is 45%. Memory info was unavailable, so that part could not be assessed.", context);
        Assert.Equal(SynthesisValidationOutcome.Accepted, disclosed.Outcome);
    }

    [Fact]
    public void EmptyOrMalformedText_IsRejected()
    {
        var (grounded, facts) = CpuRam();
        var context = new GroundedSynthesisContext { GroundedResults = grounded, Facts = facts };
        Assert.Equal(SynthesisValidationOutcome.Rejected, Validate("   ", context).Outcome);
        Assert.Equal(SynthesisValidationOutcome.Rejected, Validate(null, context).Outcome);
    }

    [Fact]
    public void IntegerRoundingOfGroundedValue_IsAccepted()
    {
        var memory = Ground(CapabilityId.GetMemoryInfo, new MemoryPayload(5120, 8192));
        var facts = ResultFactBuilder.BuildMeasurementFacts([memory], ResultGroundingPolicy.Default);
        var context = new GroundedSynthesisContext { GroundedResults = [memory], Facts = facts };
        Assert.Equal(SynthesisValidationOutcome.Accepted, Validate("RAM usage is about 63%.", context).Outcome);
        Assert.Equal(SynthesisValidationOutcome.Accepted, Validate("RAM available is 3072 MB.", context).Outcome);
        Assert.Equal(SynthesisValidationOutcome.Rejected, Validate("RAM available is 3500 MB.", context).Outcome);
    }
}
