using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Regression tests for deterministic routes found misrouted during runtime verification.
/// </summary>
public sealed class DeterministicRoutingRepairTests
{
    [Theory]
    [InlineData("show my cpu info", "GetCpuInfo")]
    [InlineData("what is my cpu usage", "GetCpuInfo")]
    [InlineData("cpu info", "GetCpuInfo")]
    [InlineData("Jarvis, show me my processor utilization", "GetCpuInfo")]
    [InlineData("CPU usage batao", "GetCpuInfo")]
    [InlineData("सीपीयू की जानकारी दिखाओ", "GetCpuInfo")]
    [InlineData("show my RAM usage", "GetMemoryInfo")]
    [InlineData("show my disk space", "GetDiskInfo")]
    [InlineData("show my system information", "GetSystemHealthReport")]
    [InlineData("show my battery percentage", "GetBatteryInfo")]
    [InlineData("list the open windows", "ListOpenWindows")]
    [InlineData("show open windows", "ListOpenWindows")]
    [InlineData("what windows are open", "ListOpenWindows")]
    [InlineData("khuli windows dikhao", "ListOpenWindows")]
    [InlineData("खुली विंडो दिखाओ", "ListOpenWindows")]
    [InlineData("calculator kholo", "LaunchApplication")]
    [InlineData("do not close the window", "NegatedCommand")]
    [InlineData("count open browser tabs", "UnsupportedResourceOperation")]
    public async Task LocalDecisionsAgreeAcrossIngress(string text, string intent)
    {
        var classifier = new RequestClassifier(Microsoft.Extensions.Logging.Abstractions.NullLogger<RequestClassifier>.Instance);
        var segment = classifier.Classify(text);
        var standalone = await classifier.ClassifyAsync(text);
        Assert.Equal(intent, standalone.IntentName);
        Assert.Equal(intent, segment.IntentName);
        Assert.Equal(standalone.CapabilityId, segment.CapabilityId);
        Assert.Equal(standalone.RequestType, segment.RequestType);
        if (intent == "ListOpenWindows") Assert.Equal(true, segment.ExtractedEntities!["includeMinimized"]);
        if (intent == "GetCpuInfo") Assert.Empty(segment.ExtractedEntities!);
        if (intent == "LaunchApplication") Assert.Equal("Calculator", segment.ExtractedEntities!["appIdentifier"]);
    }

    [Fact]
    public void CompoundReadingsKeepIndividualTargets()
    {
        var split = CompoundCommandParser.TrySplitActionable("show my CPU info and then list the open windows");
        Assert.NotNull(split);
        var classifier = new RequestClassifier(Microsoft.Extensions.Logging.Abstractions.NullLogger<RequestClassifier>.Instance);
        Assert.Equal(new[] { CapabilityId.GetCpuInfo, CapabilityId.ListOpenWindows },
            split.Segments.Select(segment => classifier.Classify(segment).CapabilityId!.Value));
    }

    public static IEnumerable<object[]> LocalizedWindowCommands()
    {
        foreach (var (app, hindi) in new[] { ("Calculator", "कैलकुलेटर"), ("Brave", "ब्रेव"),
                     ("Notepad", "नोटपैड"), ("Edge", "एज"), ("Paint", "पेंट") })
        {
            foreach (var (cap, hinglish, inHindi) in new[]
            {
                (CapabilityId.LaunchApplication, $"{app} kholo", $"{hindi} खोलो"),
                (CapabilityId.FocusWindow, $"{app} ko saamne lao", $"{hindi} विंडो सामने लाओ"),
                (CapabilityId.RestoreWindow, $"{app} window wapas lao", $"{hindi} विंडो वापस लाओ"),
                (CapabilityId.MinimizeWindow, $"{app} ko minimize karo", $"{hindi} विंडो छोटी करो"),
                (CapabilityId.MaximizeWindow, $"{app} ko maximize karo", $"{hindi} विंडो बड़ी करो"),
                (CapabilityId.CloseWindow, $"{app} band kar do", $"{hindi} बंद करो")
            })
            {
                yield return [hinglish, cap, app];
                yield return [inHindi, cap, app];
            }
        }
    }

    [Theory]
    [MemberData(nameof(LocalizedWindowCommands))]
    public void LocalizedWindowCommandsPreserveOperationAndTarget(string command, CapabilityId capability, string app)
    {
        var match = DeterministicCommandMatcher.TryMatch(command);
        Assert.NotNull(match);
        Assert.Equal(capability, match.CapabilityId);
        Assert.Equal(app, match.Entities[capability == CapabilityId.LaunchApplication ? "appIdentifier" : "windowPattern"]);
    }

    [Theory]
    [InlineData("Bring Calculator to front", "Calculator")]
    [InlineData("Bring the Brave window to the front", "Brave")]
    [InlineData("Bring meeting notes to the foreground", "meeting notes")]
    public void BringToFrontBindsTheWindowTitleInsteadOfAProcess(string command, string title)
    {
        var match = DeterministicCommandMatcher.TryMatch(command);
        Assert.NotNull(match);
        Assert.Equal(CapabilityId.FocusWindow, match.CapabilityId);
        Assert.Equal(title, match.Entities["windowPattern"]);
        Assert.False(match.Entities.ContainsKey("processName"));
    }

    [Theory]
    [InlineData("Bring the Brave tab to the front")]
    [InlineData("Bring all windows to the front")]
    public void BringToFrontDoesNotTreatOtherTargetsAsASingleWindow(string command)
    {
        Assert.NotEqual(CapabilityId.FocusWindow, DeterministicCommandMatcher.TryMatch(command)?.CapabilityId);
    }

    [Fact]
    public void LocalizedCompoundPreservesBothWindowActions()
    {
        var split = CompoundCommandParser.TrySplitActionable("Notepad kholo aur Brave window pe switch karo");
        Assert.NotNull(split);
        Assert.Equal(2, split.Segments.Count);
        Assert.Equal(CapabilityId.LaunchApplication, DeterministicCommandMatcher.TryMatch(split.Segments[0])!.CapabilityId);
        Assert.Equal(CapabilityId.FocusWindow, DeterministicCommandMatcher.TryMatch(split.Segments[1])!.CapabilityId);
    }

    [Theory]
    [InlineData("Chrome tab band kar do")]
    [InlineData("timer band kar do")]
    [InlineData("file kholo")]
    [InlineData("don't close Chrome")]
    public void LocalizedWindowRoutingDoesNotBroadenOtherActions(string command)
    {
        var match = DeterministicCommandMatcher.TryMatch(command);
        Assert.NotEqual(CapabilityId.CloseWindow, match?.CapabilityId);
        Assert.NotEqual(CapabilityId.LaunchApplication, match?.CapabilityId);
    }

    [Theory]
    [InlineData("Tell me the time in London", "London")]
    [InlineData("Tell me the time", "")]
    [InlineData("New York mein kitne baje hain?", "New York")]
    [InlineData("Tell me the date in Atlantis", "Atlantis")]
    public void ClockTargetsDoNotTreatRequestWordsAsLocations(string command, string expected)
    {
        var route = DeterministicCommandMatcher.TryMatch(command)!;
        Assert.Equal(CapabilityId.GetCurrentTime, route.CapabilityId);
        Assert.Equal(expected, route.Entities["timeZone"]);
    }

    [Theory]
    [InlineData("Export diagnostic logs to \"C:\\Users\\qa\\diagnostics.json\"", "CAP-DIAG-002")]
    [InlineData("Set wake-word sensitivity to 70%", "CAP-VOICE-002")]
    [InlineData("Set voice persona to Zira", "CAP-VOICE-001")]
    public void DiagnosticAndVoiceCommandsHaveLocalCapabilityRoutes(string input, string capability)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);
        Assert.NotNull(match);
        Assert.Equal(capability, match.CapabilityId.Value);
    }

    [Theory]
    [InlineData("Cancel workflow run")]
    [InlineData("Cancel the workflow run")]
    public void ExplicitWorkflowCancellationDoesNotCancelAReminder(string prefix)
    {
        const string id = "67bd769d-cc2f-4a8c-ade6-20d4342df6e7";
        var match = DeterministicCommandMatcher.TryMatch($"{prefix} {id}.");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.CancelWorkflowRun, match.CapabilityId);
        Assert.Equal(id, match.Entities["runId"]);
    }

    [Theory]
    [InlineData("Remember my test color is blue for this session only", "my test color is blue")]
    [InlineData("For this session, remember that my color is green", "my color is green")]
    [InlineData("Remember my test color is blue is session ke liye hi", "my test color is blue")]
    public void TemporaryNotesPreserveScope(string command, string note)
    {
        var match = DeterministicCommandMatcher.TryMatch(command)!;
        Assert.Equal(CapabilityId.CreateQuickNote, match.CapabilityId);
        Assert.Equal(note, match.Entities["text"]);
        Assert.Equal(true, match.Entities["sessionOnly"]);
    }

    [Theory]
    [InlineData("Delete all my test reminders", "all reminders", "test")]
    [InlineData("Cancel every alarm named morning", "all alarms", "morning")]
    [InlineData("Mere sab test reminders ko cancel kar do", "all reminders", "test")]
    public void QualifiedBulkCancellationCannotBeWidened(string command, string id, string name)
    {
        var parsed = ReminderCommandParser.TryParse(command)!;
        Assert.Equal(id, parsed.Entities["scheduleId"]);
        Assert.Equal(name, parsed.Entities["nameFilter"]);
        Assert.True(ReminderCommandParser.IsCancellationScopePreserved(command, parsed.Entities));
        Assert.False(ReminderCommandParser.IsCancellationScopePreserved(command, new Dictionary<string, object> { ["scheduleId"] = "all" }));
    }

    [Theory]
    [InlineData("Open D drive", "CAP-SYS-010")]
    [InlineData("Open YouTube", "CAP-NET-001")]
    [InlineData("Go to previous tab", "CAP-INPUT-002")]
    [InlineData("Close current tab", "CAP-INPUT-002")]
    [InlineData("Refresh this page", "CAP-INPUT-002")]
    [InlineData("Yeh tab band karo", "CAP-INPUT-002")]
    [InlineData("Close current window", "CAP-WIN-007")]
    [InlineData("Show file size of Downloads folder", "CAP-FILE-008")]
    public void ResourceTypeAndOperationWinOverGenericFallback(string command, string id)
    {
        var route = DeterministicCommandMatcher.TryMatch(command)!;
        Assert.Equal(id, route.CapabilityId.Value);
        if (id == "CAP-INPUT-002") Assert.Equal(true, route.Entities["browserForeground"]);
    }

    [Theory]
    [InlineData("Will it snow tomorrow in London?")]
    [InlineData("Could it rain today?")]
    [InlineData("What time is it in London?")]
    public void NonReferentialSubjectsNeverResolveAgainstHistory(string command)
    {
        Assert.False(PronounResolver.HasBackReference(command));
        Assert.True(PronounResolver.HasBackReference("close it"));
    }

    [Theory]
    [InlineData("Weather in London tomorrow", "London", "weather", 1)]
    [InlineData("Weather tomorrow in London", "London", "weather", 1)]
    [InlineData("Will it snow tomorrow in London?", "London", "snow", 1)]
    [InlineData("Delhi mein aaj kitni garmi hai?", "Delhi", "temperature", 0)]
    [InlineData("London mein kal baarish hogi?", "London", "rain", 1)]
    public void WeatherSeparatesLocationHorizonAndMetric(string command, string city, string metric, int offset)
    {
        var match = DeterministicCommandMatcher.TryMatch(command)!;
        Assert.Equal(CapabilityId.GetWeather, match.CapabilityId);
        Assert.Equal(city, match.Entities["Location"]);
        Assert.Equal(metric, match.Entities["metric"]);
        Assert.Equal(offset, match.Entities["dayOffset"]);
    }

    [Theory]
    [InlineData("What is today’s date?", "date", "", 0)]
    [InlineData("What day is tomorrow?", "day", "", 1)]
    [InlineData("What time is it in London?", "time", "London", 0)]
    [InlineData("New York mein kitne baje hain?", "time", "New York", 0)]
    public void TimePreservesDateOffsetAndZone(string command, string component, string zone, int offset)
    {
        var match = DeterministicCommandMatcher.TryMatch(command)!;
        Assert.Equal(CapabilityId.GetCurrentTime, match.CapabilityId);
        Assert.Equal(component, match.Entities["component"]);
        Assert.Equal(zone, match.Entities["timeZone"]);
        Assert.Equal(offset, match.Entities["dayOffset"]);
    }

    [Theory]
    [InlineData("Cancel all reminders except my rent reminder")]
    [InlineData("Delete both test reminders")]
    [InlineData("Cancel all my reminders and keep the rent reminder")]
    public void AmbiguousCancellationIsNotSplitOrWidened(string input)
    {
        Assert.Null(CompoundCommandParser.TrySplit(input));
        var parsed = ReminderCommandParser.TryParse(input)!;
        Assert.Equal(true, parsed.Entities["scopeUnclear"]);
        Assert.False(ReminderCommandParser.IsCancellationScopePreserved(input, parsed.Entities));
    }

    [Fact]
    public void ListingIsNotTopicRecall()
    {
        var list = DeterministicCommandMatcher.TryMatch("List all memories you have about me")!;
        var topic = DeterministicCommandMatcher.TryMatch("What do you remember about my project?")!;
        Assert.Equal(CapabilityId.RecallMemory, list.CapabilityId);
        Assert.Equal("", list.Entities["query"]);
        Assert.Contains("project", topic.Entities["query"].ToString());
    }

    [Fact]
    public void ExplicitMemoryUpdateWithIdDoesNotRouteToReminders()
    {
        const string id = "78fee6c1-561f-4452-8f37-ad7bdcf4beda";
        const string corrected = "The QA gallery opens at eleven. Disposable marker Rook841.";
        var match = DeterministicCommandMatcher.TryMatch($"Update that memory {id} to {corrected}");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.CorrectMemory, match.CapabilityId);
        Assert.Equal(id, match.Entities["recordId"]);
        Assert.Equal(corrected, match.Entities["correctedContent"]);
    }

    [Fact]
    public void CorrectionSeparatesLookupTopicFromEntireReplacement()
    {
        var match = DeterministicCommandMatcher.TryMatch("Correct that badge policy to carry it with you.");
        Assert.Equal(CapabilityId.CorrectMemory, match?.CapabilityId);
        Assert.Equal("badge policy", match!.Entities["query"]);
        Assert.Equal("carry it with you.", match.Entities["correctedContent"]);
    }

    [Theory]
    [InlineData("Open Notepad for me.", "notepad")]
    [InlineData("Open an application called TestNonexistentApp.", "testnonexistentapp")]
    public void LaunchUsesTheApplicationName(string input, string name)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);
        Assert.Equal(CapabilityId.LaunchApplication, match?.CapabilityId);
        Assert.Equal(name, match!.Entities["appIdentifier"]);
    }

    [Theory]
    [InlineData("Remember temporarily that my reference number is 8462.", true, "my reference number is 8462.")]
    [InlineData("For this session, remember that my project code is Delta 42.", true, "my project code is Delta 42.")]
    [InlineData("Remember permanently that my favourite fruit is mango.", false, "my favourite fruit is mango.")]
    public void ScopedMemoryRequestsUseQuickNotes(string input, bool temporary, string expected)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);
        Assert.Equal(CapabilityId.CreateQuickNote, match?.CapabilityId);
        Assert.Equal(temporary, match!.Entities["sessionOnly"]);
        Assert.Equal(expected, match.Entities["text"]);
    }

    [Fact]
    public void ReminderFollowUpWithBareIdStillRoutesToReminder()
    {
        const string id = "78fee6c1-561f-4452-8f37-ad7bdcf4beda";
        var match = DeterministicCommandMatcher.TryMatch($"Update {id}");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.ModifyReminder, match.CapabilityId);
        Assert.Equal(id, match.Entities["scheduleId"]);
    }

    [Theory]
    [InlineData("Start the disposable test video")]
    [InlineData("Please start the video.")]
    public void StartingAReferencedVideoWithoutASourceRequestsClarification(string input)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.NotNull(match);
        Assert.Equal("VideoSourceNeeded", match.IntentName);
        Assert.True(match.CapabilityId.IsEmpty);
    }

    [Theory]
    [InlineData("What is the weather in Paris?")]
    [InlineData("What is the weather in Paris")]
    public void WeatherLocationExcludesSentencePunctuation(string input)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.GetWeather, match.CapabilityId);
        Assert.Equal("Paris", match.Entities["Location"]);
        Assert.Equal(input, match.Entities["Query"]);
    }

    [Theory]
    [InlineData("open notes.txt", "notes.txt")]
    [InlineData("open report.pdf", "report.pdf")]
    public void OpenDocumentWithExtension_RoutesToOpenFile(string input, string expectedPath)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.OpenFile, match!.CapabilityId);
        Assert.Equal(expectedPath, match.Entities["path"]);
    }

    [Theory]
    [InlineData("open notepad")]
    [InlineData("open calculator")]
    public void OpenApplication_StillRoutesToLaunchApplication(string input)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.LaunchApplication, match!.CapabilityId);
    }

    [Theory]
    [InlineData("run workflow morning", "morning")]
    [InlineData("start the workflow backup", "backup")]
    public void RunWorkflow_RoutesToRunWorkflow(string input, string expectedId)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.RunWorkflow, match!.CapabilityId);
        Assert.Equal(expectedId, match.Entities["DefinitionId"]);
    }

    [Fact]
    public void TruncatedIntentReply_IsClosedIntoValidJson()
    {
        // Real Groq reply that ended mid-"reasoning" (runtime log, 2026-12-06).
        const string truncated = "{\n  \"intent\": \"CreateFile\",\n  \"confidence\": 0.96,\n  \"args\": {\n    \"path\": \"PlanTest4\\\\notes.txt on desktop\"\n  },\n  \"reasoning\": \"User requests a folder on Desktop with an empty notes.txt;";

        using var doc = System.Text.Json.JsonDocument.Parse(AIIntentClassifier.CloseTruncatedJson(truncated));

        Assert.Equal("CreateFile", doc.RootElement.GetProperty("intent").GetString());
        Assert.Equal("PlanTest4\\notes.txt on desktop", doc.RootElement.GetProperty("args").GetProperty("path").GetString());
    }

    [Fact]
    public void DeleteMemoryById_RoutesToDeleteMemory_NotCancelSchedule()
    {
        var match = DeterministicCommandMatcher.TryMatch("delete memory c0df6e1c-4185-4ce5-a48d-3594e72f3df5");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.DeleteMemory, match!.CapabilityId);
        Assert.Equal("c0df6e1c-4185-4ce5-a48d-3594e72f3df5", match.Entities["recordId"]);
    }

    [Fact]
    public void CancelBareGuid_StillRoutesToCancelSchedule()
    {
        var match = DeterministicCommandMatcher.TryMatch("cancel 997c5afe-4670-4feb-93e0-1fd13c4e4480");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.CancelSchedule, match!.CapabilityId);
    }

    [Theory]
    [InlineData("i want to know if my laptop is in good shape")]
    [InlineData("run a health check")]
    [InlineData("check my computer")]
    public void HealthQuestions_RouteToSystemHealthReport(string input)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.GetSystemHealthReport, match!.CapabilityId);
    }
}
