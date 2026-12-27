using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;
using Xunit;

namespace JARVIS.Understanding.Tests;

/// <summary>Commands that failed when JARVIS was run for real on 2026-12-12.</summary>
public sealed class WholeSentenceRoutingTests
{
    [Theory]
    [InlineData("run workflow focus mode", "focus mode")]
    [InlineData("run the focus mode workflow", "focus mode")]
    [InlineData("start workflow \"focus mode\"", "focus mode")]
    [InlineData("please run my Morning Routine workflow.", "Morning Routine")]
    [InlineData("run workflow end of day", "end of day")]
    public void WorkflowName_IsNotReadAsAnotherCommand(string input, string name)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.Equal(CapabilityId.RunWorkflow, match!.CapabilityId);
        Assert.Equal(name, match.Entities["DefinitionId"]);
    }

    [Theory]
    [InlineData("list workflows")]
    [InlineData("show me all my workflows")]
    [InlineData("what workflows do I have?")]
    public void ListWorkflows_IsAnsweredLocally(string input) =>
        Assert.Equal(CapabilityId.ListWorkflows, DeterministicCommandMatcher.TryMatch(input)!.CapabilityId);

    [Theory]
    [InlineData("remember my parking spot is level 3", "my parking spot is level 3")]
    [InlineData("Remember my Wi-Fi password is Hunter2", "my Wi-Fi password is Hunter2")]
    [InlineData("remember I parked by the lift", "I parked by the lift")]
    public void RememberFact_IsStored(string input, string note)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.Equal(CapabilityId.CreateQuickNote, match!.CapabilityId);
        Assert.Equal(note, match.Entities["text"]);
    }

    [Theory]
    [InlineData("remember my birthday?")]
    [InlineData("remember what my parking spot is?")]
    [InlineData("remember when my flight is")]
    [InlineData("remember I told you about my car")]
    [InlineData("remember to buy milk")]
    [InlineData("do you remember my parking spot")]
    public void RememberQuestionOrTask_IsNotStoredAsAFact(string input) =>
        Assert.NotEqual("CreateQuickNote", DeterministicCommandMatcher.TryMatch(input)?.IntentName);

    [Theory]
    [InlineData("create a folder called TestCase", "TestCase")]
    [InlineData("make a new folder named Tax 2026", "Tax 2026")]
    [InlineData("create folder called \"Rock and Roll\"", "Rock and Roll")]
    public void NamedFolder_KeepsItsNameAndCase(string input, string path)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.Equal(CapabilityId.CreateFolder, match!.CapabilityId);
        Assert.Equal(path, match.Entities["path"]);
    }

    [Fact]
    public void NamedFolder_OnDesktop_UsesTheDesktopPath()
    {
        var match = DeterministicCommandMatcher.TryMatch("create a folder called Projects on the desktop");

        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Projects"),
            match!.Entities["path"]);
    }

    [Fact]
    public void NamedFolder_InAnUnknownPlace_IsLeftForTheAI() =>
        Assert.Null(DeterministicCommandMatcher.TryMatch("create a folder called Drafts inside Projects"));

    [Fact]
    public void NamedFolder_ThenOpenApp_RunsBothStepsLocally()
    {
        var split = CompoundCommandParser.TrySplitActionable("create a folder called TestCase and open paint");

        Assert.NotNull(split);
        Assert.False(CompoundCommandParser.HasStepNeedingAI(split!));
        Assert.Equal(["create a folder called TestCase", "open paint"], split!.Segments);
    }
}
