using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>Every item of a request is found, conditions stay attached to their action, and text stays text.</summary>
public class RequestCoverageTests
{
    private static string[] Intents(string text) =>
        CompoundCommandParser.TrySplitActionable(text)?.Segments
            .Select(s => DeterministicCommandMatcher.TryMatch(s)?.IntentName ?? $"?{s}").ToArray() ?? [];

    [Theory]
    [InlineData("Tell me the time, date and available memory.", "GetCurrentTime,GetCurrentTime,GetMemoryInfo")]
    [InlineData("Tell me the time, the date and how much memory is free.", "GetCurrentTime,GetCurrentTime,GetMemoryInfo")]
    [InlineData("Show CPU usage, RAM usage and battery percentage.", "GetCpuInfo,GetMemoryInfo,GetBatteryInfo")]
    [InlineData("Show CPU, memory and disk", "GetCpuInfo,GetMemoryInfo,GetDiskInfo")]
    [InlineData("Time aur date batao, aur battery bhi check karo.", "GetCurrentTime,GetCurrentTime,GetBatteryInfo")]
    [InlineData("समय और तारीख बताओ", "GetCurrentTime,GetCurrentTime")]
    [InlineData("what is the date and time", "GetCurrentTime,GetCurrentTime")]
    [InlineData("time and battery", "GetCurrentTime,GetBatteryInfo")]
    [InlineData("what is the weather in Delhi and the time", "GetWeather,GetCurrentTime")]
    [InlineData("show cpu, ram, battery, disk space, the time and the date", "GetCpuInfo,GetMemoryInfo,GetBatteryInfo,GetDiskInfo,GetCurrentTime,GetCurrentTime")]
    [InlineData("show cpu usage and unicorn level", "GetCpuInfo,?unicorn level")]
    [InlineData("what's the time, the tide", "GetCurrentTime,?the tide")]
    [InlineData("open notepad, tell me the time, the date", "LaunchApplication,GetCurrentTime,GetCurrentTime")]
    public void EachRequestedReadingIsAStepOfItsOwn(string text, string expected) =>
        Assert.Equal(expected.Split(','), Intents(text));

    [Fact]
    public void DateAndTimeAreDifferentReadings()
    {
        var parts = CompoundCommandParser.TrySplitActionable("what is the date and time")!.Segments
            .Select(s => DeterministicCommandMatcher.TryMatch(s)!.Entities["component"]);
        Assert.Equal(["date", "time"], parts);
    }

    [Theory]
    [InlineData("type milk, eggs and bread", "milk, eggs and bread")]
    [InlineData("type the time, the date and battery", "the time, the date and battery")]
    [InlineData("type \"time, date and battery\"", "time, date and battery")]
    public void CommasInsideTypedTextDoNotSplit(string text, string typed)
    {
        Assert.Null(CompoundCommandParser.TrySplit(text));
        Assert.Equal(typed, DeterministicCommandMatcher.TryMatch(text)!.Entities.Values.OfType<string>().First().Trim('"'));
    }

    [Theory]
    [InlineData("remind me at 5 pm to check the time, date and battery")]
    [InlineData("explain memory and cpu")]
    [InlineData("what is memory and why does it matter")]
    [InlineData("read \"C:\\Work\\time, date and battery.txt\"")]
    public void OtherSentencesAreNotReadAsAListOfReadings(string text) =>
        Assert.Null(CompoundCommandParser.TrySplit(text) is { } split && split.Segments.All(s => DeterministicCommandMatcher.TryMatch(s) is not null) ? split : null);

    [Theory]
    [InlineData("Remember, for this session, that the test code is blue.")]
    [InlineData("remember for this session that the test code is blue.")]
    public void ASessionNoteMayBeSetOffByCommas(string text)
    {
        var match = DeterministicCommandMatcher.TryMatch(text)!;
        Assert.Equal(("CreateQuickNote", true, "the test code is blue."),
            (match.IntentName, (bool)match.Entities["sessionOnly"], (string)match.Entities["text"]));
        Assert.False(CompoundCommandParser.HasUnrepresentedBoundary(text));
    }

    // ── Conditions ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("If the battery is below 20%, tell me.", ConditionKind.BatteryLevel, false, "tell me")]
    [InlineData("If it is raining, open Calculator.", ConditionKind.Raining, false, "open Calculator")]
    [InlineData("if it is raining open calculator", ConditionKind.Raining, false, "open calculator")]
    [InlineData("open calculator if it is raining", ConditionKind.Raining, false, "open calculator")]
    [InlineData("open calculator unless it is raining", ConditionKind.Raining, true, "open calculator")]
    [InlineData("if it isn't raining, open calculator", ConditionKind.Raining, true, "open calculator")]
    [InlineData("Open Calculator only if it is not already running.", ConditionKind.AppOpen, true, "Open Calculator")]
    [InlineData("if spotify is running, close it", ConditionKind.AppOpen, false, "close spotify")]
    [InlineData("if the calculator app is closed, open it", ConditionKind.AppOpen, true, "open calculator")]
    [InlineData("If C:\\Work\\a.txt exists, read it.", ConditionKind.PathExists, false, "read \"C:\\Work\\a.txt\"")]
    [InlineData("If \"C:\\Work\\a, b.txt\" exists, read it.", ConditionKind.PathExists, false, "read \"C:\\Work\\a, b.txt\"")]
    [InlineData("read C:\\Work\\a.txt if it exists", ConditionKind.PathExists, false, "read C:\\Work\\a.txt")]
    [InlineData("If the previous operation failed, stop.", ConditionKind.PreviousStepFailed, false, "stop")]
    [InlineData("If the test folder exists, read the designated test file.", ConditionKind.Unknown, false, "read the designated test file")]
    [InlineData("If unicorns are flying, open Calculator.", ConditionKind.Unknown, false, "open Calculator")]
    [InlineData("agar baarish ho rahi hai to calculator kholo", ConditionKind.Raining, false, "calculator kholo")]
    [InlineData("agar baarish nahi ho rahi hai to calculator kholo", ConditionKind.Raining, true, "calculator kholo")]
    [InlineData("agar battery 20% se kam hai to batao", ConditionKind.BatteryLevel, false, "batao")]
    [InlineData("अगर बारिश हो रही है तो calculator kholo", ConditionKind.Raining, false, "calculator kholo")]
    [InlineData("अगर बैटरी 20% से कम है तो बताओ", ConditionKind.BatteryLevel, false, "बताओ")]
    public void AConditionStaysWithItsAction(string text, ConditionKind kind, bool negated, string action)
    {
        var command = ConditionalCommand.TryParse(text);
        Assert.NotNull(command);
        Assert.Equal((kind, negated, action), (command.Condition.Kind, command.Condition.Negated, command.Action));
        // Neither half is ever taken for the whole request.
        Assert.Null(DeterministicCommandMatcher.TryMatch(text));
        Assert.Null(CompoundCommandParser.TrySplit(text));
        var classified = new RequestClassifier(NullLogger<RequestClassifier>.Instance).Classify(text);
        Assert.Equal((RequestType.DeterministicCommand, RequestClassifier.ConditionalIntent), (classified.RequestType, classified.IntentName));
    }

    [Fact]
    public void TheOtherwisePartIsKept()
    {
        var command = ConditionalCommand.TryParse("If C:\\Work\\a.txt exists, read it, otherwise tell me the time.")!;
        Assert.Equal("read \"C:\\Work\\a.txt\"", command.Action);
        Assert.Equal("tell me the time", command.Otherwise);
    }

    [Theory]
    [InlineData("type call me if it is raining")]
    [InlineData("type \"open calculator if it is raining\"")]
    [InlineData("search for what to do if it is raining")]
    [InlineData("What should I do if it is raining?")]
    [InlineData("tell me if it is raining")]
    [InlineData("remind me to call mum if it is raining tomorrow at 5 pm")]
    [InlineData("can you open calculator if possible")]
    [InlineData("if I travel at 60 km per hour, how long do I need for 90 km")]
    [InlineData("Open Calculator and then open Notepad and stop if any step fails")]
    public void TheseAreNotConditionalActions(string text) => Assert.Null(ConditionalCommand.TryParse(text));

    [Theory]
    [InlineData("type call me if it is raining", "TypeText")]
    [InlineData("remind me to call mum if it is raining tomorrow at 5 pm", "CreateReminder")]
    [InlineData("tell me if it is raining", "GetWeather")]
    public void AMentionOfRainDoesNotReplaceTheRequest(string text, string intent)
    {
        var match = DeterministicCommandMatcher.TryMatch(text)!;
        Assert.Equal(intent, match.IntentName);
        if (intent == "GetWeather") Assert.Equal("", match.Entities["Location"]);
    }

    [Fact]
    public void StopBetweenStepsWatchesOnlyTheStepBefore()
    {
        var split = CompoundCommandParser.TrySplit("open notepad, then read C:\\Work\\a.txt. If the previous operation failed, stop. Then tell me the time.")!;
        Assert.Equal(3, split.Segments.Count);
        Assert.Equal(JARVIS.Contracts.Tasks.StepFailurePolicy.StopOnFailure, split.FailurePolicy);
        Assert.Equal(1, split.FailurePolicyStep);
    }

    // ── Short and reworded requests ──────────────────────────────────────────

    [Theory]
    [InlineData("time", "GetCurrentTime")]
    [InlineData("could you tell me the time please", "GetCurrentTime")]
    [InlineData("the date please", "GetCurrentTime")]
    [InlineData("battery bhi check karo", "GetBatteryInfo")]
    [InlineData("समय बताओ", "GetCurrentTime")]
    [InlineData("which processes are using the most memory", "ListProcesses")]
    [InlineData("what apps are using the most RAM?", "ListProcesses")]
    [InlineData("kaun si process sabse zyada memory use kar rahi hai", "ListProcesses")]
    public void ShortRequestsAreMatchedWithoutAI(string text, string intent) =>
        Assert.Equal(intent, DeterministicCommandMatcher.TryMatch(text)?.IntentName);

    [Theory]
    [InlineData("what is memory")]
    [InlineData("memory")]
    [InlineData("what is cpu")]
    [InlineData("is it time to go")]
    [InlineData("time flies")]
    [InlineData("which processes are using the most CPU")]
    public void SimilarSentencesAreLeftAlone(string text) => Assert.Null(DeterministicCommandMatcher.TryMatch(text));

    [Theory]
    [InlineData("move C:\\Work\\a.txt to C:\\Out\\b.txt", "C:\\Work\\a.txt", "C:\\Out\\b.txt")]
    [InlineData("move \"C:\\Work\\from a to b.txt\" to \"C:\\Out\\x.txt\"", "C:\\Work\\from a to b.txt", "C:\\Out\\x.txt")]
    [InlineData("Move the file report.txt to Documents.", "report.txt", "Documents")]
    public void AMoveNamesExactlyOneSource(string text, string source, string destination)
    {
        var match = DeterministicCommandMatcher.TryMatch(text)!;
        Assert.Equal(("MoveFile", CapabilityId.MoveFile), (match.IntentName, match.CapabilityId));
        Assert.Equal((source, destination), ((string)match.Entities["source"], (string)match.Entities["destination"]));
    }

    [Theory]
    [InlineData("move my meeting to 5 pm")]
    [InlineData("move the window to the left")]
    [InlineData("move on to the next topic")]
    [InlineData("don't move C:\\Work\\a.txt to C:\\Out\\b.txt")]
    public void OtherMovesDoNotTouchFiles(string text) =>
        Assert.NotEqual("MoveFile", DeterministicCommandMatcher.TryMatch(text)?.IntentName);

    [Theory]
    [InlineData("calculator mat kholo")]
    [InlineData("notepad band mat karo")]
    [InlineData("calculator मत खोलो")]
    [InlineData("कैलकुलेटर मत खोलो।")]
    public void AHindiProhibitionIsNeverTheAction(string text)
    {
        Assert.Equal("NegatedCommand", DeterministicCommandMatcher.TryMatch(text)?.IntentName);
        Assert.Equal("NegatedCommand", DeterministicCommandMatcher.TryMatch(text, skipNegationPatterns: true)?.IntentName);
        Assert.Equal("NegatedCommand", new RequestClassifier(NullLogger<RequestClassifier>.Instance).Classify(text).IntentName);
    }

    [Fact]
    public void AHindiCommandIsStillACommand() =>
        Assert.Equal("LaunchApplication", DeterministicCommandMatcher.TryMatch("calculator kholo")?.IntentName);

    // ── Approximate reminder times ───────────────────────────────────────────

    [Theory]
    [InlineData("http://127.0.0.1:8123/fixture?mode=test#section")]
    [InlineData("https://[::1]:8443/fixture")]
    public void Open_ExplicitHttpIp_RoutesTheCompleteUrlToBrowser(string url)
    {
        var result = DeterministicCommandMatcher.TryMatch("open " + url);
        Assert.Equal("NavigateBrowser", result?.IntentName);
        Assert.Equal(url, result!.Entities["Url"]);
    }

    [Theory]
    [InlineData("file:///C:/fixture")]
    [InlineData("ftp://127.0.0.1:8123/fixture")]
    public void Open_OtherSchemes_DoNotRouteToBrowser(string url) =>
        Assert.NotEqual("NavigateBrowser", DeterministicCommandMatcher.TryMatch("open " + url)?.IntentName);

    [Fact]
    public void Open_FileUri_IsRejectedWithAnAccurateMessage()
    {
        var result = DeterministicCommandMatcher.TryMatch("open file:///C:/fixture");
        Assert.Equal("UnsupportedResourceOperation", result?.IntentName);
        Assert.Contains("file://", result!.Entities["message"]?.ToString());
    }

    private static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 8, 6, 34, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 8, 6, 34, 0)));

    [Theory]
    [InlineData("remind me in half an hour or so to water the cactus", "water the cactus", 30)]
    [InlineData("remind me in about 30 minutes to call mum", "call mum", 30)]
    [InlineData("remind me in around 10 minutes to stretch", "stretch", 10)]
    [InlineData("remind me approximately one hour from now to rest", "rest", 60)]
    [InlineData("remind me to rest an hour or so from now", "rest", 60)]
    [InlineData("remind me to check the oven in about 15 minutes", "check the oven", 15)]
    [InlineData("remind me roughly in 2 hours to eat", "eat", 120)]
    [InlineData("remind me in 20 minutes to buy a dozen or so eggs", "buy a dozen or so eggs", 20)]
    [InlineData("remind me in 20 minutes to walk around 10 minutes", "walk around 10 minutes", 20)]
    [InlineData("remind me in 5 minutes to write about 30 words", "write about 30 words", 5)]
    [InlineData("mujhe lagbhag 10 minute mein paani peene ki yaad dilana", "paani peene", 10)]
    [InlineData("paani peene ki 10 minute baad yaad dilana", "paani peene", 10)]
    [InlineData("mujhe karib aadhe ghante mein call karna yaad dilana", "call karna", 30)]
    [InlineData("मुझे लगभग 10 मिनट में पानी पीने की याद दिलाना", "पानी पीने", 10)]
    public void ApproximateWordsBelongToTheTimeOnlyBesideIt(string text, string message, int minutes)
    {
        var result = ReminderCommandParser.TryParse(text, Now)!;
        Assert.Equal("CreateReminder", result.IntentName);
        Assert.False(result.Entities.ContainsKey("clarify"), result.Entities.GetValueOrDefault("clarify")?.ToString());
        Assert.Equal(message, result.Entities["message"]);
        Assert.Equal(Now.AddMinutes(minutes), DateTimeOffset.Parse((string)result.Entities["fireAtUtc"]));
        Assert.Equal("CreateReminder", DeterministicCommandMatcher.TryMatch(text)?.IntentName);
    }

    [Fact]
    public void HindiReminderWithoutTask_AsksWhatToRemindInsteadOfUsingPronounAsMessage()
    {
        var result = ReminderCommandParser.TryParse("5 मिनट बाद मुझे याद दिलाना", Now)!;
        Assert.Equal("CreateReminder", result.IntentName);
        Assert.True(result.Entities.ContainsKey("clarify"));
        Assert.NotEqual("मुझे", result.Entities["message"]?.ToString());
    }
}
