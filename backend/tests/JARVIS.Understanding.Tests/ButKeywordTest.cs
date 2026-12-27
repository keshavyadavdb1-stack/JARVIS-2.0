using Xunit;
using JARVIS.Understanding;

public class ButKeywordTest
{
    [Fact]
    public void IsCompoundCommand_ButKeyword_ReturnsTrue()
    {
        // Test with exact case from API
        Assert.True(CompoundCommandParser.IsCompoundCommand("Open Notepad but don't open Calculator"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("Open Notepad and don't open Calculator"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("Open Notepad, but don't open Calculator"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("Open Notepad, Calculator but don't open Chrome"));
        
        // Also test lowercase
        Assert.True(CompoundCommandParser.IsCompoundCommand("open notepad but don't open calculator"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("open notepad and don't open calculator"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("open notepad, but don't open calculator"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("open notepad, calculator but don't open chrome"));
    }
}