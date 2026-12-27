using JARVIS.Contracts.Capabilities;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>F16, F18: reply text must describe what the capability actually did.</summary>
public sealed class CapabilityReplyTextTests
{
    [Fact]
    public void SendEmail_DoesNotClaimItWasSent()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("SendEmail", CapabilityResult.Success(new { opened = true }));
        Assert.DoesNotContain("sent", reply.Replace("ready to send", ""), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mail app", reply);
    }

    [Fact]
    public void Screenshot_ThatCouldNotOpen_SaysSaved()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("TakeScreenshot", CapabilityResult.Success(new
        {
            savedTo = @"C:\x.png", opened = false, message = @"Screenshot saved to C:\x.png, but I couldn't open it."
        }));
        Assert.Contains("saved", reply);
        Assert.DoesNotContain("and opened", reply);
    }
}

public sealed class MemorySessionScopeTests
{
    [Theory]
    [InlineData("RecallMemory")]
    [InlineData("CreateQuickNote")]
    [InlineData("DeleteMemory")]
    [InlineData("CorrectMemory")]
    public void MemoryCapabilities_ReceiveTheTurnsSession(string capability)
    {
        var session = Guid.NewGuid();
        var id = (JARVIS.Contracts.Capabilities.CapabilityId)typeof(JARVIS.Contracts.Capabilities.CapabilityId)
            .GetField(capability)!.GetValue(null)!;

        var scoped = JARVIS.OrchestrationKernel.LocalTaskOrchestrator.ScopeToSession(
            id, new Dictionary<string, object> { ["query"] = "x" }, session);

        Assert.Equal(session, scoped["sessionId"]);
    }
}
