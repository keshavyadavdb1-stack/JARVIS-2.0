using JARVIS.CapabilityPlatform;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.OrchestrationKernel;
using JARVIS.Understanding;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Phase 5B production integration through the real TurnOrchestrator, RequestStructure adapter and
/// ResultReasoner. Uses the scripted-provider harness only: these tests prove routing, capability
/// dispatch, typed results, exact association and response status, not live model quality.
/// </summary>
public sealed class Phase5BResultReasoningIntegrationTests
{
    private sealed class RecordingHandler : ICapabilityHandler
    {
        private readonly Func<object, CapabilityResult> _respond;

        public RecordingHandler(Func<object, CapabilityResult> respond) => _respond = respond;

        public List<object> Calls { get; } = [];

        public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken cancellationToken)
        {
            Calls.Add(arguments);
            return Task.FromResult(_respond(arguments));
        }
    }

    private static RecordingHandler Register(
        Batch7F6Harness.HarnessServices harness,
        CapabilityId capabilityId,
        CapabilityMetadata metadata,
        Func<object, CapabilityResult> respond)
    {
        var handler = new RecordingHandler(respond);
        harness.Registry.Register(metadata);
        harness.Resolver.Register(capabilityId, handler);
        return handler;
    }

    private static RecordingHandler RegisterPayload(
        Batch7F6Harness.HarnessServices harness,
        CapabilityId capabilityId,
        CapabilityMetadata metadata,
        object payload) =>
        Register(harness, capabilityId, metadata, _ => CapabilityResult.Success(payload));

    private static string[] InvokedIds(Batch7F6Harness.TurnObservation observation) =>
        observation.Invocations.Select(invocation => invocation.CapabilityId).ToArray();

    private static object CpuPayload(double usage) => new { cpuUsagePercent = usage };

    private static object MemoryPayload(long used, long total) =>
        new { ramUsedMb = used, ramTotalMb = total };

    private static object BatteryPayload(int percent, bool charging, bool ac) =>
        new BatteryInfo(true, percent, charging, ac);

    private static object TimePayload(string localTime12h) =>
        new CurrentTimeResult
        {
            CurrentTimeUtc = "2026-12-17T10:00:00.000Z",
            LocalTime24h = "10:00:00",
            LocalTime12h = localTime12h,
            ShortDate = "12/17/2026",
            LongDate = "December 17, 2026",
            DayOfWeek = "Thursday",
            TimezoneName = "(UTC) Coordinated Universal Time",
            UtcOffset = "+00:00",
        };

    private static object DiskPayload() =>
        new Dictionary<string, object>
        {
            ["drives"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["name"] = "C:\\", ["totalGb"] = 500.0, ["freeGb"] = 120.5, ["usedPercent"] = 75.9,
                },
                new Dictionary<string, object>
                {
                    ["name"] = "D:\\", ["totalGb"] = 1000.0, ["freeGb"] = 310.2, ["usedPercent"] = 69.0,
                },
            }
        };

    private static object ProcessesPayload() =>
        new
        {
            processes = new[]
            {
                new ProcessInfo(100, "chrome", 1450.5, 12.3),
                new ProcessInfo(200, "code", 820.0, 4.1),
                new ProcessInfo(300, "notepad", 45.2, 0.5),
            },
            limit = 100,
        };

    [Fact]
    public async Task D016_BatteryChargingAssessment_UsesOnlyBatteryReadAndGroundedAssessment()
    {
        using var harness = Batch7F6Harness.Build();
        var battery = RegisterPayload(harness, CapabilityId.GetBatteryInfo, GetBatteryInfoHandler.Metadata,
            BatteryPayload(18, false, false));
        harness.Provider.ReasoningResponses.Enqueue("Battery charge is 18% and it is not charging; charge it soon.");

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Check my battery and tell me whether I should charge it now");

        Assert.Equal([CapabilityId.GetBatteryInfo.Value], InvokedIds(observation));
        Assert.Single(battery.Calls);
        Assert.Equal(1, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("Battery charge: 18 %", observation.Outcome.AssistantText);
        Assert.Contains("Assessment:", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task D020_MultipleReadRequests_ReturnAllMeasurementsWithoutProvider()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterPayload(harness, CapabilityId.GetCurrentTime, GetCurrentTimeHandler.Metadata,
            TimePayload("10:00 AM"));
        RegisterPayload(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata, CpuPayload(31.5));
        RegisterPayload(harness, CapabilityId.GetMemoryInfo, GetMemoryInfoHandler.Metadata, MemoryPayload(6800, 8192));

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me the time, CPU usage and available RAM together.");

        Assert.Equal(
            [CapabilityId.GetCurrentTime.Value, CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value],
            InvokedIds(observation));
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("10:00 AM", observation.Outcome.AssistantText);
        Assert.Contains("CPU usage: 31.5%", observation.Outcome.AssistantText);
        Assert.Contains("RAM: 6.6 GB used of 8 GB (83%)", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task D031_RamAdequacyAssessment_UsesMemoryReadAndGroundedFacts()
    {
        using var harness = Batch7F6Harness.Build();
        var memory = RegisterPayload(harness, CapabilityId.GetMemoryInfo, GetMemoryInfoHandler.Metadata,
            MemoryPayload(6800, 8192));
        harness.Provider.ReasoningResponses.Enqueue("RAM is 83% used, so there is limited headroom.");

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Check available RAM and assess whether it is sufficient for multitasking");

        Assert.Equal([CapabilityId.GetMemoryInfo.Value], InvokedIds(observation));
        Assert.Single(memory.Calls);
        Assert.Equal(1, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("RAM used: 6800 MB", observation.Outcome.AssistantText);
        Assert.Contains("Assessment:", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task D032_DriveWithMostFreeStorage_ReadsDiskInfoOnceAndNamesTheDrive()
    {
        using var harness = Batch7F6Harness.Build();
        var disk = RegisterPayload(harness, CapabilityId.GetDiskInfo, GetDiskInfoHandler.Metadata, DiskPayload());

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Which drive has the most free storage?");

        Assert.Equal([CapabilityId.GetDiskInfo.Value], InvokedIds(observation));
        Assert.Single(disk.Calls);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("D:\\", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task D034_CpuVersusRamUtilization_IsLocalDeterministicWithExactOperands()
    {
        using var harness = Batch7F6Harness.Build();
        var cpu = RegisterPayload(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata, CpuPayload(35.0));
        var memory = RegisterPayload(harness, CapabilityId.GetMemoryInfo, GetMemoryInfoHandler.Metadata,
            MemoryPayload(4096, 8192));

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me which is higher right now CPU usage or RAM usage");

        Assert.Equal([CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value], InvokedIds(observation));
        Assert.Single(cpu.Calls);
        Assert.Single(memory.Calls);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("CPU usage (35 %)", observation.Outcome.AssistantText);
        Assert.Contains("lower than RAM usage", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task D036_ApplicationMemoryRanking_ReadsProcessesOnceAndRanksHighestFirst()
    {
        using var harness = Batch7F6Harness.Build();
        var processes = RegisterPayload(harness, CapabilityId.ListProcesses, ListProcessesHandler.Metadata,
            ProcessesPayload());

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Which application consumes the most RAM?");

        Assert.Equal([CapabilityId.ListProcesses.Value], InvokedIds(observation));
        Assert.Single(processes.Calls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("chrome", observation.Outcome.AssistantText);
    }

    [Fact]
    public async Task Comparison_WithFailedOperand_ReportsPartialSuccessAndPreservesKnownFact()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterPayload(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata, CpuPayload(35.0));
        Register(harness, CapabilityId.GetMemoryInfo, GetMemoryInfoHandler.Metadata,
            _ => CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "memory sensor offline"));

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me which is higher right now CPU usage or RAM usage");

        Assert.NotEqual(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("CPU usage: 35 %", observation.Outcome.AssistantText);
        Assert.DoesNotContain("higher than", observation.Outcome.AssistantText);
        Assert.DoesNotContain("lower than", observation.Outcome.AssistantText);
        Assert.Equal(0, observation.ProviderCalls);
    }

    [Fact]
    public async Task FollowUp_ExplainThatResult_UsesPreviousResultAndDoesNotDispatch()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterPayload(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata, CpuPayload(35.0));
        RegisterPayload(harness, CapabilityId.GetMemoryInfo, GetMemoryInfoHandler.Metadata, MemoryPayload(4096, 8192));
        var session = Guid.NewGuid();

        var first = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me which is higher right now CPU usage or RAM usage", session);
        Assert.Equal(TurnOutcomeKind.Success, first.Outcome!.Kind);

        var invokedBefore = harness.Bus.Published.OfType<JARVIS.Contracts.Events.CapabilityInvoked>().Count();
        var followUp = await Batch7F6Harness.RunTurnAsync(harness, "Explain that result.", session);

        var invokedAfter = harness.Bus.Published.OfType<JARVIS.Contracts.Events.CapabilityInvoked>().Count();
        Assert.Equal(invokedBefore, invokedAfter);
        Assert.Contains("CPU usage (35 %)", followUp.Outcome!.AssistantText);
        Assert.Contains("lower than RAM usage", followUp.Outcome.AssistantText);
    }

    [Fact]
    public async Task FollowUp_FreshMeasurementRequest_RoutesBackToNormalRetrieval()
    {
        using var harness = Batch7F6Harness.Build();
        var battery = RegisterPayload(harness, CapabilityId.GetBatteryInfo, GetBatteryInfoHandler.Metadata,
            BatteryPayload(18, false, false));
        var session = Guid.NewGuid();

        var first = await Batch7F6Harness.RunTurnAsync(harness,
            "Check my battery and tell me whether I should charge it now", session);
        Assert.Equal(TurnOutcomeKind.Success, first.Outcome!.Kind);
        var callsAfterFirst = battery.Calls.Count;

        var fresh = await Batch7F6Harness.RunTurnAsync(harness,
            "What is my battery level right now?", session);

        Assert.True(battery.Calls.Count > callsAfterFirst);
        Assert.Equal([CapabilityId.GetBatteryInfo.Value], InvokedIds(fresh));
    }
}
