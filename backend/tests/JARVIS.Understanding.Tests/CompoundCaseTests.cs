using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>Splitting a compound command must not change the user's names.</summary>
public sealed class CompoundCaseTests
{
    [Theory]
    [InlineData("create a folder called ProjectX and open notepad", "create a folder called ProjectX")]
    [InlineData("open notepad then create a file named Report.txt", "create a file named Report.txt")]
    [InlineData("Rename notes.txt to MeetingNotes.txt and then open calculator", "rename notes.txt to MeetingNotes.txt")]
    public void UnquotedNames_KeepTheirCase(string text, string expectedSegment)
    {
        var split = CompoundCommandParser.TrySplit(text);

        Assert.NotNull(split);
        Assert.Contains(expectedSegment, split!.Segments);
    }
}
