using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.OrchestrationKernel;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

public sealed class D008DiskFilterIntegrationTests
{
    private static readonly DriveHealthInfo[] FixtureDrives =
    [
        new("C:\\", 500, 120.5, 75.9),
        new("D:\\", 1000, 310.2, 69.0),
        new("E:\\", 2000, 900.0, 55.0),
    ];

    private static Batch7F6Harness.HarnessServices BuildWithDiskInfo()
    {
        var harness = Batch7F6Harness.Build();
        harness.Registry.Register(GetDiskInfoHandler.Metadata);
        harness.Resolver.Register(CapabilityId.GetDiskInfo,
            new GetDiskInfoHandler(NullLogger<GetDiskInfoHandler>.Instance, () => FixtureDrives));
        return harness;
    }

    private static string[] InvokedIds(Batch7F6Harness.TurnObservation observation) =>
        observation.Invocations.Select(invocation => invocation.CapabilityId).ToArray();

    [Fact]
    public async Task SingleDriveRequest_ReturnsOnlyThatDrive_WithNoProviderCall()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "How much space is available on D drive?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Equal([CapabilityId.GetDiskInfo.Value], InvokedIds(observation));
        Assert.Contains("D:\\", observation.Outcome.AssistantText);
        Assert.DoesNotContain("C:\\", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task HinglishSingleDriveRequest_ReturnsOnlyThatDrive()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "D drive mein kitni space hai?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Contains("D:\\", observation.Outcome!.AssistantText);
        Assert.DoesNotContain("C:\\", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task MultiDriveRequest_ReturnsOnlyRequestedDrives()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Check C and D drive storage.");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal([CapabilityId.GetDiskInfo.Value], InvokedIds(observation));
        Assert.Contains("C:\\", observation.Outcome!.AssistantText);
        Assert.Contains("D:\\", observation.Outcome.AssistantText);
        Assert.DoesNotContain("E:\\", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task ExclusionRequest_ReturnsAllDrivesExceptExcluded()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Show all drives except C.");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("D:\\", observation.Outcome.AssistantText);
        Assert.Contains("E:\\", observation.Outcome.AssistantText);
        Assert.DoesNotContain("C:\\", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task PartialAvailability_ReportsExistingDriveAndMissingDrive()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Check C and Z drive storage.");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Contains("C:\\", observation.Outcome!.AssistantText);
        Assert.Contains("Z:\\", observation.Outcome.AssistantText);
        Assert.Contains("not available", observation.Outcome.AssistantText);
        Assert.DoesNotContain("D:\\", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task MissingDrive_DoesNotWidenToAllDrives()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "How much space is on Z drive?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Contains("Z:\\", observation.Outcome!.AssistantText);
        Assert.Contains("not available", observation.Outcome.AssistantText);
        Assert.DoesNotContain("GB free", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task AmbiguousDriveReference_ClarifiesWithoutInvokingCapabilityOrProvider()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "How much space is on the first drive?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Empty(observation.Invocations);
        Assert.Contains("Which drive do you mean", observation.Outcome!.AssistantText);
    }

    [Fact]
    public async Task RankingAcrossAllDrives_IsLocalAndNamesTheLargestFreeDrive()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Which available drive has the most free space?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal([CapabilityId.GetDiskInfo.Value], InvokedIds(observation));
        Assert.Contains("Highest free storage: E:\\", observation.Outcome!.AssistantText);
    }

    [Fact]
    public async Task RankingWithinExplicitSubset_IgnoresUnrequestedDrives()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Which of C and D has the most free space?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Contains("Highest free storage: D:\\", observation.Outcome!.AssistantText);
        Assert.DoesNotContain("E:\\", observation.Outcome!.AssistantText);
    }

    [Fact]
    public async Task ComparisonOfExplicitDrives_IsLocalAndDeterministic()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "C aur D mein kis drive mein zyada free space hai?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.All(observation.Invocations, invocation => Assert.Equal(CapabilityId.GetDiskInfo.Value, invocation.CapabilityId));
        Assert.Contains("C:\\", observation.Outcome!.AssistantText);
        Assert.Contains("D:\\", observation.Outcome.AssistantText);
        Assert.Contains("lower than", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task NumericDriveFilter_IsAppliedLocallyAfterTheRead()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Show drives with free space over 200 GB");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Contains("Matching free space: D:\\ 310.2 GB; E:\\ 900 GB", observation.Outcome!.AssistantText);
    }

    [Fact]
    public async Task UsedSpaceMetric_IsFormattedForTheRequestedDrive()
    {
        using var harness = BuildWithDiskInfo();
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "How much used space is on D drive?");

        Assert.Equal(0, observation.ProviderCalls);
        Assert.Contains("D:\\ 689.8 GB used of 1000 GB", observation.Outcome!.AssistantText);
        Assert.DoesNotContain("C:\\", observation.Outcome!.AssistantText);
    }
}
