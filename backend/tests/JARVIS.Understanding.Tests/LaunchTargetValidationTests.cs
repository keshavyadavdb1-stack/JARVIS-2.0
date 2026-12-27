using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;
using Xunit;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Real-world observations D002 ("Open YouTube in my browser" launched "youtube in my") and
/// D030 ("Open that folder" launched a path as an application): the generic open/launch
/// pattern accepted a sentence fragment as an application name.
/// </summary>
public sealed class LaunchTargetValidationTests
{
    [Theory]
    [InlineData("Open YouTube in my browser")]
    [InlineData("Open YouTube in my browser.")]
    [InlineData("Open that folder")]
    [InlineData("Open this folder")]
    [InlineData("Open C:\\Projects\\newproject")]
    [InlineData("Open C:/Projects/newproject")]
    [InlineData("open downloads folder")]
    [InlineData("open the file in notepad")]
    public void NonApplicationTarget_IsNotLaunched(string input) =>
        Assert.NotEqual(CapabilityId.LaunchApplication, DeterministicCommandMatcher.TryMatch(input)?.CapabilityId);

    [Theory]
    [InlineData("Open Calculator", "calculator")]
    [InlineData("Open Notepad", "notepad")]
    [InlineData("launch chrome", "chrome")]
    [InlineData("open visual studio code", "vscode")]
    [InlineData("open file explorer", "explorer")]
    public void ApplicationTarget_StillLaunches(string input, string expected)
    {
        var match = DeterministicCommandMatcher.TryMatch(input);

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.LaunchApplication, match!.CapabilityId);
        Assert.Equal(expected, match.Entities["appIdentifier"]);
    }

    [Fact]
    public void NonApplicationTarget_DoesNotBecomeAnAiCapabilityExecution()
    {
        var match = DeterministicCommandMatcher.TryMatch("Open YouTube in my browser");

        Assert.True(match is null || match.CapabilityId != CapabilityId.LaunchApplication);
    }
}
