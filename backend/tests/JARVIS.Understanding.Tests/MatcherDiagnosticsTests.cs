using JARVIS.Understanding;
using Xunit;

namespace JARVIS.Understanding.Tests;

/// <summary>F14: matching a command must not write diagnostics to the console.</summary>
public sealed class MatcherDiagnosticsTests
{
    [Theory]
    [InlineData("search for files invoice")]
    [InlineData("remind me to call mom at 5pm")]
    [InlineData("open notepad")]
    [InlineData("something that matches nothing at all")]
    public void TryMatch_WritesNothingToConsole(string command)
    {
        var original = Console.Out;
        var captured = new StringWriter();
        try
        {
            Console.SetOut(captured);
            DeterministicCommandMatcher.TryMatch(command);
        }
        finally
        {
            Console.SetOut(original);
        }

        // Other tests may write concurrently; only the matcher's own tags count.
        Assert.DoesNotContain("[DCM", captured.ToString());
    }
}
