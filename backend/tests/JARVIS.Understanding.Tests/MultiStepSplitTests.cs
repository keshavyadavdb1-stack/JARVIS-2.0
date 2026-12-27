using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>Round 16: how multi-step sentences are split into steps.</summary>
public sealed class MultiStepSplitTests
{
    private static string[] Split(string text) =>
        CompoundCommandParser.TrySplit(text)?.Segments.ToArray() ?? Array.Empty<string>();

    // ── Typed text stays whole and keeps its case ───────────────────────────

    [Theory]
    [InlineData("open notepad, type my shopping list milk eggs and bread",
        new[] { "open notepad", "type my shopping list milk eggs and bread" })]
    [InlineData("open notepad and type Hello World",
        new[] { "open notepad", "type Hello World" })]
    [InlineData("open notepad, type Dear Sir, then press enter and type Thanks a lot",
        new[] { "open notepad", "type Dear Sir", "press enter", "type Thanks a lot" })]
    [InlineData("open notepad, type \"buy milk and eggs\" and save it",
        new[] { "open notepad", "type \"buy milk and eggs\"", "save it" })]
    [InlineData("open notepad and type hello and then save it",
        new[] { "open notepad", "type hello", "save it" })]
    public void TypedText_IsOneStep(string text, string[] expected)
    {
        Assert.Equal(expected, Split(text));
    }

    [Fact]
    public void TypingAList_IsNotACompoundCommand()
    {
        Assert.False(CompoundCommandParser.IsCompoundCommand("type milk, eggs and bread"));
        Assert.Null(CompoundCommandParser.TrySplit("type milk, eggs and bread"));
    }

    // ── "write X" after opening an app is typing ────────────────────────────

    [Theory]
    [InlineData("open notepad and write hello", "type hello")]
    [InlineData("open notepad and write hello in it", "type hello")]
    [InlineData("open notepad and type hello in it", "type hello")]
    [InlineData("open notepad and write a shopping list", "write a shopping list")]   // content request: AI
    public void WriteAfterOpening(string text, string second)
    {
        Assert.Equal(second, Split(text)[1]);
    }

    // ── Joining words and punctuation ───────────────────────────────────────

    [Theory]
    [InlineData("first open notepad then type hello", new[] { "open notepad", "type hello" })]
    [InlineData("open notepad, after that type hello", new[] { "open notepad", "type hello" })]
    [InlineData("open notepad and also open calculator", new[] { "open notepad", "open calculator" })]
    [InlineData("open notepad; type hello", new[] { "open notepad", "type hello" })]
    [InlineData("open notepad. Then type hello", new[] { "open notepad", "type hello" })]
    [InlineData("open notepad. type hello", new[] { "open notepad", "type hello" })]
    [InlineData("open notepad, type hello", new[] { "open notepad", "type hello" })]
    [InlineData("open notepad then wait 2 seconds and type hello", new[] { "open notepad", "wait 2 seconds", "type hello" })]
    public void JoiningWords_AreNotPartOfASteps(string text, string[] expected)
    {
        Assert.Equal(expected, Split(text));
    }

    // ── A shared verb carries over to a bare item ───────────────────────────

    [Theory]
    [InlineData("turn on wifi and bluetooth", new[] { "turn on wifi", "turn on bluetooth" })]
    [InlineData("turn off bluetooth and wifi", new[] { "turn off bluetooth", "turn off wifi" })]
    [InlineData("close notepad and open calculator and paint", new[] { "close notepad", "open calculator", "open paint" })]
    [InlineData("open notepad and calculator then close notepad", new[] { "open notepad", "open calculator", "close notepad" })]
    [InlineData("set volume to 30 and brightness to 50", new[] { "set volume to 30", "set brightness to 50" })]
    [InlineData("open notepad, calculator and paint", new[] { "open notepad", "open calculator", "open paint" })]
    public void SharedVerb_CarriesOver(string text, string[] expected)
    {
        Assert.Equal(expected, Split(text));
    }

    [Fact]
    public void FullClause_DoesNotTakeTheVerb()
    {
        Assert.Equal(new[] { "set volume to 30", "tell me the time" }, Split("set volume to 30 and then tell me the time"));
    }

    // ── A browser and what to do in it stay together ────────────────────────

    [Fact]
    public void OpenBrowserThenSearch_IsOneStep()
    {
        var steps = Split("open chrome and search for weather then open notepad");
        Assert.Equal(new[] { "open chrome and search for weather", "open notepad" }, steps);

        var m = DeterministicCommandMatcher.TryMatch(steps[0])!;
        Assert.Equal("OpenUrl", m.IntentName);
        Assert.Equal("chrome", m.Entities["browser"]);
    }

    [Fact]
    public void YouTubeDotCom_IsAYouTubeSearch()
    {
        var m = DeterministicCommandMatcher.TryMatch("open chrome, go to youtube.com and search for lofi")!;
        Assert.Equal("SearchYouTube", m.IntentName);
        Assert.Equal("lofi", m.Entities["Query"]);
        Assert.Equal("chrome", m.Entities["Browser"]);
    }

    // ── Wait steps ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("wait 2 seconds", 2)]
    [InlineData("wait for 3 seconds", 3)]
    [InlineData("wait a second", 1)]
    [InlineData("wait a few seconds", 3)]
    [InlineData("pause for 1 minute", 60)]
    [InlineData("hold on 5 secs", 5)]
    public void Wait_IsAPause(string text, double seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), CompoundCommandParser.TryParseWait(text));
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("pause the music")]
    [InlineData("wait 5 minutes")]          // longer than a minute
    [InlineData("wait for me")]
    public void NotAWait(string text)
    {
        Assert.Null(CompoundCommandParser.TryParseWait(text));
    }
}

/// <summary>Round 16: single commands that multi-step sentences depend on.</summary>
public sealed class MultiStepCommandTests
{
    [Theory]
    [InlineData("increase the volume", "SetSystemVolume")]
    [InlineData("lower the volume", "SetSystemVolume")]
    [InlineData("increase the brightness", "SetDisplayBrightness")]
    [InlineData("save it", "SendKeyboardShortcut")]
    [InlineData("save the file", "SendKeyboardShortcut")]
    public void Recognised(string text, string intent)
    {
        Assert.Equal(intent, DeterministicCommandMatcher.TryMatch(text)?.IntentName);
    }

    [Theory]
    [InlineData("set a timer for 5 minutes", 300, "Your 5-minute timer is up")]
    [InlineData("start a 30 second timer", 30, "Your 30-second timer is up")]
    [InlineData("set timer for 1 hour", 3600, "Your 1-hour timer is up")]
    public void Timer_IsAReminder(string text, int seconds, string message)
    {
        var before = DateTimeOffset.Now;
        var m = DeterministicCommandMatcher.TryMatch(text)!;
        Assert.Equal("CreateReminder", m.IntentName);
        Assert.Equal(CapabilityId.CreateReminder, m.CapabilityId);
        Assert.Equal(message, m.Entities["message"]);
        var fireAt = DateTimeOffset.Parse((string)m.Entities["fireAtUtc"]);
        Assert.InRange((fireAt - before).TotalSeconds, seconds - 1, seconds + 5);
    }

    [Theory]
    [InlineData("open the first result")]
    [InlineData("open the next video")]
    public void ThingOnScreen_IsNotAnApp(string text)
    {
        Assert.NotEqual("LaunchApplication", DeterministicCommandMatcher.TryMatch(text)?.IntentName);
    }

    [Fact]
    public void OpenApp_StillLaunches()
    {
        Assert.Equal("LaunchApplication", DeterministicCommandMatcher.TryMatch("open notepad")?.IntentName);
        Assert.Equal("LaunchApplication", DeterministicCommandMatcher.TryMatch("start spotify")?.IntentName);
    }
}

/// <summary>Round 16: which multi-step sentences the AI planner should plan as a whole.</summary>
public sealed class StepNeedingAITests
{
    private static bool NeedsAI(string text) =>
        CompoundCommandParser.TrySplit(text) is { } split && CompoundCommandParser.HasStepNeedingAI(split);

    [Theory]
    [InlineData("open whatsapp and send hi to mom")]
    [InlineData("open notepad and write a shopping list")]
    [InlineData("create a folder called drafts inside projects and open notepad")]
    [InlineData("open downloads and sort by date")]
    public void PlannedByAI(string text) => Assert.True(NeedsAI(text));

    [Theory]
    [InlineData("open notepad and type hello")]
    [InlineData("open paint and close it")]                // "it" is resolved while running
    [InlineData("open notepad and tell me a joke")]        // chat, not an action
    [InlineData("turn on wifi and bluetooth")]
    [InlineData("open notepad then wait 2 seconds and type hello")]
    [InlineData("take a screenshot and open it")]
    [InlineData("create a folder called projects on desktop and open notepad")]
    public void RunStepByStep(string text) => Assert.False(NeedsAI(text));
}
