using JARVIS.CapabilityPlatform;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.OrchestrationKernel;
using JARVIS.Understanding;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Phase 4C: requirement-aware routing, semantic coverage (E2/E3) and result linkage (E4)
/// exercised through the production orchestration routes with recording handlers.
/// </summary>
public sealed class Phase4COrchestrationTests
{
    private sealed class RecordingHandler : ICapabilityHandler
    {
        private readonly Func<object, CapabilityResult> _respond;

        public RecordingHandler(Func<object, CapabilityResult>? respond = null) =>
            _respond = respond ?? (_ => CapabilityResult.Success(new Dictionary<string, object>()));

        public List<object> Calls { get; } = [];

        public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken cancellationToken)
        {
            Calls.Add(arguments);
            return Task.FromResult(_respond(arguments));
        }
    }

    private static RecordingHandler RegisterFake(
        Batch7F6Harness.HarnessServices harness, CapabilityId capabilityId, CapabilityMetadata metadata,
        Func<object, CapabilityResult>? respond = null)
    {
        var handler = new RecordingHandler(respond);
        harness.Registry.Register(metadata);
        harness.Resolver.Register(capabilityId, handler);
        return handler;
    }

    private static RecordingHandler RegisterLaunch(Batch7F6Harness.HarnessServices harness) =>
        RegisterFake(harness, CapabilityId.LaunchApplication, LaunchApplicationHandler.Metadata with
            {
                RiskTier = RiskTier.Low,
                RiskAssessment = null
            },
            _ => CapabilityResult.Success(new Dictionary<string, object> { ["launched"] = true }));

    private static RecordingHandler RegisterReading(
        Batch7F6Harness.HarnessServices harness, CapabilityId capabilityId, CapabilityMetadata metadata,
        object payload) => RegisterFake(harness, capabilityId, metadata, _ => CapabilityResult.Success(payload));

    private static string[] InvokedIds(Batch7F6Harness.TurnObservation observation) =>
        observation.Invocations.Select(invocation => invocation.CapabilityId).ToArray();

    private sealed record PlannerObservation(
        TurnOutcome? Outcome,
        IReadOnlyList<TurnState> States,
        IReadOnlyList<string> Invoked,
        int PlanCalls);

    private static async Task<PlannerObservation> RunPlannerTurnAsync(
        Batch7F6Harness.HarnessServices harness, string text, ActionPlan? plan)
    {
        harness.Planner.PlanToReturn = plan;
        var sessionId = Guid.NewGuid();
        var correlationId = CorrelationId.New();
        var budget = new TaskPlanningBudget(TimeSpan.FromSeconds(30), maxRequests: 4);
        var request = new ClassifiedRequest
        {
            SessionId = sessionId,
            CorrelationId = correlationId,
            OriginalText = text,
            IsAttendedSession = true,
            PlanningBudget = budget,
            Classification = new RequestClassification
            {
                Type = RequestType.ActionableAmbiguous,
                Confidence = 0.9
            }
        };

        var eventBefore = harness.Bus.Published.Count;
        var plansBefore = harness.Planner.CallCount;
        TurnOutcome? outcome = null;
        var states = new List<TurnState>();
        await foreach (var update in harness.Orchestrator.OrchestrateAsync(request))
        {
            states.Add(update.State);
            if (update.FinalOutcome is not null) outcome = update.FinalOutcome;
        }
        var invoked = harness.Bus.Published.Skip(eventBefore).OfType<CapabilityInvoked>()
            .Select(evt => evt.CapabilityId).ToArray();
        return new PlannerObservation(outcome, states, invoked, harness.Planner.CallCount - plansBefore);
    }

    // ── E2: classification and routing ────────────────────────────────────────

    [Fact]
    public async Task AssessmentRequest_RunsOnlyTheBatteryReadAndReportsPendingReasoning()
    {
        using var harness = Batch7F6Harness.Build();
        var battery = RegisterReading(harness, CapabilityId.GetBatteryInfo, GetBatteryInfoHandler.Metadata,
            new Dictionary<string, object> { ["ChargePercent"] = 78, ["IsCharging"] = false, ["IsPresent"] = true });

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Check my battery and tell me whether I should charge it now");

        Assert.Equal([CapabilityId.GetBatteryInfo.Value], InvokedIds(observation));
        Assert.Single(battery.Calls);
        Assert.Equal(1, observation.ProviderCalls);
        Assert.Equal(0, observation.PlanCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("Measured facts", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Assessment:", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not available yet", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeterministicReads_StayProviderFreeWithMultipleOutputs()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterReading(harness, CapabilityId.GetCurrentTime, GetCurrentTimeHandler.Metadata,
            new Dictionary<string, object> { ["localTime12h"] = "12:00 PM" });
        var cpu = RegisterReading(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata,
            new Dictionary<string, object> { ["cpuUsagePercent"] = 35.0 });
        var memory = RegisterReading(harness, CapabilityId.GetMemoryInfo, GetMemoryInfoHandler.Metadata,
            new Dictionary<string, object> { ["ramUsedMb"] = 4096L, ["ramTotalMb"] = 8192L });

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me the time, CPU usage and available RAM together.");

        Assert.Equal(
            [CapabilityId.GetCurrentTime.Value, CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value],
            InvokedIds(observation));
        Assert.Single(cpu.Calls);
        Assert.Single(memory.Calls);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(0, observation.PlanCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
    }

    [Fact]
    public async Task ComparisonRequest_RunsBothRequiredReadsAndNeverCallsReasoningCapability()
    {
        using var harness = Batch7F6Harness.Build();
        var cpu = RegisterReading(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata,
            new Dictionary<string, object> { ["cpuUsagePercent"] = 35.0 });
        var memory = RegisterReading(harness, CapabilityId.GetMemoryInfo, GetMemoryInfoHandler.Metadata,
            new Dictionary<string, object> { ["ramUsedMb"] = 4096L, ["ramTotalMb"] = 8192L });
        var launch = RegisterLaunch(harness);

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me which is higher right now CPU usage or RAM usage");

        Assert.Equal(
            [CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value],
            InvokedIds(observation));
        Assert.Single(cpu.Calls);
        Assert.Single(memory.Calls);
        Assert.Empty(launch.Calls);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(0, observation.PlanCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("Measured facts", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CPU usage", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RAM usage", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not available yet", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExplanationRequest_ReportsPendingReasoningTruthfully()
    {
        using var harness = Batch7F6Harness.Build();
        var cpu = RegisterReading(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata,
            new Dictionary<string, object> { ["cpuUsagePercent"] = 35.0 });

        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Explain why CPU usage is high");

        Assert.Equal([CapabilityId.GetCpuInfo.Value], InvokedIds(observation));
        Assert.Single(cpu.Calls);
        Assert.Equal(1, observation.ProviderCalls);
        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Contains("Assessment:", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not available yet", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompoundReadOnlyConditionQuery_UsesExistingConditionCheckAndReportsTheTime()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterFake(harness, CapabilityId.ListRunningProcesses, ListRunningProcessesHandler.Metadata,
            _ => CapabilityResult.Success(new
            {
                processes = new[] { new { Id = 1, ProcessName = "notepad" } },
                count = 1
            }));
        RegisterFake(harness, CapabilityId.ListOpenWindows, ListOpenWindowsHandler.Metadata,
            _ => CapabilityResult.Success(new[] { new { Title = "Notepad", ProcessName = "notepad" } }));
        RegisterReading(harness, CapabilityId.GetCurrentTime, GetCurrentTimeHandler.Metadata, "12:00");
        var launch = RegisterLaunch(harness);

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Check whether Notepad is running and tell me the time");

        Assert.Empty(launch.Calls);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(0, observation.PlanCalls);
        Assert.Contains(CapabilityId.GetCurrentTime.Value, InvokedIds(observation));
        Assert.Contains("Notepad is open", observation.Outcome!.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.All(InvokedIds(observation), id => Assert.NotEqual(CapabilityId.LaunchApplication.Value, id));
    }

    [Fact]
    public async Task UnsupportedCondition_ClarifiesSafelyWithoutRunningTheAction()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "if the printer is on, open Notepad");

        Assert.Equal(TurnOutcomeKind.Clarify, observation.Outcome!.Kind);
        Assert.Empty(launch.Calls);
        Assert.Empty(observation.Invocations);
        Assert.Equal(0, observation.ProviderCalls);
    }

    // ── E3: semantic coverage ─────────────────────────────────────────────────

    [Fact]
    public async Task PlannerCoverage_RejectsMissingComparisonOperand()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterReading(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata,
            new Dictionary<string, object> { ["UsagePercent"] = 35 });
        var plan = Batch7F6Harness.Plan("p-one-operand",
            Batch7F6Harness.Step(0, "cpu", CapabilityId.GetCpuInfo));

        var observation = await RunPlannerTurnAsync(harness, "Compare CPU usage", plan);

        Assert.Empty(observation.Invoked);
        Assert.NotEqual(TurnOutcomeKind.Success, observation.Outcome!.Kind);
    }

    [Fact]
    public async Task PlannerCoverage_RejectsMissingRequiredRead()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterReading(harness, CapabilityId.GetBatteryInfo, GetBatteryInfoHandler.Metadata,
            new Dictionary<string, object> { ["ChargePercent"] = 78 });
        RegisterReading(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata,
            new Dictionary<string, object> { ["UsagePercent"] = 35 });
        var plan = Batch7F6Harness.Plan("p-missing-read",
            Batch7F6Harness.Step(0, "battery", CapabilityId.GetBatteryInfo));

        var observation = await RunPlannerTurnAsync(harness,
            "Tell me which is higher, battery level or CPU usage", plan);

        Assert.Equal(1, observation.PlanCalls);
        Assert.Empty(observation.Invoked);
        Assert.NotEqual(TurnOutcomeKind.Success, observation.Outcome!.Kind);
    }

    [Fact]
    public async Task PlannerCoverage_RejectsIncorrectArgumentValue()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterFake(harness, CapabilityId.CopyFile, CopyFileHandler.Metadata,
            _ => CapabilityResult.Success("copied"));
        var plan = Batch7F6Harness.Plan("p-wrong-source",
            Batch7F6Harness.Step(0, "copy", CapabilityId.CopyFile, new Dictionary<string, object>
            {
                ["sourcePath"] = "each of the files from \"C:\\wrong\"",
                ["destinationPath"] = "C:\\dst"
            }));

        var observation = await RunPlannerTurnAsync(harness,
            "copy each of the files from \"C:\\src\" to \"C:\\dst\" without opening anything", plan);

        Assert.Empty(observation.Invoked);
        Assert.NotEqual(TurnOutcomeKind.Success, observation.Outcome!.Kind);
    }

    [Fact]
    public async Task PlannerCoverage_RejectsUnrelatedAndProhibitedSteps()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        RegisterReading(harness, CapabilityId.GetCurrentTime, GetCurrentTimeHandler.Metadata, "12:00");
        var unrelated = Batch7F6Harness.Plan("p-unrelated",
            Batch7F6Harness.Step(0, "calc", CapabilityId.LaunchApplication,
                new Dictionary<string, object> { ["appIdentifier"] = "Calculator" }),
            Batch7F6Harness.Step(1, "time", CapabilityId.GetCurrentTime));
        var unrelatedObservation = await RunPlannerTurnAsync(harness,
            "Tell me the time", unrelated);
        Assert.Empty(unrelatedObservation.Invoked);
        Assert.Empty(launch.Calls);
        Assert.Contains("unrelated action", unrelatedObservation.Outcome!.AssistantText,
            StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(TurnOutcomeKind.Success, unrelatedObservation.Outcome!.Kind);

        var prohibited = Batch7F6Harness.Plan("p-prohibited",
            Batch7F6Harness.Step(0, "calc", CapabilityId.LaunchApplication,
                new Dictionary<string, object> { ["appIdentifier"] = "Calculator" }),
            Batch7F6Harness.Step(1, "time", CapabilityId.GetCurrentTime),
            Batch7F6Harness.Step(2, "notepad", CapabilityId.LaunchApplication,
                new Dictionary<string, object> { ["appIdentifier"] = "Notepad" }));
        var prohibitedObservation = await RunPlannerTurnAsync(harness,
            "Open Calculator and tell me the time, but do not open Notepad", prohibited);
        Assert.Empty(prohibitedObservation.Invoked);
        Assert.Empty(launch.Calls);
        Assert.Contains("forbade", prohibitedObservation.Outcome!.AssistantText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlannerCoverage_UnknownRequirementFailsClosed()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        var plan = Batch7F6Harness.Plan("p-unclear",
            Batch7F6Harness.Step(0, "notepad", CapabilityId.LaunchApplication,
                new Dictionary<string, object> { ["appIdentifier"] = "Notepad" }));

        var observation = await RunPlannerTurnAsync(harness,
            "Open Notepad and do the unclear thing", plan);

        Assert.Empty(observation.Invoked);
        Assert.Empty(launch.Calls);
        Assert.NotEqual(TurnOutcomeKind.Success, observation.Outcome!.Kind);
    }

    [Fact]
    public async Task PlannerCoverage_AcceptsUnorderedConjunctionInPlannedOrder()
    {
        using var harness = Batch7F6Harness.Build();
        var time = RegisterReading(harness, CapabilityId.GetCurrentTime, GetCurrentTimeHandler.Metadata, "12:00");
        var cpu = RegisterReading(harness, CapabilityId.GetCpuInfo, GetCpuInfoHandler.Metadata,
            new Dictionary<string, object> { ["UsagePercent"] = 35 });
        var plan = Batch7F6Harness.Plan("p-unordered",
            Batch7F6Harness.Step(0, "cpu", CapabilityId.GetCpuInfo),
            Batch7F6Harness.Step(1, "time", CapabilityId.GetCurrentTime));

        var observation = await RunPlannerTurnAsync(harness, "Tell me the time and CPU usage", plan);

        Assert.Equal([CapabilityId.GetCpuInfo.Value, CapabilityId.GetCurrentTime.Value], observation.Invoked);
        Assert.Single(cpu.Calls);
        Assert.Single(time.Calls);
    }

    [Fact]
    public async Task PlannerCoverage_EnforcesExplicitOrdering()
    {
        using var harness = Batch7F6Harness.Build();
        RegisterReading(harness, CapabilityId.GetCurrentTime, GetCurrentTimeHandler.Metadata, "12:00");
        var launch = RegisterLaunch(harness);
        var reversed = Batch7F6Harness.Plan("p-reversed",
            Batch7F6Harness.Step(0, "notepad", CapabilityId.LaunchApplication,
                new Dictionary<string, object> { ["appIdentifier"] = "Notepad" }),
            Batch7F6Harness.Step(1, "time", CapabilityId.GetCurrentTime));

        var rejected = await RunPlannerTurnAsync(harness, "Before opening Notepad tell me the current time", reversed);

        Assert.Empty(rejected.Invoked);
        Assert.Empty(launch.Calls);

        var ordered = Batch7F6Harness.Plan("p-ordered",
            Batch7F6Harness.Step(0, "time", CapabilityId.GetCurrentTime),
            Batch7F6Harness.Step(1, "notepad", CapabilityId.LaunchApplication,
                new Dictionary<string, object> { ["appIdentifier"] = "Notepad" }));
        var accepted = await RunPlannerTurnAsync(harness, "Before opening Notepad tell me the current time", ordered);

        Assert.Equal([CapabilityId.GetCurrentTime.Value, CapabilityId.LaunchApplication.Value], accepted.Invoked);
        Assert.Single(launch.Calls);
    }

    [Fact]
    public async Task PlannerCoverage_DisabledCapabilityRemainsUnavailable()
    {
        using var harness = Batch7F6Harness.Build(browserEnabled: false);
        var plan = Batch7F6Harness.Plan("p-disabled",
            Batch7F6Harness.Step(0, "page", CapabilityId.ExtractPageContent));
        Assert.False(harness.Availability.IsAvailable(CapabilityId.ExtractPageContent));

        var observation = await RunPlannerTurnAsync(harness, "read this page", plan);

        Assert.Empty(observation.Invoked);
        Assert.NotEqual(TurnOutcomeKind.Success, observation.Outcome!.Kind);
    }
}
