using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>Round 13: multi-step commands that were split or routed wrongly.</summary>
public sealed class MultiStepRoutingTests
{
    // ── Browser + search / site: one action in the named browser ────────────

    [Theory]
    [InlineData("open brave and search for best laptops 2026", "https://www.google.com/search?q=best%20laptops%202026", "brave")]
    [InlineData("open chrome and then google cheap flights", "https://www.google.com/search?q=cheap%20flights", "chrome")]
    [InlineData("open firefox, search for weather in delhi", "https://www.google.com/search?q=weather%20in%20delhi", "firefox")]
    [InlineData("open microsoft edge and look up python tutorials on google", "https://www.google.com/search?q=python%20tutorials", "edge")]
    [InlineData("search for cat pictures in brave", "https://www.google.com/search?q=cat%20pictures", "brave")]
    [InlineData("open chrome and go to github.com", "https://github.com", "chrome")]
    [InlineData("open brave and visit github", "https://github.com", "brave")]
    [InlineData("open brave then navigate to https://example.org/docs", "https://example.org/docs", "brave")]
    [InlineData("open github.com in edge", "https://github.com", "edge")]
    public void BrowserSentence_IsOneOpenUrl(string text, string url, string browser)
    {
        var args = BrowserCommandParser.TryParse(text);
        Assert.NotNull(args);
        Assert.Equal(url, args!["url"]);
        Assert.Equal(browser, args["browser"]);

        Assert.False(CompoundCommandParser.IsCompoundCommand(text));
        var m = DeterministicCommandMatcher.TryMatch(text);
        Assert.Equal("OpenUrl", m!.IntentName);
        Assert.Equal(CapabilityId.OpenUrl, m.CapabilityId);
    }

    [Theory]
    [InlineData("open brave")]                                         // just the app
    [InlineData("open brave and close notepad")]                       // two commands
    [InlineData("open brave and search for cats and then open notepad")]
    [InlineData("open chrome and go to downloads")]                    // a folder, not a site
    [InlineData("open brave and search youtube for cats")]             // YouTube parser's
    public void NotABrowserSentence(string text)
    {
        Assert.Null(BrowserCommandParser.TryParse(text));
    }

    [Fact]
    public void YouTubeStillWinsOverBrowserSearch()
    {
        Assert.Equal("SearchYouTube", DeterministicCommandMatcher.TryMatch("open brave and search youtube for cats")!.IntentName);
    }

    // ── "go to downloads" is the folder ─────────────────────────────────────

    [Theory]
    [InlineData("go to downloads")]
    [InlineData("go to my documents folder")]
    [InlineData("navigate to desktop")]
    public void GoToFolder_IsNotAWebsite(string text)
    {
        var m = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(m);
        Assert.Equal("IntelligentSystemControl", m!.IntentName);
        Assert.EndsWith(" folder", (string)m.Entities["Query"]);
    }

    [Fact]
    public void GoToSite_StillNavigates()
    {
        Assert.Equal("NavigateBrowser", DeterministicCommandMatcher.TryMatch("go to github.com")!.IntentName);
    }

    // ── Reminders "for <time>" ──────────────────────────────────────────────

    [Theory]
    [InlineData("set a reminder for 5 pm to call mom", 17, 0, "call mom")]
    [InlineData("set reminder for 7:15 am to stretch", 7, 15, "stretch")]
    [InlineData("remind me at 5 pm to call mom", 17, 0, "call mom")]
    public void ReminderForClockTime_FiresAtThatTime(string text, int hour, int minute, string message)
    {
        var m = DeterministicCommandMatcher.TryMatch(text)!;
        Assert.Equal("CreateReminder", m.IntentName);
        Assert.False(m.Entities.ContainsKey("delayMinutes"));
        var fireAt = DateTimeOffset.Parse((string)m.Entities["fireAtUtc"]).ToLocalTime();
        Assert.Equal((hour, minute), (fireAt.Hour, fireAt.Minute));
        Assert.Equal(message, m.Entities["message"]);
    }

    [Fact]
    public void ReminderForDuration_Unchanged()
    {
        var m = DeterministicCommandMatcher.TryMatch("remind me in 5 minutes to stretch")!;
        Assert.Equal("stretch", m.Entities["message"]);
    }

    // ── Search query ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("search google for best laptops", "best laptops")]
    [InlineData("search the web for best laptops", "best laptops")]
    [InlineData("google best laptops 2026", "best laptops 2026")]
    [InlineData("search online for cheap flights", "cheap flights")]
    public void SearchQuery_DropsTheCommandWords(string text, string query)
    {
        Assert.Equal(query, EntityExtractor.ExtractSearchQuery(text));
    }

    // ── Follow-up verbs are not given the first step's verb ─────────────────

    [Theory]
    [InlineData("open downloads folder and sort by date", "sort by date")]
    [InlineData("open chrome and go back", "go back")]
    [InlineData("open notepad and select all", "select all")]
    public void FollowUpVerb_KeepsItsOwnVerb(string text, string second)
    {
        var split = CompoundCommandParser.TrySplit(text);
        Assert.NotNull(split);
        Assert.Equal(second, split!.Segments[1]);
    }
}
