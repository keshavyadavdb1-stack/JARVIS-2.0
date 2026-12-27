using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class GroundingTests
{
    private static ResultGrounder Grounder(ResultReasoningOptions? options = null, ResultGroundingPolicy? policy = null)
        => new(policy ?? ResultGroundingPolicy.Default, options ?? new ResultReasoningOptions(), new FakeTimeProvider(DevFixtures.BaseTime));

    [Fact]
    public void ValidCpuResult_IsGroundedWithWhitelistedField()
    {
        var grounded = Grounder().Ground(DevFixtures.Cpu(45.0), DevFixtures.BaseTime);

        Assert.Equal(GroundedOutcomeStatus.Success, grounded.Outcome);
        Assert.True(grounded.EligibleForReasoning);
        Assert.True(grounded.EligibleForCloud);
        Assert.Equal(PrivacyTier.Internal, grounded.Sensitivity);
        var field = Assert.Single(grounded.Fields);
        Assert.Equal("cpuUsagePercent", field.Name);
        Assert.Equal(45.0, field.Number);
        Assert.Equal("%", field.Unit);
        Assert.Equal(MeasurementDimension.Percent, field.Dimension);
        Assert.Equal(CapturedAtSource.ExecutionTimestamp, grounded.CapturedAtSource);
        Assert.Equal(StepVerificationStatus.HandlerReported, grounded.VerificationStatus);
        Assert.Equal(ResultFreshness.Fresh, grounded.Freshness);
    }

    [Fact]
    public void UnknownCapabilityPayload_IsExcludedByDefault()
    {
        var step = DevFixtures.Step(new CapabilityId("CAP-UNKNOWN-999"), new { secret = "value", nested = new { a = 1 } });
        var grounded = Grounder().Ground(step, DevFixtures.BaseTime);

        Assert.Equal(GroundedOutcomeStatus.UnclassifiedNotReasoned, grounded.Outcome);
        Assert.False(grounded.EligibleForReasoning);
        Assert.False(grounded.PayloadCollected);
        Assert.Empty(grounded.Fields);
        Assert.Equal(PrivacyTier.CloudExcluded, grounded.Sensitivity);
        Assert.Equal(PrivacyTier.CloudExcluded, ResultGroundingPolicy.Default.Classify(new CapabilityId("CAP-UNKNOWN-999")));
    }

    [Fact]
    public void FieldAllowlist_IgnoresUnlistedPayloadFields()
    {
        var step = DevFixtures.Step(CapabilityId.GetCpuInfo, new { cpuUsagePercent = 12.5, extraSecret = "do not collect", another = 42 });
        var grounded = Grounder().Ground(step, DevFixtures.BaseTime);

        var field = Assert.Single(grounded.Fields);
        Assert.Equal("cpuUsagePercent", field.Name);
        Assert.DoesNotContain(grounded.Fields, f => f.Name.Contains("extraSecret"));
    }

    [Fact]
    public void MissingValues_AreReportedNotFabricated()
    {
        var step = DevFixtures.Step(CapabilityId.GetMemoryInfo, new { ramUsedMb = 1000L });
        var grounded = Grounder().Ground(step, DevFixtures.BaseTime);

        Assert.Equal(GroundedOutcomeStatus.Success, grounded.Outcome);
        Assert.Equal("ramUsedMb", Assert.Single(grounded.Fields).Name);
        Assert.Contains(grounded.MissingInformation, m => m.Contains("ramTotalMb not present"));
    }

    [Fact]
    public void WrongFieldTypes_AreRejected()
    {
        var step = DevFixtures.Step(CapabilityId.GetCpuInfo, new { cpuUsagePercent = "high" });
        var grounded = Grounder().Ground(step, DevFixtures.BaseTime);

        Assert.Empty(grounded.Fields);
        Assert.Contains(grounded.MissingInformation, m => m.Contains("cpuUsagePercent was not a valid number"));
    }

    [Fact]
    public void FailedDeniedSkippedPartialIndeterminateUnverified_CannotBecomeFacts()
    {
        var grounder = Grounder();
        var failed = grounder.Ground(DevFixtures.Step(CapabilityId.GetCpuInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "sensor missing")), DevFixtures.BaseTime);
        Assert.Equal(GroundedOutcomeStatus.Failed, failed.Outcome);
        Assert.False(failed.EligibleForReasoning);
        Assert.Empty(failed.Fields);

        var denied = grounder.Ground(DevFixtures.Step(CapabilityId.GetCpuInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Failure(CapabilityFailureCause.Unauthorized, "not authorized")), DevFixtures.BaseTime);
        Assert.Equal(GroundedOutcomeStatus.Denied, denied.Outcome);
        Assert.False(denied.EligibleForReasoning);

        var skipped = grounder.Ground(DevFixtures.Step(CapabilityId.GetCpuInfo, status: StepExecutionStatus.Skipped,
            result: CapabilityResult.Failure(CapabilityFailureCause.Unknown, "skipped")), DevFixtures.BaseTime);
        Assert.Equal(GroundedOutcomeStatus.Skipped, skipped.Outcome);
        Assert.False(skipped.EligibleForReasoning);

        var partial = grounder.Ground(DevFixtures.Step(CapabilityId.GetCpuInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.PartialSuccess("remaining work incomplete")), DevFixtures.BaseTime);
        Assert.Equal(GroundedOutcomeStatus.Partial, partial.Outcome);
        Assert.False(partial.EligibleForReasoning);
        Assert.Equal("remaining work incomplete", partial.CompensationRequired);

        var indeterminate = grounder.Ground(DevFixtures.Step(CapabilityId.GetCpuInfo, status: StepExecutionStatus.Failed,
            result: CapabilityResult.Indeterminate("verify whether it occurred")), DevFixtures.BaseTime);
        Assert.Equal(GroundedOutcomeStatus.Indeterminate, indeterminate.Outcome);
        Assert.False(indeterminate.EligibleForReasoning);
        Assert.Equal("verify whether it occurred", indeterminate.ReconciliationGuidance);

        var unverified = grounder.Ground(DevFixtures.Step(CapabilityId.GetCpuInfo, new CpuPayload(50),
            verification: StepVerificationStatus.Unverified), DevFixtures.BaseTime);
        Assert.Equal(GroundedOutcomeStatus.Unverified, unverified.Outcome);
        Assert.False(unverified.EligibleForReasoning);
        Assert.Empty(unverified.Fields);
    }

    [Fact]
    public void MutatingCapabilityPayload_IsNeverCollected()
    {
        var step = DevFixtures.Step(CapabilityId.LaunchApplication, new { launched = true, appIdentifier = "notepad" });
        var grounded = Grounder().Ground(step, DevFixtures.BaseTime);

        Assert.Equal(GroundedOutcomeStatus.MutatingNotReasoned, grounded.Outcome);
        Assert.True(grounded.IsMutating);
        Assert.False(grounded.EligibleForReasoning);
        Assert.False(grounded.PayloadCollected);
        Assert.Empty(grounded.Fields);
    }

    [Fact]
    public void PrivatedDataClassifications_AreApplied()
    {
        var grounder = Grounder();
        var file = grounder.Ground(DevFixtures.FileContent(), DevFixtures.BaseTime);
        Assert.Equal(PrivacyTier.CloudExcluded, file.Sensitivity);
        Assert.False(file.EligibleForCloud);
        Assert.Contains(file.Fields, f => f.Name == "text");
        Assert.All(file.Fields.Where(f => f.Name is "text" or "path"), f => Assert.False(f.AllowSnapshot));

        var processes = grounder.Ground(DevFixtures.Processes(), DevFixtures.BaseTime);
        Assert.Equal(PrivacyTier.Sensitive, processes.Sensitivity);
        Assert.True(processes.EligibleForCloud);
        var list = processes.Field("processes")!;
        Assert.Equal(3, list.Rows!.Count);
        Assert.Equal("chrome", list.Rows[0].Label);

        var memoryRecall = grounder.Ground(DevFixtures.Step(CapabilityId.RecallMemory, new { content = "private memory" }), DevFixtures.BaseTime);
        Assert.Equal(PrivacyTier.PrivacyCritical, memoryRecall.Sensitivity);
        Assert.False(memoryRecall.EligibleForReasoning);
        Assert.False(memoryRecall.PayloadCollected);
        Assert.Empty(memoryRecall.Fields);
    }

    [Fact]
    public void HealthReport_UsesPayloadTimestampAndDetectsStaleness()
    {
        var now = DevFixtures.BaseTime;
        var grounder = Grounder(new ResultReasoningOptions { FreshnessWindow = TimeSpan.FromMinutes(5) });
        var grounded = grounder.Ground(DevFixtures.Health(at: now.AddMinutes(-10)), now);

        Assert.Equal(CapturedAtSource.PayloadTimestamp, grounded.CapturedAtSource);
        Assert.Equal(now.AddMinutes(-10), grounded.CapturedAt!.Value);
        Assert.Equal(ResultFreshness.Stale, grounded.Freshness);
        Assert.True(grounded.IsStale);
        Assert.True(grounded.EligibleForReasoning);
        Assert.NotNull(grounded.Field("battery"));
    }

    [Fact]
    public void DiskList_IsBoundedAndExtractsWhitelistedRows()
    {
        var drives = Enumerable.Range(0, 100).Select(i => ($"D{i}:\\", 100.0, (double)i, 50.0)).ToArray();
        var step = DevFixtures.Disks(drives: drives);
        var grounder = Grounder(new ResultReasoningOptions { MaxListItems = 8 });
        var grounded = grounder.Ground(step, DevFixtures.BaseTime);

        var list = grounded.Field("drives")!;
        Assert.Equal(8, list.Rows!.Count);
        Assert.True(list.IsTruncated);
        Assert.Equal(100.0, list.Rows[0].Fields["totalGb"].Number!.Value);
    }

    [Fact]
    public void TextFields_AreSanitizedAndTruncated()
    {
        var step = DevFixtures.FileContent(new string('a', 2000) + "\u0007");
        var grounder = Grounder(new ResultReasoningOptions { MaxTextLength = 500 });
        var grounded = grounder.Ground(step, DevFixtures.BaseTime);

        var text = grounded.Field("text")!;
        Assert.True(text.IsTruncated);
        Assert.Equal(500, text.Text!.Length);
        Assert.DoesNotContain('\u0007', text.Text);
    }

    [Fact]
    public void NonCollectableDescriptor_DoesNotExposePayload()
    {
        var policy = new ResultGroundingPolicy(
        [
            new ResultCapabilityDescriptor
            {
                CapabilityId = CapabilityId.ListWorkflows, DisplayName = "Workflows", Sensitivity = PrivacyTier.Sensitive, CollectPayload = false,
                Fields = [new("names", "Names", GroundedFieldKind.Text)],
            }
        ]);
        var grounder = Grounder(policy: policy);
        var grounded = grounder.Ground(DevFixtures.Step(CapabilityId.ListWorkflows, new { names = "private workflows" }), DevFixtures.BaseTime);

        Assert.Equal(GroundedOutcomeStatus.Unavailable, grounded.Outcome);
        Assert.False(grounded.PayloadCollected);
        Assert.Empty(grounded.Fields);
    }
}
