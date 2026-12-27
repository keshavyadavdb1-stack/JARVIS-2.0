using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>Commands that went wrong when typed into the running desktop app.</summary>
public sealed class RuntimeDefectRoutingTests
{
    [Theory]
    [InlineData(@"find files named dup in C:\work\tree", "*dup*", @"C:\work\tree")]
    [InlineData(@"find files named ""my report"" inside ""C:\my work""", "*my report*", @"C:\my work")]
    [InlineData("find files named invoice in my documents folder", "*invoice*", "documents")]
    [InlineData("find files named invoice in nowhere special", "*invoice*", "nowhere special")]
    [InlineData("find files named invoice", "*invoice*", null)]
    [InlineData("find files named invoice in my computer", "*invoice*", null)]
    public void FileSearch_KeepsTheFolderItWasGiven(string text, string query, string? folder)
    {
        var match = DeterministicCommandMatcher.TryMatch(text);

        Assert.Equal(CapabilityId.SearchFiles, match!.CapabilityId);
        Assert.Equal(query, match.Entities["query"]);
        Assert.Equal(folder, match.Entities.GetValueOrDefault("searchPath"));
    }

    [Theory]
    [InlineData("calculator ko focus mein lao")]
    [InlineData("कैलकुलेटर को फोकस में लाओ")]
    public void FocusMeinLao_FocusesTheNamedApp(string text)
    {
        var match = DeterministicCommandMatcher.TryMatch(text);

        Assert.Equal(CapabilityId.FocusWindow, match!.CapabilityId);
        Assert.Equal("calculator", match.Entities["windowPattern"].ToString(), ignoreCase: true);
    }

    [Fact]
    public void UnicodeFileName_IsReadLocally()
    {
        var match = DeterministicCommandMatcher.TryMatch(@"read C:\work\हिंदी.txt");

        Assert.Equal(CapabilityId.ReadFileContent, match!.CapabilityId);
        Assert.Equal(@"C:\work\हिंदी.txt", match.Entities["path"]);
    }

    [Theory]
    [InlineData("खुले हुए विंडो दिखाओ।", "ListOpenWindows")]
    [InlineData("which windows do i have open", "ListOpenWindows")]
    [InlineData("kaun si windows khuli hain", "ListOpenWindows")]
    [InlineData("मेरे कंप्यूटर की जानकारी बताओ।", "GetSystemHealthReport")]
    [InlineData("बैटरी कितनी है?", "GetBatteryInfo")]
    public void EverydayQuestions_NeedNoCloudProvider(string text, string intent) =>
        Assert.Equal(intent, new RequestClassifier(NullLogger<RequestClassifier>.Instance).Classify(text).IntentName);

    [Theory]
    [InlineData("for this session, remember that my test colour is turquoise")]
    [InlineData("for this session, remember that my desk is blue")]
    [InlineData("remember for this session that my test colour is turquoise")]
    public void SessionOnlyNote_IsStoredNotQuestioned(string text)
    {
        var result = new RequestClassifier(NullLogger<RequestClassifier>.Instance).Classify(text);

        Assert.Equal(JARVIS.Contracts.Interfaces.RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.CreateQuickNote, result.CapabilityId);
        Assert.Equal(true, result.ExtractedEntities!["sessionOnly"]);
    }
}
