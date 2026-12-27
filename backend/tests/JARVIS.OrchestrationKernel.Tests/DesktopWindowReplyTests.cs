using JARVIS.Contracts.Capabilities;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Window replies use the handler's verified outcome: performed, already satisfied, failed,
/// partial or indeterminate. No constant success sentence hides a failure.
/// </summary>
public sealed class DesktopWindowReplyTests
{
    [Fact]
    public void MinimizeReply_UsesVerifiedHandlerMessage()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("MinimizeWindow",
            CapabilityResult.Success(new { windowTitle = "Notepad", message = "Notepad is already minimized." }));
        Assert.Equal("Notepad is already minimized.", reply);
    }

    [Fact]
    public void MinimizeReply_FallsBackToWindowTitleWhenNoMessage()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("MinimizeWindow",
            CapabilityResult.Success(new { windowTitle = "Notepad" }));
        Assert.Equal("Minimized Notepad.", reply);
    }

    [Theory]
    [InlineData("MaximizeWindow", "Maximized Notepad.")]
    [InlineData("RestoreWindow", "Restored Notepad.")]
    [InlineData("ShowDesktop", "Desktop shown (all windows minimized).")]
    public void WindowReplies_UseHandlerMessageInsteadOfConstant(string capability, string message)
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse(capability,
            CapabilityResult.Success(new { windowTitle = "Notepad", message }));
        Assert.Equal(message, reply);
    }

    [Theory]
    [InlineData("MaximizeWindow", "Window maximized.")]
    [InlineData("RestoreWindow", "Window restored.")]
    [InlineData("ShowDesktop", "Desktop shown.")]
    public void WindowReplies_KeepNeutralFallbackOnlyForPayloadsWithoutMessage(string capability, string fallback)
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse(capability,
            CapabilityResult.Success(new { windowTitle = "Notepad" }));
        Assert.Equal(fallback, reply);
    }

    [Theory]
    [InlineData("MinimizeWindow", "Windows didn't minimize Notepad.")]
    [InlineData("MaximizeWindow", "Windows didn't maximize Notepad.")]
    [InlineData("RestoreWindow", "Windows didn't restore Notepad.")]
    [InlineData("FocusWindow", "Windows did not let me bring Notepad to the front.")]
    [InlineData("ShowDesktop", "Windows didn't minimize all windows (1 still open).")]
    public void FailedWindowOperation_IsNotReportedAsSuccess(string capability, string failure)
    {
        var result = CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, failure);

        var reply = TurnOrchestrator.ComposeCapabilityResponse(capability, result);

        Assert.Equal(failure, reply);
        Assert.DoesNotContain("maximized.", reply);
        Assert.DoesNotContain("restored.", reply);
        Assert.DoesNotContain("Desktop shown.", reply);
    }

    [Fact]
    public void WindowOperationRefusal_ReportsTheRefusal()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("MinimizeWindow",
            CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "JARVIS won't minimize its own window."));

        Assert.Equal("JARVIS won't minimize its own window.", reply);
    }

    [Fact]
    public void FailedWindowOperationWithoutMessage_StillHasAHonestFallback()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("MaximizeWindow",
            CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, ""));

        Assert.Equal("The device is unavailable right now.", reply);
    }

    [Fact]
    public void PartialClose_ReportsThatTheWindowIsStillOpen()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("CloseWindow",
            CapabilityResult.PartialSuccess("Asked Notepad to close; it is still open."));

        Assert.Equal("Asked Notepad to close; it is still open.", reply);
    }

    [Fact]
    public void IndeterminateWindowOperation_ReportsUncertainty()
    {
        var reply = TurnOrchestrator.ComposeCapabilityResponse("ShowDesktop",
            CapabilityResult.Indeterminate("Check whether the windows are minimized."));

        Assert.Equal("I couldn't confirm the outcome. Check whether the windows are minimized.", reply);
    }
}
