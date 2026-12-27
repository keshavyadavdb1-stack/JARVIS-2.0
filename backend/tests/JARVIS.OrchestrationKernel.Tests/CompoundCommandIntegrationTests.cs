using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// End-to-end acceptance tests for compound command routing (FEAT-001).
///
/// Architecture under test:
///   TurnOrchestrator.RunDeterministicAsync -> CompoundCommandParser.TrySplit
///   -> per-segment synchronous classification (deterministic matching and
///   pronoun resolution) -> per-step authorization
///   (IFC-PT-01) -> sequential execution with no cascade and per-segment
///   reporting. Entity tracking happens after each successful segment so a
///   later segment's pronoun resolves to an earlier segment's entity (OS-9).
///
/// Tests route through the asynchronous classifier, then drive the turn
/// orchestrator with the classification and observe capability invocations.
/// </summary>
public sealed partial class CompoundCommandIntegrationTests
{
    [Theory]
    [InlineData("London mein kal baarish hogi? Aur London mein kitne baje hain?", "CAP-EXT-001", "CAP-SYS-006")]
    [InlineData("आज की तारीख क्या है और कितनी RAM इस्तेमाल हो रही है?", "CAP-SYS-006", "CAP-SYS-013")]
    public async Task PostFix_MultilingualCompoundKeepsBothActions(string input, string first, string second)
    {
        var h = Build(new CapabilityId(first), new CapabilityId(second));
        var (outcome, calls) = await RunTurn(h, input, Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(new[] { first, second }, calls.Select(call => call.CapabilityId.Value));
    }

    [Theory]
    [InlineData("Remember that my QA signal is amber for this session only. Now recall QA signal.")]
    [InlineData("Remember my QA signal is amber is session ke liye. Ab QA signal yaad karo.")]
    [InlineData("Take a note that my QA signal is amber for this session only. Now recall QA signal.")]
    [InlineData("सिर्फ इस सेशन के लिए याद रखो कि my QA signal is amber। अब QA signal याद करो।")]
    public async Task PostFix_SessionLifetimeSurvivesSentenceBoundary(string input)
    {
        var h = Build(CapabilityId.CreateQuickNote, CapabilityId.RecallMemory);
        var (outcome, calls) = await RunTurn(h, input, Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(new[] { CapabilityId.CreateQuickNote, CapabilityId.RecallMemory }, calls.Select(call => call.CapabilityId));
        var args = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(calls[0].Arguments);
        Assert.Equal(true, args["sessionOnly"]);
        Assert.Equal("my QA signal is amber", args["text"]);
    }

    [Theory]
    [InlineData("Remember my QA signal is amber for a while")]
    [InlineData("Remember my QA signal is amber for the next hour")]
    public async Task PostFix_AmbiguousLifetimeDoesNotDispatchAQuickNote(string input)
    {
        var h = Build(CapabilityId.CreateQuickNote);
        var (outcome, calls) = await RunTurn(h, input, Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task PostFix_UnsupportedStepsHaveTheirOwnDisposition()
    {
        var h = Build(CapabilityId.GetMemoryInfo);
        var (partial, calls) = await RunTurn(h, "How many tabs are open and how much RAM am I using?", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.PartialSuccess, partial!.Kind);
        Assert.Contains("Counting open browser tabs isn't supported.", partial.AssistantText);
        Assert.Equal(CapabilityId.GetMemoryInfo, Assert.Single(calls).CapabilityId);

        var (unsupported, _) = await RunTurn(Build(), "How many tabs are open and what is my latest download?", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Unsupported, unsupported!.Kind);
    }

    [Fact]
    public async Task PostFix_ContradictoryMemoryRestrictionPreventsWrite()
    {
        var h = Build(CapabilityId.CreateQuickNote);
        var (outcome, calls) = await RunTurn(h,
            "Remember my QA signal is amber but do not save that in memory", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("Show all my reminders but do not cancel them")]
    [InlineData("Do not cancel any reminders, just show all my reminders")]
    public async Task PostFix_ReminderListingCanHonorAnExplicitNegation(string command)
    {
        var h = Build(CapabilityId.ListReminders, CapabilityId.CancelSchedule);
        var (outcome, calls) = await RunTurn(h, command, Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(CapabilityId.ListReminders, Assert.Single(calls).CapabilityId);
    }

    // ── Test harness ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Open Calculator and then open Notepad and stop if any step fails", 1)]
    [InlineData("Open Calculator and focus it. If opening fails, do not continue.", 1)]
    [InlineData("Open Calculator and then open Notepad, but complete the remaining independent tasks even if one fails.", 2)]
    [InlineData("Open Calculator and then open Notepad, but skip dependent actions if a prerequisite fails.", 2)]
    public async Task FailureInstructionControlsTheRemainingSteps(string command, int expectedCalls)
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.FocusWindow);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>(
            [CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable, "Fixture application unavailable"),
                CapabilityResult.Success(new { target = "notepad" })]);

        var (outcome, calls) = await RunTurn(h, command, Guid.NewGuid());
        Assert.Equal(expectedCalls, calls.Count);
        Assert.All(calls, call => Assert.Equal(CapabilityId.LaunchApplication, call.CapabilityId));
        Assert.Equal(expectedCalls == 1 ? TurnOutcomeKind.Failed : TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        if (expectedCalls == 1) Assert.Contains("Skipped", outcome.AssistantText);
    }

    [Fact]
    public async Task SeveralLaunchedAppsDoNotMakeThemAnAuthorizedWindowTarget()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.CloseWindow);
        var (outcome, calls) = await RunTurn(h,
            "Open Notepad and open Calculator and then close them", Guid.NewGuid());

        Assert.DoesNotContain(calls, call => call.CapabilityId == CapabilityId.CloseWindow);
        Assert.NotEqual(TurnOutcomeKind.Success, outcome!.Kind);
    }

    private sealed record IntegrationHarness(
        TurnOrchestrator Orchestrator,
        RequestClassifier Classifier,
        EntityContextStack Stack,
        EntityContextTracker EntityTracker,
        FakeInvoker Invoker,
        FakeRegistry Registry,
        FakeGenerator Generator);

    private static IntegrationHarness Build(params CapabilityId[] capabilities) => BuildWith(null, capabilities);

    private static IntegrationHarness BuildWith(ITaskPlanner? taskPlanner, CapabilityId[] capabilities)
    {
        var caps = capabilities.Length == 0
            ? new[] { CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser }
            : capabilities;

        var stack   = new EntityContextStack(capacity: 16);
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);
        var registry = new FakeRegistry();
        foreach (var cap in caps)
            registry.Register(FakeRegistry.Metadata(cap, RiskTier.Low));

        var generator = new FakeGenerator();
        var pronounResolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: new AIIntentClassifier(generator, registry, NullLogger<AIIntentClassifier>.Instance),
            entityContext: tracker,
            pronounResolver: pronounResolver);

        var policy = new ScriptedPolicy();
        foreach (var cap in caps)
            policy.Set(cap, ScriptedPolicy.Mode.AlwaysAuthorized);

        var invoker = new FakeInvoker();
        var bus = new NoopEventBus();

        var orchestrator = new TurnOrchestrator(
            classifier,
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            generator,
            new FakeProposePlan(),
            new NoopLogger(),
            bus,
            new ScriptedPromptSurface(),
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            tracker,
            taskPlanner: taskPlanner);
        // Never read the real desktop: by default a launched app comes to the front at once.
        orchestrator.ForegroundWindow = new FakeForeground(new ForegroundInfo(2, "notepad", "Notepad", DateTime.MaxValue));

        return new IntegrationHarness(orchestrator, classifier, stack, tracker, invoker, registry, generator);
    }

    /// <summary>
    /// Runs a turn by classifying the whole text (to build the routing ticket),
    /// then driving the orchestrator. Returns the final outcome, all invocations,
    /// and the per-call arguments.
    /// </summary>
    private static async Task<(TurnOutcome? Outcome, IReadOnlyList<FakeInvoker.Invocation> Invocations)>
        RunTurn(IntegrationHarness h, string text, Guid sessionId, CancellationTokenSource? cancelAfterFirstStep = null)
    {
        var corr = CorrelationId.New();
        var sessionRef = new SessionContextReference(sessionId, corr);

        // Use the desktop entry point so the fake gateway also detects intent classification calls.
        var ticket = await h.Classifier.ClassifyAsync(text, sessionRef);

        var request = new ClassifiedRequest
        {
            CorrelationId     = corr,
            OriginalText      = text,
            SessionId         = sessionId,
            IsAttendedSession = true,
            Classification    = new RequestClassification
            {
                Type         = ticket.RequestType,
                IntentName    = ticket.IntentName,
                CapabilityId  = ticket.CapabilityId,
                Entities      = ticket.ExtractedEntities as IReadOnlyDictionary<string, object>,
                Confidence    = ticket.Confidence,
                IsAiClassified = ticket.IsAiClassified
            }
        };

        TurnOutcome? finalOutcome = null;
        await foreach (var update in h.Orchestrator.OrchestrateAsync(request, cancelAfterFirstStep?.Token ?? default))
        {
            if (update.State == TurnState.Understood && h.Invoker.Invocations.Count == 1)
                cancelAfterFirstStep?.Cancel();
            if (update.FinalOutcome is not null)
                finalOutcome = update.FinalOutcome;
        }

        if (ticket.IsLocalCompound)
            Assert.Equal(0, h.Generator.CallCount);
        return (finalOutcome, h.Invoker.Invocations.ToList());
    }

    [Fact]
    public async Task SinglePartialResultRetainsItsOutcomeAndDetail()
    {
        var h = Build(CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.PartialSuccess("Only the first word was sent.");
        var (outcome, _) = await RunTurn(h, "type hello world", Guid.NewGuid());
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome?.Kind);
        Assert.Contains("Only the first word was sent", outcome!.AssistantText);
    }

    [Theory]
    [InlineData("Type hello world.", "hello world.")]
    [InlineData("Open Notepad and type hello world.", "hello world.")]
    [InlineData("Open Notepad and type exactly: Hello World!", "Hello World!")]
    [InlineData("Open Notepad and type: Project Alpha 8462.", "Project Alpha 8462.")]
    [InlineData("Open Notepad and type: The meeting starts at 10:30 AM.", "The meeting starts at 10:30 AM.")]
    [InlineData("Open Notepad and type: JARVIS is working.", "JARVIS is working.")]
    [InlineData("Open Notepad and type: Keep  TWO spaces; then open the report.", "Keep  TWO spaces; then open the report.")]
    public async Task LiteralTypingReachesTheInvokerUnchanged(string input, string expected)
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        var (_, calls) = await RunTurn(h, input, Guid.NewGuid());
        var typed = Assert.Single(calls, call => call.CapabilityId == CapabilityId.TypeText);
        Assert.Equal(expected, ArgValue(typed, "text"));
        Assert.Equal(0, h.Generator.CallCount);
    }

    private static string ArgValue(FakeInvoker.Invocation inv, string key)
    {
        var args = inv.Arguments as IDictionary<string, object>;
        if (args is not null && args.TryGetValue(key, out var val))
            return val?.ToString() ?? string.Empty;
        return string.Empty;
    }

    [Fact]
    public async Task NegatedFileCreationCannotOverrideSkipInNestedChain()
    {
        var h = Build(CapabilityId.CreateFile, CapabilityId.GetCurrentTime);
        var (outcome, calls) = await RunTurn(h,
            "create file allowed.txt but don't create file forbidden.txt, then tell me the time", Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(new[] { CapabilityId.CreateFile, CapabilityId.GetCurrentTime }, calls.Select(call => call.CapabilityId));
        Assert.Equal("allowed.txt", ArgValue(calls[0], "path"));
        Assert.Contains("won't", outcome.AssistantText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyItUsesTheCurrentLookupAndNeverAnOlderFile(bool found)
    {
        var h = Build(CapabilityId.GetFileInfo, CapabilityId.CopyFile, CapabilityId.CreateFile);
        var session = Guid.NewGuid();
        await h.EntityTracker.TrackEntityAsync(session, CapabilityId.CreateFile,
            new { path = @"C:\Users\Test\older.txt" }, CorrelationId.New());
        h.Invoker.ResultQueue = new Queue<CapabilityResult>(
        [
            found ? CapabilityResult.Success(new { path = @"C:\Users\Test\verified.txt" })
                  : CapabilityResult.Failure(CapabilityFailureCause.NotFound, "The source file was missing.")
        ]);

        var (outcome, calls) = await RunTurn(h,
            "get file info requested.txt then copy it to output.txt then create file independent.txt", session);

        Assert.Contains(calls, call => call.CapabilityId == CapabilityId.CreateFile);
        if (found)
        {
            var copy = Assert.Single(calls, call => call.CapabilityId == CapabilityId.CopyFile);
            Assert.Equal(@"C:\Users\Test\verified.txt", ArgValue(copy, "sourcePath"));
            Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        }
        else
        {
            Assert.DoesNotContain(calls, call => call.CapabilityId == CapabilityId.CopyFile);
            Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
            Assert.Contains("skipped the copy", outcome.AssistantText);
        }
    }

    private static bool ArgContains(FakeInvoker.Invocation inv, string key, string fragment)
        => ArgValue(inv, key).Contains(fragment, StringComparison.OrdinalIgnoreCase);

    // ── (a) open chrome and go to example.com → LaunchApplication + NavigateBrowser ──
    //
    // The FEAT-001 criterion phrases this as "open chrome and go to google". The
    // existing DeterministicCommandMatcher (reference-only; not modified here)
    // routes the bare word "google" to WebSearch (CAP-SRCH-002) *before* the
    // NavigateBrowser "go to " keyword is reached, so "go to google" → WebSearch,
    // not NavigateBrowser. That matcher behavior is pre-existing and out of scope
    // for FEAT-001 (changing it would alter single-command routing). To exercise
    // the criterion's intent — a compound browser command invoking LaunchApplication
    // then NavigateBrowser — the second segment uses a NavigateBrowser-routing
    // target ("go to example.com" matches "go to " with no WebSearch keyword hit).

    // Since round 13 "open <browser> and go to <site>" is ONE action — the site opened in the
    // named browser (as two steps the site opened in the default browser).
    [Fact]
    public async Task OpenChrome_AndGoToSite_OpensTheSiteInChrome()
    {
        var h = Build(CapabilityId.OpenUrl, CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser);
        h.Invoker.ResultToReturn = CapabilityResult.Success("ok");

        var (outcome, invocations) = await RunTurn(h, "open chrome and go to example.com", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        var only = Assert.Single(invocations);
        Assert.Equal(CapabilityId.OpenUrl, only.CapabilityId);
        Assert.Equal("https://example.com", ArgValue(only, "url"));
        Assert.Equal("chrome", ArgValue(only, "browser"));
    }

    // ── (b) open notepad and type hello → LaunchApplication + TypeText ──
    // "type hello" ends with a greeting word and was once dropped as small talk ("Could not
    // understand 'type hello'"), so the text was never typed.

    [Fact]
    public async Task OpenNotepad_AndTypeHello_LaunchesThenTypes()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" });

        var (outcome, invocations) = await RunTurn(h, "open notepad and type hello", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(new[] { CapabilityId.LaunchApplication, CapabilityId.TypeText }, invocations.Select(x => x.CapabilityId));
        Assert.Equal("hello", ArgValue(invocations[1], "text"));
    }

    // Round 16: "wait N seconds" between steps pauses, runs nothing, and keeps the launch → type wait.
    [Fact]
    public async Task WaitStep_PausesBetweenSteps()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (outcome, invocations) = await RunTurn(h, "open notepad then wait 1 second and type Hello", Guid.NewGuid());
        sw.Stop();

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(new[] { CapabilityId.LaunchApplication, CapabilityId.TypeText }, invocations.Select(x => x.CapabilityId));
        Assert.Equal("Hello", ArgValue(invocations[1], "text"));
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(950), $"took {sw.Elapsed}");
        Assert.Contains("waited 1 second", outcome.AssistantText, StringComparison.OrdinalIgnoreCase);
    }

    // Round 16: typed text with "and" in it is typed as it is, in its own case.
    [Fact]
    public async Task TypedTextWithAnd_IsTypedWhole()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" });

        var (outcome, invocations) = await RunTurn(h, "open notepad, type Milk, Eggs and Bread", Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(new[] { CapabilityId.LaunchApplication, CapabilityId.TypeText }, invocations.Select(x => x.CapabilityId));
        Assert.Equal("Milk, Eggs and Bread", ArgValue(invocations[1], "text"));
    }

    // Round 16: a step JARVIS has no fixed command for goes to the AI planner (whole sentence);
    // with no plan, the known steps still run one by one.
    private sealed class NoPlanPlanner : ITaskPlanner
    {
        public List<string> Requests { get; } = [];
        public Task<PlanResult> CreatePlanAsync(string userRequest, IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
            ExecutionPlanConstraints constraints, CancellationToken ct = default)
        {
            Requests.Add(userRequest);
            return Task.FromResult(new PlanResult { Failed = true, FailureReason = "no plan" });
        }
    }

    [Fact]
    public async Task UnresolvedStep_AsksLocallyWithoutThePlanner()
    {
        var planner = new NoPlanPlanner();
        var h = BuildWith(planner, [CapabilityId.LaunchApplication]);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "whatsapp" });

        var (outcome, invocations) = await RunTurn(h, "open whatsapp and send hi to mom", Guid.NewGuid());

        Assert.Empty(planner.Requests);
        Assert.Equal(0, h.Generator.CallCount);
        Assert.Contains("What would you like me to do", outcome!.AssistantText);
        Assert.Empty(invocations);
        Assert.Equal(TurnOutcomeKind.Clarify, outcome!.Kind);
    }

    // Round 16 live: "create a folder called R16Test in documents and then tell me the time" ran the
    // AI plan but only answered "Completed 2 steps successfully." — the step replies were lost.
    [Fact]
    public void AiPlanReply_PreservesResultsWithoutStepLabels()
    {
        var now = DateTimeOffset.UtcNow;
        var result = new ExecutionPlanResult
        {
            PlanId = "p", Status = ExecutionPlanStatus.Completed, StartedAt = now, CompletedAt = now,
            CompletedStepCount = 2, FailedStepCount = 0, FinalResponse = "Completed 2 steps successfully.",
            StepResults =
            [
                new StepExecutionResult { StepIndex = 0, CapabilityId = CapabilityId.SetSystemVolume, Status = StepExecutionStatus.Completed,
                    CapabilityResult = CapabilityResult.Success(new { level = 30 }) },
                new StepExecutionResult { StepIndex = 1, CapabilityId = CapabilityId.TypeText, Status = StepExecutionStatus.Failed,
                    ErrorMessage = "The app I opened did not come to the front." }
            ]
        };

        var reply = TurnOrchestrator.WithStepReplies(result, result.FinalResponse!);

        Assert.Equal("Volume set to 30%. The app I opened did not come to the front.", reply);
        Assert.Equal("Volume set to 30%.", TurnOrchestrator.WithStepReplies(result with { StepResults = [result.StepResults[0]] }, "Done"));
    }

    [Theory]
    [InlineData("open brave search for youtube and play latest Dhanda Nyoliwala songs", "brave", "Brave")]
    [InlineData("open crome and then open youtube and play latest Dhanda Nyoliwala songs", "chrome", "Chrome")]
    [InlineData("open chrome and play latest Dhanda Nyoliwala songs", "chrome", "Chrome")]
    public async Task WholeMusicRequest_RepliesLocallyWithHandlerReportedAction(string command, string browserKey, string browserName)
    {
        var planner = new NoPlanPlanner();
        var h = BuildWith(planner, [CapabilityId.SearchYouTube]);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new
        {
            message = $"Opened the first video on YouTube for latest Dhanda Nyoliwala songs in {browserName}."
        });

        var (outcome, invocations) = await RunTurn(h, command, Guid.NewGuid());

        var invocation = Assert.Single(invocations);
        Assert.Equal(CapabilityId.SearchYouTube, invocation.CapabilityId);
        Assert.Empty(planner.Requests);
        Assert.Equal($"Sir, I've opened the first video on YouTube for latest Dhanda Nyoliwala songs in {browserName}.",
            outcome!.AssistantText);
        var parsed = YouTubeCommandParser.TryParse(command);
        Assert.NotNull(parsed);
        Assert.Equal(browserKey, parsed["Browser"]);
        Assert.Equal("latest Dhanda Nyoliwala songs", parsed["Query"]);
        Assert.Equal(true, parsed["Play"]);
    }

    [Theory]
    [InlineData("Jarvis, open dowanloads folder and search for features_1 file")]
    [InlineData("Open Downloads, wait a second, tell me the time, then search for features_1 file")]
    public async Task FolderSearch_UsesVerifiedDirectoryWithoutPlanning(string command)
    {
        var planner = new NoPlanPlanner();
        var h = BuildWith(planner, [CapabilityId.IntelligentSystemControl, CapabilityId.SearchFiles, CapabilityId.GetCurrentTime]);
        var root = Path.GetTempPath();
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { action = "opened_folder", path = root, message = "Opened Downloads." })
        ]);
        if (command.Contains("wait", StringComparison.Ordinal))
            h.Invoker.ResultQueue.Enqueue(CapabilityResult.Success(new { }));
        h.Invoker.ResultQueue.Enqueue(CapabilityResult.Success(new { Files = new[] { Path.Combine(root, "features_1.csv") } }));

        var (outcome, invocations) = await RunTurn(h, command, Guid.NewGuid());

        Assert.Empty(planner.Requests);
        Assert.Equal(0, h.Generator.CallCount);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Contains("features_1.csv", outcome.AssistantText);
        var args = Assert.IsType<Dictionary<string, object>>(Assert.Single(invocations, call => call.CapabilityId == CapabilityId.SearchFiles).Arguments);
        Assert.Equal("features_1", args["query"]);
        Assert.Equal(root, args["searchPath"]);
    }

    [Theory]
    [InlineData("open downloads and open documents and search for features_1 file", false)]
    [InlineData("open downloads and open documents and search for features_1 file in pictures", true)]
    public async Task SecondFolder_ReplacesScope_UnlessSearchSuppliesItsOwn(string command, bool explicitScope)
    {
        var h = Build(CapabilityId.IntelligentSystemControl, CapabilityId.SearchFiles);
        var secondFolder = Path.GetPathRoot(Path.GetTempPath())!;
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { action = "opened_folder", path = Path.GetTempPath() }),
            CapabilityResult.Success(new { action = "opened_folder", path = secondFolder })
        ]);

        var (outcome, invocations) = await RunTurn(h, command, Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        var search = Assert.Single(invocations, call => call.CapabilityId == CapabilityId.SearchFiles);
        Assert.Equal(explicitScope ? "pictures" : secondFolder, ArgValue(search, "searchPath"));
    }

    [Fact]
    public async Task FailedSecondFolder_SkipsScopedSearchAndContinuesIndependentStep()
    {
        var h = Build(CapabilityId.IntelligentSystemControl, CapabilityId.SearchFiles, CapabilityId.GetCurrentTime);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { action = "opened_folder", path = Path.GetTempPath() }),
            CapabilityResult.Failure(CapabilityFailureCause.NotFound, "Documents is unavailable.")
        ]);

        var (outcome, invocations) = await RunTurn(h,
            "open downloads and open documents and search for features_1 file and tell me the time", Guid.NewGuid());

        Assert.DoesNotContain(invocations, call => call.CapabilityId == CapabilityId.SearchFiles);
        Assert.Contains(invocations, call => call.CapabilityId == CapabilityId.GetCurrentTime);
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        Assert.Contains("couldn't search the requested folder", outcome.AssistantText);
    }

    [Fact]
    public async Task CancellationAfterFolderOpen_DoesNotInvokeDependentSearch()
    {
        var h = Build(CapabilityId.IntelligentSystemControl, CapabilityId.SearchFiles);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { action = "opened_folder", path = Path.GetTempPath() });
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunTurn(h,
            "open downloads then wait 30 seconds then search for features_1 file", Guid.NewGuid(), cancellation));

        Assert.Equal(CapabilityId.IntelligentSystemControl, Assert.Single(h.Invoker.Invocations).CapabilityId);
        Assert.Equal(0, h.Generator.CallCount);
    }

    [Fact]
    public async Task KnownSteps_DoNotAskThePlanner()
    {
        var planner = new NoPlanPlanner();
        var h = BuildWith(planner, [CapabilityId.LaunchApplication, CapabilityId.TypeText]);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" });

        var (outcome, invocations) = await RunTurn(h, "open notepad and type hello", Guid.NewGuid());

        Assert.Empty(planner.Requests);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(2, invocations.Count);
    }

    // ── (c) set volume to 50 and mute it → SetSystemVolume(level=50) + SetSystemVolume(mute=true) ──
    //
    // Both segments route via DeterministicCommandMatcher:
    //   "set volume to 50" → SetSystemVolume, args = { level: 50 }
    //   "mute it" → matches DeterministicCommandMatcher entry new(["mute"], ...) → { mute: true }
    // Neither segment depends on entity injection from the other's payload — "mute it" resolves
    // purely through the deterministic matcher's "mute"/"silent" keyword rule. The test therefore
    // does NOT exercise pronoun resolution; it exercises that two independent SetSystemVolume
    // invocations fire sequentially with correct deterministic arguments.

    [Fact]
    public async Task SetVolume50_AndMuteIt_InvokesSetSystemVolumeTwice()
    {
        var h = Build(CapabilityId.SetSystemVolume);
        h.Invoker.ResultToReturn = CapabilityResult.Success("ok");

        var (outcome, invocations) = await RunTurn(h, "set volume to 50 and mute it", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(2, invocations.Count);
        Assert.All(invocations, inv => Assert.Equal(CapabilityId.SetSystemVolume, inv.CapabilityId));
        // First segment: level = 50
        Assert.Equal("50", ArgValue(invocations[0], "level"));
        // Second segment: mute = true
        Assert.Equal("True", ArgValue(invocations[1], "mute"));
    }

    // ── (d) open notepad then close it → LaunchApplication + CloseWindow (OS-9 pronoun resolution) ──

    [Fact]
    public async Task OpenNotepad_ThenCloseIt_ResolvesPronounToNotepad_OS9()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.CloseWindow);
        // Use Dictionary<string, object> (not an anonymous type) so EntityContextTracker's
        // PayloadToDictionary → JSON round-trip reliably produces the "target" key.
        // Anonymous types also work (JSON serializes them) but Dictionary<string,object>
        // is what LaunchApplicationHandler actually produces, so it's the canonical form.
        h.Invoker.ResultQueue = new Queue<CapabilityResult>(new[]
        {
            CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" }),
            CapabilityResult.Success("closed")
        });

        var (outcome, invocations) = await RunTurn(h, "open notepad then close it", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(2, invocations.Count);
        Assert.Equal(CapabilityId.LaunchApplication, invocations[0].CapabilityId);
        Assert.Equal(CapabilityId.CloseWindow, invocations[1].CapabilityId);

        // OS-9: the CloseWindow arguments must carry the notepad identifier
        // resolved from segment 1's tracked entity.
        Assert.True(ArgContains(invocations[1], "windowPattern", "notepad"),
            $"CloseWindow args should contain the notepad identifier; got '{ArgValue(invocations[1], "windowPattern")}'");
    }

    // ── F22: "it" must not reach back to an earlier turn when its own step failed ──

    [Fact]
    public async Task FailedStep_ItsPronounDoesNotActOnAnEarlierTurnsWindow()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.MinimizeWindow);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>(new[]
        {
            CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "chrome" }),
            CapabilityResult.Failure(CapabilityFailureCause.NotFound, "Spotify isn't installed."),
            CapabilityResult.Success("minimized")
        });
        var session = Guid.NewGuid();
        await RunTurn(h, "open chrome", session);

        var (outcome, invocations) = await RunTurn(h, "open spotify and minimize it", session);

        Assert.DoesNotContain(invocations, call => call.CapabilityId == CapabilityId.MinimizeWindow);
        Assert.NotNull(outcome);
        Assert.Contains("skipped", outcome!.AssistantText, StringComparison.OrdinalIgnoreCase);
    }

    // ── (e) show desktop and lock the computer → ShowDesktop + SetPowerState(Lock) ──

    [Fact]
    public async Task ShowDesktop_AndLockComputer_InvokesShowDesktopThenPower()
    {
        var h = Build(CapabilityId.ShowDesktop, CapabilityId.SetPowerState);
        h.Invoker.ResultToReturn = CapabilityResult.Success("ok");

        var (outcome, invocations) = await RunTurn(h, "show desktop and lock the computer", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(2, invocations.Count);
        Assert.Equal(CapabilityId.ShowDesktop, invocations[0].CapabilityId);
        Assert.Equal(CapabilityId.SetPowerState, invocations[1].CapabilityId);
        Assert.Equal("Lock", ArgValue(invocations[1], "state"));
    }

    // ── (f) single "open notepad" → exactly one capability (backward compatible) ──

    [Fact]
    public async Task SingleCommand_OpenNotepad_InvokesExactlyOneCapability()
    {
        var h = Build(CapabilityId.LaunchApplication);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { target = "notepad" });

        var (outcome, invocations) = await RunTurn(h, "open notepad", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Single(invocations);
        Assert.Equal(CapabilityId.LaunchApplication, invocations[0].CapabilityId);
    }

    // ── (g) no-cascade: first segment fails, second still invoked ───────────────

    [Fact]
    public async Task NoCascade_FirstSegmentFails_SecondStillInvoked()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>(new[]
        {
            CapabilityResult.Failure(CapabilityFailureCause.Unknown, "app failed to start"),
            CapabilityResult.Success("ok")
        });

        var (outcome, invocations) = await RunTurn(h, "open notepad and go to example.com", Guid.NewGuid());

        Assert.NotNull(outcome);
        // One of two executed, one failed → PartialSuccess
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        Assert.Equal(2, invocations.Count); // segment 2 still invoked (no cascade)
        Assert.Equal(CapabilityId.LaunchApplication, invocations[0].CapabilityId);
        Assert.Equal(CapabilityId.NavigateBrowser, invocations[1].CapabilityId);

        // Per-segment summary notes the failure and the success.
        var text = outcome.AssistantText ?? string.Empty;
        Assert.Contains("app failed to start", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Browser navigated.", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── (h) per-segment reporting: final text references both segments ─────────

    [Fact]
    public async Task PerSegmentReporting_FinalTextReferencesBothSegments()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>(new[]
        {
            CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "chrome" }),
            CapabilityResult.Success("ok")
        });

        var (outcome, invocations) = await RunTurn(h, "open notepad and go to example.com", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(2, invocations.Count);

        var text = outcome.AssistantText ?? string.Empty;
        Assert.Contains("Asked Windows to open Chrome", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("I've opened", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("steps successfully", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── (i) no-cascade: first segment authorized+executed, second segment denied,
    //        third segment still invoked — verifies Denied path does not cascade ──

    [Fact]
    public async Task NoCascade_SecondSegmentDenied_ThirdStillInvoked()
    {
        // Build a three-capability harness with a custom policy:
        //   segment 0 (LaunchApplication) → AlwaysAuthorized
        //   segment 1 (NavigateBrowser)   → AlwaysDenied
        //   segment 2 (TakeScreenshot)    → AlwaysAuthorized
        // The compound text "open notepad and go to example.com and take a screenshot"
        // has three segments. Segment 1 is denied; the loop must NOT cascade to segment 2.
        var stack   = new EntityContextStack(capacity: 16);
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);
        var pronounResolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: null,
            entityContext: tracker,
            pronounResolver: pronounResolver);

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(CapabilityId.LaunchApplication, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.NavigateBrowser,   RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.TakeScreenshot,    RiskTier.Low));

        var policy = new ScriptedPolicy()
            .Set(CapabilityId.LaunchApplication, ScriptedPolicy.Mode.AlwaysAuthorized)
            .Set(CapabilityId.NavigateBrowser,   ScriptedPolicy.Mode.AlwaysDenied)
            .Set(CapabilityId.TakeScreenshot,    ScriptedPolicy.Mode.AlwaysAuthorized);

        var invoker = new FakeInvoker();
        invoker.ResultQueue = new Queue<CapabilityResult>(new[]
        {
            CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" }),
            // Segment 1 is denied — invoker never called for it
            CapabilityResult.Success("screenshot.png")
        });

        var bus = new NoopEventBus();

        var orchestrator = new TurnOrchestrator(
            classifier,
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            new FakeGenerator(),
            new FakeProposePlan(),
            new NoopLogger(),
            bus,
            new ScriptedPromptSurface(),
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            tracker);

        var harness = new IntegrationHarness(orchestrator, classifier, stack, tracker, invoker, registry, new FakeGenerator());

        var (outcome, invocations) = await RunTurn(harness,
            "open notepad and go to example.com and take a screenshot", Guid.NewGuid());

        Assert.NotNull(outcome);
        // Segment 0 + segment 2 executed (segment 1 Denied); final state PartialSuccess.
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        // Only 2 InvokeAsync calls: segment 0 (LaunchApplication) + segment 2 (TakeScreenshot).
        // Segment 1 (NavigateBrowser) was Denied before invocation — invoker never called.
        Assert.Equal(2, invocations.Count);
        Assert.Equal(CapabilityId.LaunchApplication, invocations[0].CapabilityId);
        Assert.Equal(CapabilityId.TakeScreenshot,    invocations[1].CapabilityId);

        // Final text must note the denial.
        var text = outcome.AssistantText ?? string.Empty;
        Assert.Contains("Scripted denial", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── (j) idiom gate: "rock and roll" → single-command fallback ────────────
    //
    // The conjunction alone must not redirect conversational input to the command executor.

    [Fact]
    public async Task IdiomInput_RockAndRoll_FallsBackToSingleCommandPath()
    {
        // "rock and roll" has no capability mapping — whole-string classification
        // will be Conversational. The Fake generator returns a canned response.
        var h = Build(CapabilityId.LaunchApplication); // register at least one cap; won't be invoked

        // No ResultQueue needed — no capability should be invoked.
        h.Invoker.ResultToReturn = CapabilityResult.Success("ok");

        var (outcome, invocations) = await RunTurn(h, "rock and roll", Guid.NewGuid());

        Assert.NotNull(outcome);
        // Idiom routes to conversational path → no capability invocations.
        Assert.Empty(invocations);
        Assert.True(h.Generator.CallCount > 0);
    }

    // ── (k) Intentional negation: "Open Notepad but don't open Calculator" ──
    // Segment 0: LaunchApplication (executed)
    // Segment 1: NegatedCommand → Skipped with IntentName="NegatedCommand" (intentional)
    // Both segments satisfied → Success (HTTP 200)
    [Fact]
    public async Task OpenNotepad_ButDontOpenCalculator_IntentionalSkip_ReturnsSuccess()
    {
        var h = Build(CapabilityId.LaunchApplication);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>(new[]
        {
            CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" })
        });

        var (outcome, invocations) = await RunTurn(h, "open notepad but don't open calculator", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Single(invocations);
        Assert.Equal(CapabilityId.LaunchApplication, invocations[0].CapabilityId);

        // Per-segment summary should show both segments satisfied
        var text = outcome.AssistantText ?? string.Empty;
        Assert.Contains("won't", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── (l) All negated: "Don't open Notepad and don't open Calculator" ──
    // Both segments are NegatedCommand → both intentionally skipped
    // All user intent satisfied → Success (HTTP 200)
    [Fact]
    public async Task DontOpenNotepad_AndDontOpenCalculator_AllNegated_ReturnsSuccess()
    {
        var h = Build(CapabilityId.LaunchApplication);
        // No invocations expected — both segments are negated

        var (outcome, invocations) = await RunTurn(h, "don't open notepad and don't open calculator", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Empty(invocations);

        // Per-segment summary should show both segments satisfied
        var text = outcome.AssistantText ?? string.Empty;
        Assert.Contains("won't", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── (m) All denied: three segments, all authorization-denied ──
    // Segment 0: Denied
    // Segment 1: Denied
    // Segment 2: Denied
    // All attempted actions denied → Denied (HTTP 403)
    [Fact]
    public async Task AllSegmentsDenied_ReturnsDenied()
    {
        var stack = new EntityContextStack(capacity: 16);
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);
        var pronounResolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var classifier = new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: null,
            entityContext: tracker,
            pronounResolver: pronounResolver);

        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(CapabilityId.LaunchApplication, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.NavigateBrowser, RiskTier.Low));
        registry.Register(FakeRegistry.Metadata(CapabilityId.TakeScreenshot, RiskTier.Low));

        var policy = new ScriptedPolicy()
            .Set(CapabilityId.LaunchApplication, ScriptedPolicy.Mode.AlwaysDenied)
            .Set(CapabilityId.NavigateBrowser, ScriptedPolicy.Mode.AlwaysDenied)
            .Set(CapabilityId.TakeScreenshot, ScriptedPolicy.Mode.AlwaysDenied);

        var invoker = new FakeInvoker();
        // No results needed — all segments denied before invocation

        var bus = new NoopEventBus();

        var orchestrator = new TurnOrchestrator(
            classifier,
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            policy,
            invoker,
            new FakeContextAssembler(),
            new FakeGenerator(),
            new FakeProposePlan(),
            new NoopLogger(),
            bus,
            new ScriptedPromptSurface(),
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            tracker);

        var harness = new IntegrationHarness(orchestrator, classifier, stack, tracker, invoker, registry, new FakeGenerator());

        var (outcome, invocations) = await RunTurn(harness,
            "open notepad and go to example.com and take a screenshot", Guid.NewGuid());

        Assert.NotNull(outcome);
        // All three segments denied → Denied outcome
        Assert.Equal(TurnOutcomeKind.Denied, outcome!.Kind);
        // No invocations because all denied before execution
        Assert.Empty(invocations);

        var text = outcome.AssistantText ?? string.Empty;
        Assert.Contains("Scripted denial", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── restart <app> → CloseWindow, then LaunchApplication ──

    [Fact]
    public async Task RestartApp_ClosesThenOpensIt()
    {
        var h = Build(CapabilityId.CloseWindow, CapabilityId.LaunchApplication);
        h.Invoker.ResultToReturn = CapabilityResult.Success("ok");

        var (outcome, invocations) = await RunTurn(h, "restart notepad", Guid.NewGuid());

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(2, invocations.Count);
        Assert.Equal(CapabilityId.CloseWindow, invocations[0].CapabilityId);
        Assert.Equal(CapabilityId.LaunchApplication, invocations[1].CapabilityId);
        Assert.Equal("notepad", ArgValue(invocations[1], "appIdentifier"));
    }

    [Theory]
    [InlineData("open brave and then search for youtube and play latest bollywood music", "latest bollywood music", true)]
    [InlineData("open brave and search youtube for lofi beats and play it", "lofi beats", true)]
    [InlineData("open brave, go to youtube and search for lofi beats", "lofi beats", false)]
    public async Task OpenBrowserSearchYouTubeAndPlay_IsOneYouTubeAction(string text, string query, bool play)
    {
        var h = Build(CapabilityId.SearchYouTube, CapabilityId.LaunchApplication, CapabilityId.ControlMediaPlayback);
        h.Invoker.ResultToReturn = CapabilityResult.Success("ok");
        var session = Guid.NewGuid();
        // An earlier app in context must not be picked up by "play it".
        await RunTurn(h, "open notepad", session);

        var (outcome, invocations) = await RunTurn(h, text, session);

        Assert.NotNull(outcome);
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        var last = invocations[^1];
        Assert.Equal(CapabilityId.SearchYouTube, last.CapabilityId);
        Assert.Equal(query, ArgValue(last, "Query"));
        Assert.Equal("brave", ArgValue(last, "Browser"));
        Assert.Equal(play.ToString(), ArgValue(last, "Play"));
        Assert.Equal(2, invocations.Count);   // "open notepad" + the YouTube action
    }

    private sealed class FakeForeground(params ForegroundInfo[] sequence) : IForegroundWindow
    {
        private int _calls;
        private ForegroundInfo? _broughtToFront;
        /// <summary>A window open behind the one in front (BringToFront can raise it).</summary>
        public ForegroundInfo? Behind { get; init; }
        public ForegroundInfo Current() => _broughtToFront ?? sequence[Math.Min(_calls++, sequence.Length - 1)];
        public bool BringToFront(Func<ForegroundInfo, bool> match)
        {
            if (Behind is not { } w || !match(w)) return false;
            _broughtToFront = w;
            return true;
        }
    }

    [Fact]
    public async Task LaunchThenType_WaitsForTheLaunchedWindowBeforeTyping()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { target = "mspaint.exe" });
        // Before the launch the browser is in front; the second look sees Paint.
        var old = DateTime.Now.AddHours(-1);
        var fg = new FakeForeground(new ForegroundInfo(1, "brave", "News - Brave", old), new ForegroundInfo(1, "brave", "News - Brave", old),
            new ForegroundInfo(2, "mspaint", "Untitled - Paint", old));
        h.Orchestrator.ForegroundWindow = fg;

        var (outcome, invocations) = await RunTurn(h, "open paint and type hello", Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(new[] { CapabilityId.LaunchApplication, CapabilityId.TypeText }, invocations.Select(x => x.CapabilityId));
    }

    [Fact]
    public async Task LaunchThenType_LaunchedAppAlreadyInFront_Types()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { target = "notepad.exe" });
        h.Orchestrator.ForegroundWindow = new FakeForeground(new ForegroundInfo(5, "Notepad", "notes.txt - Notepad", DateTime.Now.AddHours(-1)));

        var (_, invocations) = await RunTurn(h, "open notepad and type hello", Guid.NewGuid());

        Assert.Equal(CapabilityId.TypeText, invocations[^1].CapabilityId);
    }

    [Fact]
    public async Task LaunchThenType_WindowNeverComesToFront_DoesNotTypeIntoAnotherWindow()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { target = "mspaint.exe" });
        // Another app stays in front (in the live run JARVIS's own window popped up, then the
        // previous window came back — neither is the launched app).
        h.Orchestrator.ForegroundWindow = new FakeForeground(new ForegroundInfo(1, "brave", "Paint - Brave", DateTime.MaxValue));

        var (outcome, invocations) = await RunTurn(h, "open paint and type hello", Guid.NewGuid());

        Assert.Single(invocations);   // launched, never typed
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        Assert.Contains("did not come to the front", outcome.AssistantText);
    }

    // Round 16 live: "open the file …\live.txt then wait 2 seconds and type Hello World" typed into
    // File Explorer — Notepad had opened behind it and only launches were waited for.
    [Fact]
    public async Task OpenFileThenType_WindowNeverComesToFront_DoesNotTypeIntoAnotherWindow()
    {
        var h = Build(CapabilityId.OpenFile, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { path = @"C:\Users\me\Documents\live.txt", pid = 7 });
        h.Orchestrator.ForegroundWindow = new FakeForeground(new ForegroundInfo(1, "explorer", "Downloads - File Explorer", DateTime.Now.AddHours(-1)));

        var (outcome, invocations) = await RunTurn(h, @"open the file C:\Users\me\Documents\live.txt then type hello", Guid.NewGuid());

        Assert.Equal(new[] { CapabilityId.OpenFile }, invocations.Select(x => x.CapabilityId));
        Assert.Equal(TurnOutcomeKind.PartialSuccess, outcome!.Kind);
        Assert.Contains("did not come to the front", outcome.AssistantText);
    }

    [Fact]
    public async Task OpenFileThenType_TypesOnceTheFileIsInFront()
    {
        var h = Build(CapabilityId.OpenFile, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { path = @"C:\Users\me\Documents\live.txt", pid = 7 });
        var old = DateTime.Now.AddHours(-1);
        h.Orchestrator.ForegroundWindow = new FakeForeground(
            new ForegroundInfo(1, "explorer", "Downloads - File Explorer", old),
            new ForegroundInfo(3, "Notepad", "live.txt - Notepad", old));

        var (outcome, invocations) = await RunTurn(h, @"open the file C:\Users\me\Documents\live.txt then type hello", Guid.NewGuid());

        Assert.Equal(new[] { CapabilityId.OpenFile, CapabilityId.TypeText }, invocations.Select(x => x.CapabilityId));
        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
    }

    [Fact]
    public async Task SecondSite_KeepsItsOwnUrl()
    {
        var h = Build(CapabilityId.NavigateBrowser);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["url"] = "https://google.com/" });

        var (_, invocations) = await RunTurn(h, "go to google.com and then go to youtube.com", Guid.NewGuid());

        var second = (IDictionary<string, object>)invocations[1].Arguments;
        Assert.All(second.Where(kv => kv.Key.Equals("url", StringComparison.OrdinalIgnoreCase)),
            kv => Assert.Contains("youtube", kv.Value.ToString()));
    }

    [Theory]
    [InlineData("CalculatorApp", "Calculator", "calc.exe|calculator", true)]       // UWP: matched by title
    [InlineData("ApplicationFrameHost", "Calculator", "calc.exe|calculator", true)]
    [InlineData("mspaint", "Untitled - Paint", "mspaint.exe|paint", true)]
    [InlineData("Notepad", "notes.txt - Notepad", "notepad.exe|notepad", true)]
    [InlineData("WINWORD", "Document1 - Word", "winword.exe|word", true)]             // by process name
    [InlineData("WINWORD", "Document1 - Word", "word", true)]                         // by title
    [InlineData("powershell", "JarvisInputTest", "calc.exe|calculator", false)]       // the live failure: another window
    [InlineData("brave", "Chat - Brave", "notepad.exe|notepad", false)]
    public void IsLaunchedApp_MatchesOnlyTheLaunchedApp(string process, string title, string names, bool expected)
    {
        var launchedAt = DateTime.Now;
        var window = new ForegroundInfo(7, process, title, launchedAt.AddHours(-1));
        Assert.Equal(expected, LaunchedWindowWaiter.IsLaunchedApp(window, launchedAt, names.Split('|')));
    }

    [Fact]
    public void IsLaunchedApp_NewProcessStartedByTheLaunch_Matches()
    {
        var launchedAt = DateTime.Now;
        // A freshly started process is the launched app whatever its name or title.
        Assert.True(LaunchedWindowWaiter.IsLaunchedApp(new ForegroundInfo(7, "WINWORD", "Document1 - Word", launchedAt.AddMilliseconds(600)),
            launchedAt, new[] { "winword.exe", "word" }));
        Assert.True(LaunchedWindowWaiter.IsLaunchedApp(new ForegroundInfo(7, "WINWORD", "Document1 - Word", launchedAt.AddHours(-1)),
            launchedAt, new[] { @"C:\Program Files\Microsoft Office\WINWORD.EXE", "word" }));
        Assert.False(LaunchedWindowWaiter.IsLaunchedApp(default, launchedAt, new[] { "notepad" }));   // none / JARVIS's own
    }

    [Fact]
    public async Task LaunchThenType_WindowClosedBeforeTyping_DoesNotType()
    {
        // Seen live: Paint came up, was closed a moment later, and the key went to the next window.
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { target = "mspaint.exe" });
        var old = DateTime.Now.AddHours(-1);
        h.Orchestrator.ForegroundWindow = new FakeForeground(
            new ForegroundInfo(2, "mspaint", "Untitled - Paint", old),
            new ForegroundInfo(1, "powershell", "Other window", old));

        var (_, invocations) = await RunTurn(h, "open paint and type hello", Guid.NewGuid());

        Assert.Single(invocations);   // launched, never typed
    }

    [Fact]
    public async Task LaunchThenType_AppOpenedBehind_IsBroughtToFrontAndTyped()
    {
        // Seen live: Paint opened behind the current window (Windows blocks a background process
        // from giving it the foreground); JARVIS now raises it.
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { target = "mspaint.exe" });
        var old = DateTime.Now.AddHours(-1);
        h.Orchestrator.ForegroundWindow = new FakeForeground(new ForegroundInfo(1, "powershell", "Other window", old))
        {
            Behind = new ForegroundInfo(2, "mspaint", "Untitled - Paint", old)
        };

        var (outcome, invocations) = await RunTurn(h, "open paint and type hello", Guid.NewGuid());

        Assert.Equal(TurnOutcomeKind.Success, outcome!.Kind);
        Assert.Equal(CapabilityId.TypeText, invocations[^1].CapabilityId);
    }
}
