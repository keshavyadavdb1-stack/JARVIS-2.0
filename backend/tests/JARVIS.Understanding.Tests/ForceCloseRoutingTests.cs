using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>"force close X" ends the process X forcibly; it is not a graceful window close.</summary>
public sealed class ForceCloseRoutingTests
{
    [Theory]
    [InlineData("force close chrome", "chrome")]
    [InlineData("force quit spotify", "spotify")]
    [InlineData("Force close the Notepad app.", "Notepad")]
    [InlineData("force kill discord", "discord")]
    public void ForceClose_TerminatesTheNamedProcess_Forcibly(string text, string process)
    {
        var m = DeterministicCommandMatcher.TryMatch(text);

        Assert.NotNull(m);
        Assert.Equal(CapabilityId.TerminateProcess, m!.CapabilityId);
        Assert.Equal(process, m.Entities["processName"]);
        Assert.Equal(true, m.Entities["force"]);
    }

    [Fact]
    public void Kill_IsNotForced_UnlessAsked()
    {
        var m = DeterministicCommandMatcher.TryMatch("kill chrome")!;
        Assert.Equal("chrome", m.Entities["processName"]);
    }
}
