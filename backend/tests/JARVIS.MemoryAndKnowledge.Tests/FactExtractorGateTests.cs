using JARVIS.MemoryAndKnowledge;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// The AI fact-extraction call is made only for messages that can state something about
/// the user; commands, questions and greetings stay local (token saving, no feature loss).
/// </summary>
public sealed class FactExtractorGateTests
{
    [Theory]
    [InlineData("I read a quote: I like jet skis.")]
    [InlineData("I am not interested in chess.")]
    [InlineData("I work at a library?")]
    [InlineData("I am tired.")]
    public void LocalLearning_SkipsQuotedQuestionsAndTransientStatements(string input) =>
        Assert.Empty(FactExtractor.Extract(input));

    [Theory]
    [InlineData("Jarvis, I speak Bengali.", "User speaks Bengali")]
    [InlineData("My favourite cuisine is Thai.", "User's favorite cuisine is Thai")]
    public void LocalLearning_ExtractsDirectFacts(string input, string expected) =>
        Assert.Equal(expected, Assert.Single(FactExtractor.Extract(input)).Content);

    [Theory]
    [InlineData("my sister's name is Priya")]
    [InlineData("I'm allergic to peanuts")]
    [InlineData("I just moved to Pune with my family")]
    [InlineData("remember that my favourite colour is blue")]
    [InlineData("take a note my test code is 4729")]
    [InlineData("we're planning a trip to Goa in March")]
    [InlineData("jarvis, I usually start work at 9")]
    public void PersonalStatements_StillReachTheAI(string input) =>
        Assert.True(FactExtractor.MayStatePersonalInfo(input));

    [Theory]
    [InlineData("set volume to 50")]
    [InlineData("what's the weather")]
    [InlineData("cancel reminder 997c5afe-4670-4feb-93e0-1fd13c4e4480")]
    [InlineData("open my downloads folder")]
    [InlineData("remind me to stretch in 10 minutes")]
    [InlineData("what is my cpu usage")]
    [InlineData("am i connected to the internet")]
    [InlineData("have i got any reminders")]
    [InlineData("remind me i have a meeting with my boss at 5")]
    [InlineData("what reminders do i have tomorrow")]
    [InlineData("do i have anything at 6")]
    [InlineData("set an alarm, i have to wake up at 6")]
    [InlineData("type my address in the box")]
    [InlineData("press my favourite shortcut")]
    [InlineData("thanks")]
    [InlineData("hello")]
    [InlineData("")]
    public void CommandsQuestionsAndGreetings_StayLocal(string input) =>
        Assert.False(FactExtractor.MayStatePersonalInfo(input));
}
