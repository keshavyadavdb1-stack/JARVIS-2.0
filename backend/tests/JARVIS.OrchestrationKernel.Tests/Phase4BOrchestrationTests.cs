using System.Collections;
using JARVIS.CapabilityPlatform;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Phase 4B: verifies the shared request structure on the real orchestrator routes with
/// simulated providers and recording handlers (no real app launches or provider calls).
/// </summary>
public sealed class Phase4BOrchestrationTests
{
    private const string CopyWithoutOpening =
        "copy each of the files from \"C:\\src\" to \"C:\\dst\" without opening anything";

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

    private static object? Argument(object arguments, string key) =>
        arguments is IReadOnlyDictionary<string, object> readOnly
            ? readOnly.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value
            : arguments is IDictionary<string, object> dictionary
                ? dictionary.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value
                : null;

    private static RecordingHandler RegisterLaunch(Batch7F6Harness.HarnessServices harness) =>
        RegisterFake(harness, CapabilityId.LaunchApplication, LaunchApplicationHandler.Metadata,
            _ => CapabilityResult.Success(new Dictionary<string, object> { ["launched"] = true }));

    private static string[] InvokedIds(Batch7F6Harness.TurnObservation observation) =>
        observation.Invocations.Select(i => i.CapabilityId).ToArray();

    [Fact]
    public async Task MultipleInformationOutputs_RunLocallyInOrderWithoutProvider()
    {
        using var harness = Batch7F6Harness.Build();
        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me the time, CPU usage and available RAM together.");

        Assert.Equal(TurnOutcomeKind.Success, observation.Outcome!.Kind);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(0, observation.PlanCalls);
        Assert.Equal(
            [CapabilityId.GetCurrentTime.Value, CapabilityId.GetCpuInfo.Value, CapabilityId.GetMemoryInfo.Value],
            InvokedIds(observation));
        var structure = CompoundCommandParser.ParseStructure(
            "Tell me the time, CPU usage and available RAM together.");
        Assert.Contains("together", structure.Modifiers);
        Assert.DoesNotContain(structure.Clauses,
            clause => clause.Text.Contains("together", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BeforeOrdering_PreservesStructureAndExecutesMainActionFirst()
    {
        using var harness = Batch7F6Harness.Build();
        var folder = Path.Combine(Path.GetTempPath(), "jarvis-phase4b-" + Guid.NewGuid().ToString("N")[..8]);
        var text = $"Before creating folder \"{folder}\", tell me the current time.";
        var structure = CompoundCommandParser.ParseStructure(text);
        var ordering = Assert.Single(structure.Ordering);
        Assert.Equal((0, 1, "before"), (ordering.EarlierIndex, ordering.LaterIndex, ordering.Kind));

        try
        {
            var observation = await Batch7F6Harness.RunTurnAsync(harness, text);

            Assert.True(Directory.Exists(folder), "the requested folder was not created");
            Assert.Equal([CapabilityId.GetCurrentTime.Value, CapabilityId.CreateFolder.Value],
                InvokedIds(observation));
            Assert.Equal(0, observation.ProviderCalls);
            Assert.Equal(0, observation.PlanCalls);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task DiscourseMarker_DispatchesTheSingleTarget()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        var observation = await Batch7F6Harness.RunTurnAsync(harness, "Actually, open Notepad instead.");

        Assert.Equal("LaunchApplication", observation.Classification.IntentName);
        Assert.False(observation.Classification.IsLocalCompound);
        var call = Assert.Single(launch.Calls);
        Assert.Equal("notepad", Argument(call, "appIdentifier")?.ToString(), ignoreCase: true);
        Assert.Equal([CapabilityId.LaunchApplication.Value], InvokedIds(observation));
        Assert.Equal(0, observation.ProviderCalls);
    }

    [Theory]
    [InlineData("Open Calculator, but don't open Notepad.", "calculator")]
    [InlineData("Calculator kholo, lekin Notepad mat kholna.", "calculator")]
    public async Task MixedPolarity_ExecutesTheAllowedActionAndSkipsTheProhibitedOne(string text, string expectedApp)
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        var observation = await Batch7F6Harness.RunTurnAsync(harness, text);

        var call = Assert.Single(launch.Calls);
        Assert.Equal(expectedApp, Argument(call, "appIdentifier")?.ToString(), ignoreCase: true);
        Assert.Equal([CapabilityId.LaunchApplication.Value], InvokedIds(observation));
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Contains("Skipped", observation.Outcome!.AssistantText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WholeSentenceProhibition_DoesNotSuppressThePositiveQueryOrLaunchAnything()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        RegisterFake(harness, CapabilityId.ListOpenWindows, ListOpenWindowsHandler.Metadata,
            _ => CapabilityResult.Success(new[] { new { Title = "Notepad", ProcessName = "notepad" } }));

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Don't open anything. Just tell me which applications are running.");

        Assert.Empty(launch.Calls);
        Assert.Equal([CapabilityId.ListOpenWindows.Value], InvokedIds(observation));
        Assert.Equal(0, observation.ProviderCalls);
        var text = observation.Outcome!.AssistantText;
        Assert.Contains("Skipped", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Found 1", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConditionalQueryWithoutOpening_IsReadOnlyAndReportsTheFinding()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        RegisterFake(harness, CapabilityId.ListRunningProcesses, ListRunningProcessesHandler.Metadata,
            _ => CapabilityResult.Success(new
            {
                processes = new[] { new { Id = 1, ProcessName = "notepad" } },
                count = 1
            }));
        RegisterFake(harness, CapabilityId.ListOpenWindows, ListOpenWindowsHandler.Metadata,
            _ => CapabilityResult.Success(new[] { new { Title = "Notepad", ProcessName = "notepad" } }));

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Check whether Notepad is running without opening it.");

        Assert.Empty(launch.Calls);
        Assert.Contains(TurnState.Presented, observation.States);
        Assert.All(observation.Invocations, invocation =>
            Assert.Contains(invocation.CapabilityId, new[]
            {
                CapabilityId.ListRunningProcesses.Value,
                CapabilityId.ListOpenWindows.Value
            }));
        Assert.Contains("Notepad is open", observation.Outcome!.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, observation.ProviderCalls);
    }

    [Fact]
    public async Task UnresolvedPositiveClause_ClarifiesLocallyWithoutStartingTheRest()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Tell me the time and make me a sandwich.");

        Assert.Equal(TurnOutcomeKind.Clarify, observation.Outcome!.Kind);
        Assert.Contains("make me a sandwich", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(launch.Calls);
        Assert.Empty(observation.Invocations);
        Assert.Equal(0, observation.ProviderCalls);
        Assert.Equal(0, observation.PlanCalls);
    }

    [Fact]
    public async Task SwitchBack_KeepsTheThreeActionsInOrder()
    {
        using var harness = Batch7F6Harness.Build();
        var launch = RegisterLaunch(harness);
        var focus = RegisterFake(harness, CapabilityId.FocusWindow, FocusWindowHandler.Metadata,
            _ => CapabilityResult.Success(new Dictionary<string, object> { ["focused"] = true }));

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "Open Notepad, open Calculator, and then switch back to Notepad.");

        Assert.Equal(2, launch.Calls.Count);
        Assert.Equal("notepad", Argument(launch.Calls[0], "appIdentifier")?.ToString(), ignoreCase: true);
        Assert.Equal("calculator", Argument(launch.Calls[1], "appIdentifier")?.ToString(), ignoreCase: true);
        var focused = Assert.Single(focus.Calls);
        Assert.Equal("notepad", Argument(focused, "windowPattern")?.ToString(), ignoreCase: true);
        Assert.Equal(
            [CapabilityId.LaunchApplication.Value, CapabilityId.LaunchApplication.Value, CapabilityId.FocusWindow.Value],
            InvokedIds(observation));
        Assert.Equal(0, observation.ProviderCalls);
    }

    [Fact]
    public async Task PlannerCoverage_RejectsWrongArgumentValue()
    {
        using var harness = Batch7F6Harness.Build();
        harness.Planner.PlanToReturn = Batch7F6Harness.Plan("p-wrong-arg",
            Batch7F6Harness.Step(0, "copy", CapabilityId.CopyFile,
                new Dictionary<string, object>
                {
                    ["sourcePath"] = "wrong-source",
                    ["destinationPath"] = "C:\\dst"
                }));

        var observation = await Batch7F6Harness.RunTurnAsync(harness, CopyWithoutOpening);

        Assert.Equal(1, observation.PlanCalls);
        Assert.Equal(TurnOutcomeKind.Failed, observation.Outcome!.Kind);
        Assert.Contains("required argument value", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(observation.Invocations);
    }

    [Fact]
    public async Task PlannerCoverage_RejectsProhibitedStep()
    {
        using var harness = Batch7F6Harness.Build();
        harness.Planner.PlanToReturn = Batch7F6Harness.Plan("p-prohibited",
            Batch7F6Harness.Step(0, "copy", CapabilityId.CopyFile,
                new Dictionary<string, object>
                {
                    ["sourcePath"] = "each of the files from \"C:\\src\"",
                    ["destinationPath"] = "C:\\dst"
                }),
            Batch7F6Harness.Step(1, "time", CapabilityId.GetCurrentTime));

        var observation = await Batch7F6Harness.RunTurnAsync(harness,
            "copy each of the files from \"C:\\src\" to \"C:\\dst\" without changing anything");

        Assert.Equal(1, observation.PlanCalls);
        Assert.Equal(TurnOutcomeKind.Failed, observation.Outcome!.Kind);
        Assert.Contains("forbade", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(observation.Invocations);
    }

    [Fact]
    public async Task PlannerCoverage_RejectsUnrelatedStep()
    {
        using var harness = Batch7F6Harness.Build();
        harness.Planner.PlanToReturn = Batch7F6Harness.Plan("p-unrelated",
            Batch7F6Harness.Step(0, "copy", CapabilityId.CopyFile,
                new Dictionary<string, object>
                {
                    ["sourcePath"] = "each of the files from \"C:\\src\"",
                    ["destinationPath"] = "C:\\dst"
                }),
            Batch7F6Harness.Step(1, "time", CapabilityId.GetCurrentTime));

        var observation = await Batch7F6Harness.RunTurnAsync(harness, CopyWithoutOpening);

        Assert.Equal(1, observation.PlanCalls);
        Assert.Equal(TurnOutcomeKind.Failed, observation.Outcome!.Kind);
        Assert.Contains("unrelated action", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(observation.Invocations);
    }

    [Fact]
    public async Task PlannerCoverage_RejectsMissingRequiredTarget()
    {
        using var harness = Batch7F6Harness.Build();
        harness.Planner.PlanToReturn = Batch7F6Harness.Plan("p-missing-target",
            Batch7F6Harness.Step(0, "copy", CapabilityId.CopyFile,
                new Dictionary<string, object> { ["overwrite"] = true }));

        var observation = await Batch7F6Harness.RunTurnAsync(harness, CopyWithoutOpening);

        Assert.Equal(1, observation.PlanCalls);
        Assert.Equal(TurnOutcomeKind.Failed, observation.Outcome!.Kind);
        Assert.Contains("Required argument", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sourcePath", observation.Outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(observation.Invocations);
    }

    [Fact]
    public async Task UnresolvedDeleteConstraint_FailsClosedBeforePlanning()
    {
        const string text = "copy each of the files from \"C:\\src\" to \"C:\\dst\" without deleting it";
        var structure = CompoundCommandParser.ParseStructure(text);
        var constraint = Assert.Single(structure.NegativeConstraints);
        Assert.True(constraint.Unresolved, "an unresolvable prohibition must be marked unresolved");
        Assert.True(structure.HasUnresolvedNegativeConstraint);
        Assert.True(constraint.Prohibits(CapabilityId.DeleteFile,
            new Dictionary<string, object> { ["path"] = "C:\\src\\file.txt" }));

        using var harness = Batch7F6Harness.Build();
        harness.Planner.PlanToReturn = Batch7F6Harness.Plan("p-delete",
            Batch7F6Harness.Step(0, "copy", CapabilityId.CopyFile,
                new Dictionary<string, object>
                {
                    ["sourcePath"] = "each of the files from \"C:\\src\"",
                    ["destinationPath"] = "C:\\dst"
                }),
            Batch7F6Harness.Step(1, "delete", CapabilityId.DeleteFile,
                new Dictionary<string, object> { ["path"] = "C:\\src\\file.txt" }));

        var observation = await Batch7F6Harness.RunTurnAsync(harness, text);

        Assert.Equal(0, observation.PlanCalls);
        Assert.Contains(TurnState.Clarifying, observation.States);
        Assert.Empty(observation.Invocations);
    }
}
