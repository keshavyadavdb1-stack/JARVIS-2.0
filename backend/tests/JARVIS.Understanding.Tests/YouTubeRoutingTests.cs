using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// "open brave and then search for youtube and play latest bollywood music" is one action:
/// a YouTube search (and play) in Brave. Split into steps it became a local file search for
/// "youtube" and a bare media-key "play" that lost the query and the browser.
/// </summary>
public sealed class YouTubeRoutingTests
{
    [Theory]
    // text, query, play, browser
    [InlineData("open brave and then search for youtube and play latest bollywood music", "latest bollywood music", true, "brave")]
    [InlineData("Open Brave and then search for YouTube and play latest Bollywood music.", "latest Bollywood music", true, "brave")]
    [InlineData("open brave and search youtube for latest bollywood music", "latest bollywood music", false, "brave")]
    [InlineData("open brave, go to youtube and search for lofi beats", "lofi beats", false, "brave")]
    [InlineData("open brave then go to youtube then play lofi beats", "lofi beats", true, "brave")]
    [InlineData("open youtube and play arijit singh songs", "arijit singh songs", true, null)]
    [InlineData("go to youtube and search for cat videos", "cat videos", false, null)]
    [InlineData("search youtube for lofi beats", "lofi beats", false, null)]
    [InlineData("search youtube for lofi beats and play it", "lofi beats", true, null)]
    [InlineData("search on youtube for lofi beats and play the first video", "lofi beats", true, null)]
    [InlineData("play latest bollywood music on youtube", "latest bollywood music", true, null)]
    [InlineData("play shape of you on youtube in chrome", "shape of you", true, "chrome")]
    [InlineData("play songs in hindi on youtube", "songs in hindi", true, null)]
    [InlineData("search for lofi beats on youtube", "lofi beats", false, null)]
    [InlineData("open youtube in brave and play rock and roll music", "rock and roll music", true, "brave")]
    [InlineData("open youtube and play arijit singh songs in microsoft edge", "arijit singh songs", true, "edge")]
    [InlineData("can you play some lofi music on youtube please", "lofi music", true, null)]
    [InlineData("launch chrome and play despacito on youtube", "despacito", true, "chrome")]
    public void WholeSentence_IsOneYouTubeAction(string text, string query, bool play, string? browser)
    {
        var args = YouTubeCommandParser.TryParse(text);
        Assert.NotNull(args);
        Assert.Equal(query, args!["Query"]);
        Assert.Equal(play, args["Play"]);
        Assert.Equal(browser, args.TryGetValue("Browser", out var b) ? b : null);

        Assert.False(CompoundCommandParser.IsCompoundCommand(text));
        Assert.Null(CompoundCommandParser.TrySplit(text));

        var m = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(m);
        Assert.Equal("SearchYouTube", m!.IntentName);
        Assert.Equal(CapabilityId.SearchYouTube, m.CapabilityId);
    }

    [Theory]
    [InlineData("open youtube in brave", "brave")]
    [InlineData("open brave and go to youtube", "brave")]
    public void YouTubeHome_InNamedBrowser(string text, string browser)
    {
        var args = YouTubeCommandParser.TryParse(text);
        Assert.NotNull(args);
        Assert.False(args!.ContainsKey("Query"));
        Assert.Equal(false, args["Play"]);
        Assert.Equal(browser, args["Browser"]);
    }

    [Theory]
    [InlineData("open youtube")]                                          // handled by the default-browser route
    [InlineData("play music")]                                            // unchanged: media key
    [InlineData("open youtube and search for cats and then open notepad")] // two commands
    [InlineData("open youtube and close notepad")]
    [InlineData("what is youtube")]
    [InlineData("close youtube")]
    [InlineData("play it on youtube")]
    public void NotAWholeYouTubeRequest(string text)
    {
        Assert.Null(YouTubeCommandParser.TryParse(text));
    }

    [Fact]
    public void YouTubeQueryFollowedByAnotherCommand_StaysCompound()
    {
        var split = CompoundCommandParser.TrySplit("open youtube and search for cats and then open notepad");
        Assert.NotNull(split);
        Assert.Contains("open notepad", split!.Segments);
    }

    [Fact]
    public void PlainOpenYouTube_KeepsLaunchRoute()
    {
        Assert.Equal("OpenUrl", DeterministicCommandMatcher.TryMatch("open youtube")!.IntentName);
    }
}
