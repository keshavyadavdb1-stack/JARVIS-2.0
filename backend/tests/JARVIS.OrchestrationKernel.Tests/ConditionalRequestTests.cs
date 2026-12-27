using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;

namespace JARVIS.OrchestrationKernel.Tests;

public sealed partial class CompoundCommandIntegrationTests
{
    private static object Battery(int percent, bool present = true) =>
        new { IsPresent = present, ChargePercent = percent, IsCharging = false, IsOnAcPower = false };

    private static IntegrationHarness WithReadings(Func<CapabilityId, CapabilityResult> read)
    {
        var h = Build(CapabilityId.GetBatteryInfo, CapabilityId.GetWeather, CapabilityId.GetFileInfo, CapabilityId.ListRunningProcesses,
            CapabilityId.ListOpenWindows, CapabilityId.LaunchApplication, CapabilityId.GetCurrentTime, CapabilityId.ReadFileContent);
        h.Invoker.InvokeFixtureAsync = (id, _, _) => Task.FromResult(read(id));
        return h;
    }

    private static CapabilityResult Failure(CapabilityFailureCause cause, string message) => CapabilityResult.Failure(cause, message);

    [Theory]
    [InlineData(15, true, "The battery is at 15%, which is below 20%.")]
    [InlineData(20, false, "not below 20%")]
    [InlineData(80, false, "nothing to tell you")]
    public async Task BatteryConditionIsAnsweredFromTheReading(int percent, bool holds, string expected)
    {
        var h = WithReadings(_ => CapabilityResult.Success(Battery(percent)));
        var (outcome, calls) = await RunTurn(h, "If the battery is below 20%, tell me.", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Contains(expected, outcome.AssistantText);
        Assert.Equal(!holds, outcome.AssistantText!.Contains("nothing to tell you"));
        Assert.Equal(CapabilityId.GetBatteryInfo, Assert.Single(calls).CapabilityId);
        Assert.Equal(0, h.Generator.CallCount);
    }

    [Theory]
    [InlineData("If it is raining, open Calculator.", "Delhi: 🌧 +21°C", true)]
    [InlineData("If it is raining, open Calculator.", "Delhi: ☀️ +21°C", false)]
    [InlineData("open calculator unless it is raining", "Delhi: ☀️ +21°C", true)]
    [InlineData("open calculator unless it is raining", "Delhi: 🌦 +21°C", false)]
    [InlineData("agar baarish ho rahi hai to calculator kholo", "Delhi: ⛈ +21°C", true)]
    [InlineData("agar baarish ho rahi hai to calculator kholo", "Delhi: ⛅️ +21°C", false)]
    public async Task TheActionRunsOnlyWhenTheConditionHolds(string text, string report, bool runs)
    {
        var h = WithReadings(id => CapabilityResult.Success(id == CapabilityId.GetWeather
            ? new { location = "Delhi", summary = report, forecast = false } : new { target = "calculator" }));
        var (outcome, calls) = await RunTurn(h, text, Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(runs, calls.Any(c => c.CapabilityId == CapabilityId.LaunchApplication));
        Assert.Equal(!runs, outcome.AssistantText!.Contains("skipped"));
        Assert.Equal(0, h.Generator.CallCount);
    }

    [Theory]
    [InlineData("If it is raining, open Calculator.")]
    [InlineData("open calculator unless it is raining")]
    [InlineData("If it is raining, open Calculator, otherwise tell me the time.")]
    public async Task AnUnknownConditionRunsNeitherBranch(string text)
    {
        foreach (var weather in new[]
        {
            CapabilityResult.Success(new { location = "Delhi", summary = "Delhi: ✨ +10°C", forecast = false }),
            Failure(CapabilityFailureCause.ClientUnavailable, "Current weather is unavailable."),
            CapabilityResult.PartialSuccess("Only part of the report arrived."),
        })
        {
            var h = WithReadings(_ => weather);
            var (outcome, calls) = await RunTurn(h, text, Guid.NewGuid());
            Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
            Assert.Contains("haven't done anything", outcome.AssistantText);
            Assert.Equal(CapabilityId.GetWeather, Assert.Single(calls).CapabilityId);
        }
    }

    [Fact]
    public async Task ADeniedCheckIsReportedAsDeniedAndNothingRuns()
    {
        var h = WithReadings(_ => Failure(CapabilityFailureCause.Unauthorized, "You denied it."));
        var (outcome, calls) = await RunTurn(h, "If it is raining, open Calculator.", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Denied, outcome!.Kind);
        Assert.Single(calls);
    }

    [Fact]
    public async Task AFailedOrDeniedActionIsNotReportedAsDone()
    {
        foreach (var (cause, kind) in new[] { (CapabilityFailureCause.Unauthorized, TurnOutcomeKind.Denied), (CapabilityFailureCause.ClientUnavailable, TurnOutcomeKind.Failed) })
        {
            var h = WithReadings(id => id == CapabilityId.GetBatteryInfo ? CapabilityResult.Success(Battery(10)) : Failure(cause, "It did not open."));
            var (outcome, calls) = await RunTurn(h, "if the battery is below 20%, open calculator", Guid.NewGuid());
            Assert.Equal(kind, outcome!.Kind);
            Assert.Contains("below 20%", outcome.AssistantText);
            Assert.Equal(2, calls.Count);
        }
    }

    [Fact]
    public async Task CancellingDuringTheCheckNeverStartsTheAction()
    {
        var h = WithReadings(_ => CapabilityResult.Success(Battery(10)));
        using var cancel = new CancellationTokenSource();
        h.Invoker.InvokeFixtureAsync = async (id, _, ct) =>
        {
            cancel.Cancel();
            await Task.Delay(5, CancellationToken.None);
            return CapabilityResult.Success(Battery(10));
        };
        try { await RunTurn(h, "if the battery is below 20%, open calculator", Guid.NewGuid(), cancel); }
        catch (OperationCanceledException) { }
        Assert.DoesNotContain(h.Invoker.Invocations, c => c.CapabilityId == CapabilityId.LaunchApplication);
    }

    [Theory]
    [InlineData("CalculatorApp", "Calculator", false)]
    [InlineData("notepad", "Untitled - Notepad", true)]
    [InlineData("brave", "Calculator - Google Search - Brave", true)]
    public async Task OpenOnlyIfNotRunningLooksAtTheRealApp(string process, string title, bool opens)
    {
        var h = WithReadings(id => id == CapabilityId.ListRunningProcesses ? CapabilityResult.Success(new { processes = Array.Empty<object>(), count = 0 })
            : id == CapabilityId.ListOpenWindows ? CapabilityResult.Success(new[] { new { Title = title, ProcessName = process } })
            : CapabilityResult.Success(new { target = "calculator" }));
        var (outcome, calls) = await RunTurn(h, "Open Calculator only if it is not already running.", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(opens, calls.Any(c => c.CapabilityId == CapabilityId.LaunchApplication));
    }

    [Fact]
    public async Task AFileIsReadOnlyWhenItExists()
    {
        const string text = "If C:\\Work\\a.txt exists, read it.";
        var missing = WithReadings(_ => Failure(CapabilityFailureCause.NotFound, "Not found"));
        var (skipped, _) = await RunTurn(missing, text, Guid.NewGuid());
        Assert.Contains("doesn't exist", skipped!.AssistantText);
        Assert.DoesNotContain(missing.Invoker.Invocations, c => c.CapabilityId == CapabilityId.ReadFileContent);

        var blocked = WithReadings(_ => Failure(CapabilityFailureCause.NoAuthorizedScope, "Outside the allowed folders"));
        var (unknown, _) = await RunTurn(blocked, text, Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Clarify, unknown!.Kind);

        var present = WithReadings(id => CapabilityResult.Success(id == CapabilityId.GetFileInfo
            ? new { path = "C:\\Work\\a.txt", type = "file" } : new { path = "C:\\Work\\a.txt", content = "known line" }));
        var (_, calls) = await RunTurn(present, text, Guid.NewGuid());
        Assert.Equal([CapabilityId.GetFileInfo, CapabilityId.ReadFileContent], calls.Select(c => c.CapabilityId));
    }

    [Theory]
    [InlineData("If unicorns are flying, open Calculator.")]
    [InlineData("If the test folder exists, read the designated test file.")]
    [InlineData("If the previous operation failed, stop.")]
    [InlineData("open notepad and if it is raining open calculator")]
    public async Task AConditionThatCannotBeCheckedStartsNothing(string text)
    {
        var h = WithReadings(_ => CapabilityResult.Success("ok"));
        var (outcome, calls) = await RunTurn(h, text, Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(calls);
        Assert.Equal(0, h.Generator.CallCount);
    }

    [Fact]
    public async Task EveryItemOfAListIsAnsweredOrAskedAbout()
    {
        var h = Build(CapabilityId.GetCurrentTime, CapabilityId.GetMemoryInfo, CapabilityId.GetCpuInfo);
        var (outcome, calls) = await RunTurn(h, "Tell me the time, date and available memory.", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal([CapabilityId.GetCurrentTime, CapabilityId.GetCurrentTime, CapabilityId.GetMemoryInfo], calls.Select(c => c.CapabilityId));
        Assert.Equal(3, outcome.Segments!.Count);

        var (asked, _) = await RunTurn(Build(CapabilityId.GetCpuInfo), "show cpu usage and unicorn level", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Clarify, asked!.Kind);
        Assert.Contains("unicorn level", asked.AssistantText);
    }
}
