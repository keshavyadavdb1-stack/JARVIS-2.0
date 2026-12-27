using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// RRF-002: a step that says "it" acts on what an earlier step of the same command produced, through the
/// plan's output binding, and on nothing else.
/// </summary>
public sealed partial class CompoundCommandIntegrationTests
{
    private static CapabilityResult Launched(string target, string app = "app") =>
        CapabilityResult.Success(new { appIdentifier = app, target, pid = (int?)null });

    private static FakeForeground Showing(string process, string title = "") =>
        new(new ForegroundInfo(7, process, title, DateTime.Now.AddHours(-1)));

    [Theory]
    [InlineData("Open Calculator and then bring it into focus", "CAP-WIN-001")]
    [InlineData("Open Calculator and focus it", "CAP-WIN-001")]
    [InlineData("calculator kholo aur isko saamne lao", "CAP-WIN-001")]
    [InlineData("कैलकुलेटर खोलो और उसे सामने लाओ", "CAP-WIN-001")]
    [InlineData("Open Calculator and minimize it", "CAP-WIN-004")]
    [InlineData("calculator kholo aur use minimize karo", "CAP-WIN-004")]
    [InlineData("Open Calculator and then close that application", "CAP-WIN-007")]
    public async Task LaterStep_ActsOnTheLaunchedProcess(string command, string capability)
    {
        var h = Build(CapabilityId.LaunchApplication, new CapabilityId(capability));
        h.Orchestrator.ForegroundWindow = Showing("calc");
        h.Invoker.ResultQueue = new([Launched("calc.exe"), CapabilityResult.Success(new { windowTitle = "Calculator" })]);

        var (outcome, calls) = await RunTurn(h, command, Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(2, calls.Count);
        Assert.Equal(capability, calls[1].CapabilityId.Value);
        var arguments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(calls[1].Arguments);
        Assert.Equal("calc.exe", Assert.Single(arguments).Value);
        Assert.Equal("processName", arguments.Keys.Single());
    }

    [Fact]
    public async Task ThreeSteps_KeepTheSameWindow()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.FocusWindow, CapabilityId.MinimizeWindow);
        h.Orchestrator.ForegroundWindow = Showing("notepad");
        h.Invoker.ResultQueue = new([Launched("notepad.exe"),
            CapabilityResult.Success(new { windowTitle = "Untitled - Notepad" }), CapabilityResult.Success(new { windowTitle = "Untitled - Notepad" })]);

        var (outcome, calls) = await RunTurn(h, "Open Notepad, bring it forward and then minimize it", Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal([CapabilityId.LaunchApplication, CapabilityId.FocusWindow, CapabilityId.MinimizeWindow],
            calls.Select(call => call.CapabilityId));
        Assert.Equal("notepad.exe", ArgValue(calls[1], "processName"));
        Assert.Equal("Untitled - Notepad", ArgValue(calls[2], "windowPattern"));
    }

    [Fact]
    public async Task It_IsTheMostRecentWindow_NotAnEarlierOneOrAnotherKindOfThing()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.CreateFolder, CapabilityId.MinimizeWindow);
        h.Orchestrator.ForegroundWindow = Showing("calc");
        h.Invoker.ResultQueue = new([Launched("notepad.exe"), Launched("calc.exe"),
            CapabilityResult.Success(new { path = @"C:\T\x" }), CapabilityResult.Success("ok")]);

        var (_, calls) = await RunTurn(h,
            @"open notepad and then open calculator and then create folder C:\T\x and then minimize it", Guid.NewGuid());

        Assert.Equal("calc.exe", ArgValue(calls[3], "processName"));
    }

    [Theory]
    [InlineData(@"create folder C:\T\x and then minimize it")]
    [InlineData("go to example.com and then minimize it")]
    public async Task NoWindowInThisCommand_AsksInsteadOfUsingAnEarlierTurnsWindow(string command)
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.CreateFolder, CapabilityId.NavigateBrowser, CapabilityId.MinimizeWindow);
        var session = Guid.NewGuid();
        h.Invoker.ResultQueue = new([Launched("chrome.exe"), CapabilityResult.Success(new { path = @"C:\T\x", url = "https://example.com" })]);
        await RunTurn(h, "open chrome", session);

        var (outcome, calls) = await RunTurn(h, command, session);

        Assert.DoesNotContain(calls, call => call.CapabilityId == CapabilityId.MinimizeWindow);
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        Assert.Contains("Which app or window do you mean", outcome.AssistantText);
    }

    [Fact]
    public async Task Them_AfterTwoLaunches_AsksWhich()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.CloseWindow);
        h.Invoker.ResultQueue = new([Launched("notepad.exe"), Launched("calc.exe")]);

        var (outcome, calls) = await RunTurn(h, "open notepad and calculator and close them", Guid.NewGuid());

        Assert.DoesNotContain(calls, call => call.CapabilityId == CapabilityId.CloseWindow);
        Assert.Contains("more than one", outcome!.AssistantText);
    }

    [Theory]
    [InlineData("minimize it")]
    [InlineData("close that application")]
    [InlineData("isko saamne lao")]
    [InlineData("close window")]
    public async Task ReferenceWithNothingToReferTo_IsNeverUsedAsATitle(string command)
    {
        var h = Build(CapabilityId.MinimizeWindow, CapabilityId.CloseWindow, CapabilityId.FocusWindow);

        var (_, calls) = await RunTurn(h, command, Guid.NewGuid());

        Assert.Empty(calls);
    }

    [Fact]
    public async Task AnotherSessionsWindow_IsNotUsed()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.MinimizeWindow);
        h.Invoker.ResultToReturn = Launched("notepad.exe");
        await RunTurn(h, "open notepad", Guid.NewGuid());

        var (outcome, calls) = await RunTurn(h, "minimize it", Guid.NewGuid());

        Assert.DoesNotContain(calls, call => call.CapabilityId == CapabilityId.MinimizeWindow);
        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
    }

    [Fact]
    public async Task FailedLaunch_StopsItsDependentsButNotAnIndependentStep()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.FocusWindow, CapabilityId.SetSystemVolume);
        h.Invoker.ResultQueue = new([CapabilityResult.Failure(CapabilityFailureCause.NotFound, "Notepad isn't installed.")]);

        var (outcome, calls) = await RunTurn(h,
            "open notepad and then bring it into focus and then set volume to 30", Guid.NewGuid());

        Assert.Equal([CapabilityId.LaunchApplication, CapabilityId.SetSystemVolume], calls.Select(call => call.CapabilityId));
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        Assert.Contains("didn't complete", outcome.AssistantText);
    }

    [Fact]
    public async Task WindowStep_WaitsForTheLaunchedWindow_NotForAFixedTime()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.MinimizeWindow);
        var other = new ForegroundInfo(1, "brave", "News", DateTime.Now.AddHours(-1));
        // The window is behind the one in front until it is raised.
        h.Orchestrator.ForegroundWindow = new FakeForeground(other)
        { Behind = new ForegroundInfo(7, "notepad", "Untitled - Notepad", DateTime.Now.AddHours(-1)) };
        h.Invoker.ResultQueue = new([Launched("notepad.exe"), CapabilityResult.Success("ok")]);

        var (outcome, _) = await RunTurn(h, "open notepad and minimize it", Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(7, h.Orchestrator.ForegroundWindow.Current().Handle);
    }

    [Theory]
    [InlineData("calculator", true)]
    [InlineData("calc.exe", true)]
    [InlineData("photos", false)]
    public void PackagedAppInAFrame_IsRecognisedByItsOwnProcess(string launched, bool expected)
    {
        var frame = new ForegroundInfo(7, "CalculatorApp", "Calculator", DateTime.Now.AddHours(-1), 42, IsHosted: true);
        Assert.Equal(expected, LaunchedWindowWaiter.IsLaunchedApp(frame, DateTime.Now, [launched], allowFileAssociation: false));
    }

    [Fact]
    public async Task CopyIntoAFolderThatWasNotMade_SaysWhichStepWasSkipped()
    {
        var h = Build(CapabilityId.CreateFolder, CapabilityId.CopyFile);
        h.Invoker.ResultQueue = new([CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, "Outside the scope.")]);

        var (outcome, calls) = await RunTurn(h, @"create a folder C:\T\Out and then copy C:\T\Notes.txt into it", Guid.NewGuid());

        Assert.Equal(CapabilityId.CreateFolder, Assert.Single(calls).CapabilityId);
        Assert.Contains(@"I skipped ""copy C:\T\Notes.txt into it""", outcome!.AssistantText);
    }

    [Fact]
    public async Task FolderFromAnEarlierStep_IsTheCopyDestination()
    {
        var h = Build(CapabilityId.CreateFolder, CapabilityId.CopyFile);
        h.Invoker.ResultQueue = new([CapabilityResult.Success(new { path = @"C:\T\Out" }), CapabilityResult.Success("ok")]);

        var (_, calls) = await RunTurn(h, @"create a folder C:\T\Out and then copy C:\T\Notes.txt into it", Guid.NewGuid());

        Assert.Equal(@"C:\T\Notes.txt", ArgValue(calls[1], "sourcePath"));
        Assert.Equal(@"C:\T\Out", ArgValue(calls[1], "destinationPath"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(2)]
    public async Task FoundFile_IsItOnlyWhenThereIsOne(int count)
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.ReadFileContent);
        h.Invoker.ResultQueue = new([CapabilityResult.Success(new { Files = Enumerable.Range(1, count).Select(n => $@"C:\T\{n}.txt").ToArray() }),
            CapabilityResult.Success(new { path = @"C:\T\1.txt", text = "hello" })]);

        var (_, calls) = await RunTurn(h, "find files named report and then read it", Guid.NewGuid());

        var read = calls.Where(call => call.CapabilityId == CapabilityId.ReadFileContent).ToArray();
        if (count == 1) Assert.Equal(@"C:\T\1.txt", ArgValue(Assert.Single(read), "path"));
        else Assert.Empty(read);
    }
}

/// <summary>AUD-008 in the engine: bound and iterated values are checked before anyone is asked to approve.</summary>
public sealed class BoundArgumentValidationTests
{
    private sealed class CheckingInvoker(Func<object, CapabilityResult?> check) : IInvokeCapability, ICapabilityArgumentValidation
    {
        public int Invoked { get; private set; }
        public CapabilityResult? ValidateArguments(CapabilityId capabilityId, object arguments) => check(arguments);
        public Task<CapabilityResult> InvokeAsync(CapabilityId capabilityId, object arguments,
            JARVIS.Contracts.Authorization.AuthorizationToken authorizationToken, CorrelationId correlationId,
            string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            Invoked++;
            return Task.FromResult(CapabilityResult.Success("ok"));
        }
    }

    [Fact]
    public async Task InvalidBoundValue_IsRefusedBeforeAuthorizationAndDispatch()
    {
        var run = new LocalTaskOrchestrator.ExecutionRun(null);
        run.Outputs["step-0"] = System.Text.Json.JsonSerializer.SerializeToElement(new { path = 42 });
        var invoker = new CheckingInvoker(arguments =>
            ((IReadOnlyDictionary<string, object>)arguments)["path"] is string ? null
                : CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "Invalid type for 'path'."));
        var asked = 0;
        var plan = new ExecutionPlan
        {
            PlanId = "p", OriginalRequest = "r", Goal = "g", Version = 1, MaxStepBudget = 2, TimeBudget = TimeSpan.FromSeconds(5),
            MaxRiskTier = RiskTier.Low, RequiresConfirmation = false, IsAiGenerated = false,
            Steps =
            [
                new ExecutionStep
                {
                    StepIndex = 1, CapabilityId = CapabilityId.ReadFileContent, Arguments = new Dictionary<string, object>(),
                    InputBindings = [new StepInputBinding("path", "step-0", "path")], DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent, Timeout = TimeSpan.FromSeconds(5)
                }
            ]
        };

        var result = await LocalTaskOrchestrator.ExecuteInteractiveStepAsync(plan, run, CorrelationId.New(), Guid.NewGuid(), true,
            invoker, (_, _) => { asked++; throw new InvalidOperationException("must not be asked"); }, null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, _ => Task.CompletedTask, default);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.CapabilityResult!.FailureCause);
        Assert.Equal(0, asked);
        Assert.Equal(0, invoker.Invoked);
    }
}
