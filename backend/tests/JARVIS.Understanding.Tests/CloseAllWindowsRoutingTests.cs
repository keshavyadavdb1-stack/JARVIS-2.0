using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>"close all windows" closes them (it used to only minimize them).</summary>
public sealed class CloseAllWindowsRoutingTests
{
    [Theory]
    [InlineData("close all windows")]
    [InlineData("Close all the windows.")]
    [InlineData("close all open windows")]
    [InlineData("close all my apps")]
    [InlineData("close all programs")]
    [InlineData("close every window")]
    [InlineData("close everything")]
    [InlineData("quit all applications")]
    [InlineData("please close all windows now")]
    public void CloseAll_RoutesToCloseAllWindows(string text)
    {
        var m = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(m);
        Assert.Equal("CloseAllWindows", m!.IntentName);
        Assert.Equal(CapabilityId.CloseAllWindows, m.CapabilityId);
    }

    [Theory]
    [InlineData("close all chrome windows")]   // one app's windows, not everything
    [InlineData("close all tabs")]
    [InlineData("minimize all windows")]
    [InlineData("show desktop")]
    public void OtherCommands_AreNotCloseAll(string text)
    {
        Assert.NotEqual("CloseAllWindows", DeterministicCommandMatcher.TryMatch(text)?.IntentName);
    }

    [Fact]
    public void MinimizeAll_StillMinimizes()
    {
        var m = DeterministicCommandMatcher.TryMatch("minimize all windows")!;
        Assert.Equal("ArrangeWindows", m.IntentName);
        Assert.Equal("minimizeall", m.Entities["layout"]);
    }

    [Fact]
    public void CloseAllThenShutDown_IsTwoSteps()
    {
        var split = CompoundCommandParser.TrySplit("close all windows and shut down the computer");
        Assert.NotNull(split);
        Assert.Equal("CloseAllWindows", DeterministicCommandMatcher.TryMatch(split!.Segments[0])!.IntentName);
        Assert.Equal("SetPowerState", DeterministicCommandMatcher.TryMatch(split.Segments[1])!.IntentName);
    }
}
