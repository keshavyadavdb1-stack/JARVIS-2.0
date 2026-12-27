using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Window commands on a fake desktop: target resolution parity, postcondition verification and
/// truthful outcomes. Nothing here touches a real window.
/// </summary>
public sealed class DesktopWindowExecutionTests
{
    private static readonly IntPtr NotepadHandle = new(101);
    private static readonly IntPtr OtherHandle = new(102);

    // ── Minimize ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Minimize_VerifiesState_EvenWhenShowWindowReturnsPreviousVisibilityFalse()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        desktop.ShowWindowReturnValue = false;   // Win32 returns previous visibility, not success
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.True(window.Minimized);
        Assert.Equal(new[] { (NotepadHandle, WindowTargets.SW_MINIMIZE) }, desktop.ShowWindowCalls);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.False(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("Minimized Untitled - Notepad.", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Minimize_AlreadyMinimized_ReportsAlreadySatisfiedWithoutOperating()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad", minimized: true);
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.True(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("Untitled - Notepad is already minimized.", payload.GetProperty("message").GetString());
        Assert.Empty(desktop.ShowWindowCalls);
        Assert.Empty(desktop.SetForegroundCalls);
        Assert.True(window.Minimized);
    }

    [Fact]
    public async Task Minimize_StateNotReached_IsFailureWithHonestMessage()
    {
        var desktop = new FakeDesktop { ShowWindowAppliesState = false, ShowWindowReturnValue = true };
        desktop.MinimizeFallbackAppliesState = false;
        desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.DeviceUnavailable, result.FailureCause);
        Assert.Equal("Windows didn't minimize Untitled - Notepad.", result.FailureMessage);
        Assert.Single(desktop.SendMinimizeCalls);
        Assert.Equal(8, desktop.Delays.Count);   // 5 postcondition checks twice, 4 bounded delays each
        Assert.All(desktop.Delays, d => Assert.Equal(WindowTargets.PostconditionDelay, d));
    }

    [Fact]
    public async Task Minimize_FallbackMessage_ReachesStateAndIsSuccess()
    {
        var desktop = new FakeDesktop { ShowWindowAppliesState = false };
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.True(window.Minimized);
        Assert.Single(desktop.SendMinimizeCalls);
    }

    [Fact]
    public async Task Minimize_StaleHandleAfterResolution_IsNotFoundWithoutOperating()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        desktop.OnEnumerationComplete = () => window.Exists = false;
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
        Assert.Equal("The window 'Untitled - Notepad' is no longer open.", result.FailureMessage);
        Assert.Empty(desktop.ShowWindowCalls);
    }

    [Fact]
    public async Task Minimize_ClosedDuringOperation_IsNotFound()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        desktop.OnShowWindow = (_, _) => { window.Exists = false; return true; };
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
        Assert.Equal("The window 'Untitled - Notepad' closed before it could be minimized.", result.FailureMessage);
    }

    [Fact]
    public async Task Minimize_OwnForegroundWindow_IsRefusedWithoutOperating()
    {
        var desktop = new FakeDesktop();
        var orb = desktop.Add(new IntPtr(900), "JARVIS", process: "JARVIS.Shell", pid: FakeDesktop.DefaultOwnPid);
        desktop.Foreground = orb.Handle;
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "window" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
        Assert.Equal("JARVIS won't minimize its own window.", result.FailureMessage);
        Assert.Empty(desktop.ShowWindowCalls);
        Assert.False(orb.Minimized);
    }

    [Fact]
    public async Task Minimize_NamedOwnWindow_IsRefused()
    {
        var desktop = new FakeDesktop();
        desktop.Add(new IntPtr(900), "JARVIS", process: "JARVIS.Shell", pid: FakeDesktop.DefaultOwnPid);
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "JARVIS" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal("JARVIS won't minimize its own window.", result.FailureMessage);
        Assert.Empty(desktop.ShowWindowCalls);
    }

    // ── Maximize ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Maximize_VerifiesState_AndReportsPerformedState()
    {
        var desktop = new FakeDesktop { ShowWindowReturnValue = false };
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new MaximizeWindowHandler(NullLogger<MaximizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MaximizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.True(window.Maximized);
        Assert.Equal(new[] { (NotepadHandle, WindowTargets.SW_MAXIMIZE) }, desktop.ShowWindowCalls);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.False(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("Maximized Untitled - Notepad.", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Maximize_AlreadyMaximized_ReportsAlreadySatisfied()
    {
        var desktop = new FakeDesktop();
        desktop.Add(NotepadHandle, "Untitled - Notepad", maximized: true);
        var handler = new MaximizeWindowHandler(NullLogger<MaximizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MaximizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Empty(desktop.ShowWindowCalls);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.True(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("Untitled - Notepad is already maximized.", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Maximize_StateNotReached_IsFailure()
    {
        var desktop = new FakeDesktop { ShowWindowAppliesState = false };
        desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new MaximizeWindowHandler(NullLogger<MaximizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MaximizeWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.DeviceUnavailable, result.FailureCause);
        Assert.Equal("Windows didn't maximize Untitled - Notepad.", result.FailureMessage);
    }

    [Fact]
    public async Task Maximize_OwnForegroundWindow_IsRefused()
    {
        var desktop = new FakeDesktop();
        var orb = desktop.Add(new IntPtr(900), "JARVIS", process: "JARVIS.Shell", pid: FakeDesktop.DefaultOwnPid);
        desktop.Foreground = orb.Handle;
        var handler = new MaximizeWindowHandler(NullLogger<MaximizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MaximizeWindowArgs { WindowPattern = "this window" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal("JARVIS won't maximize its own window.", result.FailureMessage);
        Assert.Empty(desktop.ShowWindowCalls);
    }

    // ── Restore ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Restore_MinimizedWindow_BecomesNormal()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad", minimized: true);
        var handler = new RestoreWindowHandler(NullLogger<RestoreWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new RestoreWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.False(window.Minimized);
        Assert.False(window.Maximized);
        Assert.Equal(new[] { (NotepadHandle, WindowTargets.SW_RESTORE) }, desktop.ShowWindowCalls);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.False(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("Restored Untitled - Notepad.", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Restore_MaximizedWindow_BecomesNormal()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad", maximized: true);
        var handler = new RestoreWindowHandler(NullLogger<RestoreWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new RestoreWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.False(window.Minimized);
        Assert.False(window.Maximized);
    }

    [Fact]
    public async Task Restore_AlreadyNormal_ReportsAlreadySatisfied()
    {
        var desktop = new FakeDesktop();
        desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new RestoreWindowHandler(NullLogger<RestoreWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new RestoreWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Empty(desktop.ShowWindowCalls);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.True(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("Untitled - Notepad is already restored.", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Restore_StateNotReached_IsFailure()
    {
        var desktop = new FakeDesktop { ShowWindowAppliesState = false };
        desktop.Add(NotepadHandle, "Untitled - Notepad", minimized: true);
        var handler = new RestoreWindowHandler(NullLogger<RestoreWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new RestoreWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.DeviceUnavailable, result.FailureCause);
        Assert.Equal("Windows didn't restore Untitled - Notepad.", result.FailureMessage);
    }

    [Fact]
    public async Task Restore_OwnWindow_IsRefused()
    {
        var desktop = new FakeDesktop();
        desktop.Add(new IntPtr(900), "JARVIS", process: "JARVIS.Shell", pid: FakeDesktop.DefaultOwnPid);
        var handler = new RestoreWindowHandler(NullLogger<RestoreWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new RestoreWindowArgs { WindowPattern = "JARVIS" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal("JARVIS won't restore its own window.", result.FailureMessage);
        Assert.Empty(desktop.ShowWindowCalls);
    }

    [Fact]
    public async Task Restore_MissingArguments_IsInvalidValue()
    {
        var handler = new RestoreWindowHandler(NullLogger<RestoreWindowHandler>.Instance);
        var result = await handler.ExecuteAsync(new RestoreWindowArgs(), default);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    // ── Focus ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Focus_ResolvesActivatableUwpFrame_AndConfirmsForeground()
    {
        var desktop = new FakeDesktop();
        var (content, frame) = desktop.AddUwpCalculator("Calculator");
        var handler = new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new FocusWindowArgs { ProcessName = "calc.exe" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(frame.Handle, desktop.Foreground);
        Assert.NotEqual(content.Handle, desktop.Foreground);
        Assert.DoesNotContain(content.Handle, desktop.BringToFrontCalls);
    }

    [Fact]
    public async Task Focus_WindowsRefusesForeground_IsFailure()
    {
        var desktop = new FakeDesktop { BringToFrontFails = true };
        desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new FocusWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.DeviceUnavailable, result.FailureCause);
        Assert.Equal("Windows did not let me bring Untitled - Notepad to the front.", result.FailureMessage);
    }

    [Fact]
    public async Task Focus_MinimizedWindow_IsRestoredThenFocused()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad", minimized: true);
        var handler = new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new FocusWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.False(window.Minimized);
        Assert.Equal(NotepadHandle, desktop.Foreground);
        Assert.Contains((NotepadHandle, WindowTargets.SW_RESTORE), desktop.ShowWindowCalls);
    }

    [Fact]
    public async Task Focus_RetriesResolutionThreeTimesWithBoundedDelay()
    {
        var desktop = new FakeDesktop();
        var handler = new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new FocusWindowArgs { WindowPattern = "Missing" }, default);

        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
        Assert.Equal(2, desktop.Delays.Count);
        Assert.All(desktop.Delays, d => Assert.Equal(WindowTargets.ResolutionDelay, d));
    }

    [Fact]
    public async Task Focus_OwnWindowOnly_IsRefusedWithoutActivation()
    {
        var desktop = new FakeDesktop();
        var orb = desktop.Add(new IntPtr(900), "JARVIS", process: "JARVIS.Shell", pid: FakeDesktop.DefaultOwnPid);
        var handler = new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new FocusWindowArgs { WindowPattern = "JARVIS" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
        Assert.Equal("JARVIS won't focus its own window.", result.FailureMessage);
        Assert.NotEqual(orb.Handle, desktop.Foreground);
        Assert.Empty(desktop.BringToFrontCalls);
    }

    // ── Close ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Close_ClosedWindow_IsSuccessAndReportsSubmission()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new CloseWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.False(window.Exists);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.True(payload.GetProperty("closed").GetBoolean());
        Assert.True(payload.GetProperty("requestSubmitted").GetBoolean());
        Assert.Equal("closed", payload.GetProperty("state").GetString());
        Assert.Equal("Closed Untitled - Notepad.", payload.GetProperty("message").GetString());
        Assert.Single(desktop.PostCloseCalls);
    }

    [Fact]
    public async Task Close_WindowStaysOpen_IsPartialSuccessNotFalseSuccess()
    {
        var desktop = new FakeDesktop { CloseOnPostClose = false };
        desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new CloseWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.PartialSuccess, result.Outcome);
        Assert.Contains("Asked Untitled - Notepad to close; it is still open", result.CompensationRequired);
        Assert.Equal(20, desktop.Delays.Count);
        Assert.All(desktop.Delays, d => Assert.Equal(TimeSpan.FromMilliseconds(100), d));
    }

    [Fact]
    public async Task Close_WindowClosesAfterDelay_IsSuccess()
    {
        var desktop = new FakeDesktop { CloseOnPostClose = false };
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        var polls = 0;
        desktop.OnDelay = _ => { if (++polls >= 3) window.Exists = false; };
        var handler = new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new CloseWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(3, desktop.Delays.Count);
    }

    [Fact]
    public async Task Close_RequestCouldNotBePosted_IsFailure()
    {
        var desktop = new FakeDesktop { PostCloseResult = false };
        desktop.Add(NotepadHandle, "Untitled - Notepad");
        var handler = new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new CloseWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.DeviceUnavailable, result.FailureCause);
        Assert.Equal("Windows didn't let me ask Untitled - Notepad to close.", result.FailureMessage);
        Assert.Empty(desktop.Delays);
    }

    [Fact]
    public async Task Close_OwnForegroundWindow_IsRefused()
    {
        var desktop = new FakeDesktop();
        var orb = desktop.Add(new IntPtr(900), "JARVIS", process: "JARVIS.Shell", pid: FakeDesktop.DefaultOwnPid);
        desktop.Foreground = orb.Handle;
        var handler = new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new CloseWindowArgs { Foreground = true }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal("JARVIS won't close its own window.", result.FailureMessage);
        Assert.Empty(desktop.PostCloseCalls);
    }

    [Fact]
    public async Task Close_ForegroundWindow_ClosesIt()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        desktop.Foreground = window.Handle;
        var handler = new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new CloseWindowArgs { Foreground = true }, default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.False(window.Exists);
    }

    [Fact]
    public async Task Close_StaleHandle_IsNotFoundWithoutPosting()
    {
        var desktop = new FakeDesktop();
        var window = desktop.Add(NotepadHandle, "Untitled - Notepad");
        desktop.OnEnumerationComplete = () => window.Exists = false;
        var handler = new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new CloseWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
        Assert.Empty(desktop.PostCloseCalls);
    }

    // ── Show desktop ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ShowDesktop_VerifiesAllWindowsMinimized()
    {
        var normal = 2;
        var minimized = 0;
        var delays = new List<TimeSpan>();
        var handler = new ShowDesktopHandler(NullLogger<ShowDesktopHandler>.Instance)
        {
            NormalAppWindows = () => normal,
            MinimizeAll = () => { minimized++; normal = 0; },
            ToggleFallback = () => { },
            Delay = (d, _) => { delays.Add(d); return Task.CompletedTask; }
        };

        var result = await handler.ExecuteAsync(new ShowDesktopArgs(), default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(1, minimized);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.False(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("Desktop shown (all windows minimized).", payload.GetProperty("message").GetString());
        Assert.Empty(delays);
    }

    [Fact]
    public async Task ShowDesktop_AlreadyShowing_ReportsAlreadySatisfied()
    {
        var minimized = 0;
        var handler = new ShowDesktopHandler(NullLogger<ShowDesktopHandler>.Instance)
        {
            NormalAppWindows = () => 0,
            MinimizeAll = () => minimized++,
            ToggleFallback = () => { },
            Delay = (_, _) => Task.CompletedTask
        };

        var result = await handler.ExecuteAsync(new ShowDesktopArgs(), default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(0, minimized);
        var payload = JsonSerializer.SerializeToElement(result.OutputPayload!);
        Assert.True(payload.GetProperty("alreadySatisfied").GetBoolean());
        Assert.Equal("The desktop is already showing.", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ShowDesktop_WindowsRemain_IsFailureNotSuccess()
    {
        var delays = new List<TimeSpan>();
        var handler = new ShowDesktopHandler(NullLogger<ShowDesktopHandler>.Instance)
        {
            NormalAppWindows = () => 2,
            MinimizeAll = () => { },
            ToggleFallback = () => { },
            Delay = (d, _) => { delays.Add(d); return Task.CompletedTask; }
        };

        var result = await handler.ExecuteAsync(new ShowDesktopArgs(), default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.DeviceUnavailable, result.FailureCause);
        Assert.Equal("Windows didn't minimize all windows (2 still open).", result.FailureMessage);
        Assert.Equal(4, delays.Count);
        Assert.All(delays, d => Assert.Equal(TimeSpan.FromMilliseconds(50), d));
    }

    [Fact]
    public async Task ShowDesktop_ShellFailure_UsesFallbackAndVerifies()
    {
        var normal = 1;
        var fallback = 0;
        var handler = new ShowDesktopHandler(NullLogger<ShowDesktopHandler>.Instance)
        {
            NormalAppWindows = () => normal,
            MinimizeAll = () => throw new InvalidOperationException("shell unavailable"),
            ToggleFallback = () => { fallback++; normal = 0; },
            Delay = (_, _) => Task.CompletedTask
        };

        var result = await handler.ExecuteAsync(new ShowDesktopArgs(), default);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(1, fallback);
    }

    // ── Target resolution parity and identity ────────────────────────────────

    [Fact]
    public async Task AllWindowCommandsResolveTheSameUwpFrameAndTouchOnlyThatWindow()
    {
        // Minimize
        var minimizeDesktop = new FakeDesktop();
        var (_, minFrame) = minimizeDesktop.AddUwpCalculator("Calculator");
        var minOther = minimizeDesktop.Add(OtherHandle, "Untitled - Notepad", process: "notepad", pid: 10);
        var min = await new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = minimizeDesktop.Surface }
            .ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Calculator" }, default);
        Assert.Equal(CapabilityResultOutcome.Success, min.Outcome);
        Assert.Equal(new[] { (minFrame.Handle, WindowTargets.SW_MINIMIZE) }, minimizeDesktop.ShowWindowCalls);
        Assert.False(minOther.Minimized);

        // Maximize
        var maximizeDesktop = new FakeDesktop();
        var (_, maxFrame) = maximizeDesktop.AddUwpCalculator("Calculator");
        var maxOther = maximizeDesktop.Add(OtherHandle, "Untitled - Notepad", process: "notepad", pid: 10);
        var max = await new MaximizeWindowHandler(NullLogger<MaximizeWindowHandler>.Instance)
            { Windows = maximizeDesktop.Surface }
            .ExecuteAsync(new MaximizeWindowArgs { WindowPattern = "Calculator" }, default);
        Assert.Equal(CapabilityResultOutcome.Success, max.Outcome);
        Assert.Equal(new[] { (maxFrame.Handle, WindowTargets.SW_MAXIMIZE) }, maximizeDesktop.ShowWindowCalls);
        Assert.False(maxOther.Maximized);

        // Restore
        var restoreDesktop = new FakeDesktop();
        var (_, restoreFrame) = restoreDesktop.AddUwpCalculator("Calculator", minimized: true);
        var restoreOther = restoreDesktop.Add(OtherHandle, "Untitled - Notepad", process: "notepad", pid: 10,
            minimized: true);
        var restore = await new RestoreWindowHandler(NullLogger<RestoreWindowHandler>.Instance)
            { Windows = restoreDesktop.Surface }
            .ExecuteAsync(new RestoreWindowArgs { WindowPattern = "Calculator" }, default);
        Assert.Equal(CapabilityResultOutcome.Success, restore.Outcome);
        Assert.Equal(new[] { (restoreFrame.Handle, WindowTargets.SW_RESTORE) }, restoreDesktop.ShowWindowCalls);
        Assert.True(restoreOther.Minimized);

        // Focus
        var focusDesktop = new FakeDesktop();
        var (_, focusFrame) = focusDesktop.AddUwpCalculator("Calculator");
        var focusOther = focusDesktop.Add(OtherHandle, "Untitled - Notepad", process: "notepad", pid: 10);
        var focus = await new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
            { Windows = focusDesktop.Surface }
            .ExecuteAsync(new FocusWindowArgs { WindowPattern = "Calculator" }, default);
        Assert.Equal(CapabilityResultOutcome.Success, focus.Outcome);
        Assert.Equal(focusFrame.Handle, focusDesktop.Foreground);
        Assert.NotEqual(focusOther.Handle, focusDesktop.Foreground);

        // Close
        var closeDesktop = new FakeDesktop();
        var (_, closeFrame) = closeDesktop.AddUwpCalculator("Calculator");
        var closeOther = closeDesktop.Add(OtherHandle, "Untitled - Notepad", process: "notepad", pid: 10);
        var close = await new CloseWindowHandler(NullLogger<CloseWindowHandler>.Instance)
            { Windows = closeDesktop.Surface }
            .ExecuteAsync(new CloseWindowArgs { WindowPattern = "Calculator" }, default);
        Assert.Equal(CapabilityResultOutcome.Success, close.Outcome);
        Assert.Equal(new[] { closeFrame.Handle }, closeDesktop.PostCloseCalls);
        Assert.False(closeFrame.Exists);
        Assert.True(closeOther.Exists);
    }

    [Fact]
    public void Resolver_IgnoresInvisibleTinyShellAndHostedContentWindows()
    {
        var desktop = new FakeDesktop();
        desktop.Add(new IntPtr(1), "Notes", visible: false);
        desktop.Add(new IntPtr(2), "Notes", width: 60, height: 60);                    // tiny utility window
        desktop.Add(new IntPtr(3), "Notes", className: "Shell_TrayWnd");
        desktop.Add(new IntPtr(4), "Notes", className: "Progman");
        desktop.Add(new IntPtr(5), "Notes", className: "Windows.UI.Core.CoreWindow", process: "CalculatorApp");
        var expected = desktop.Add(new IntPtr(6), "Notes - Notepad", width: 800, height: 600);

        var match = WindowTargets.FindWindow(desktop.Surface, "Notes", null);

        Assert.Equal(WindowMatchKind.Found, match.Kind);
        Assert.Equal(expected.Handle, match.Handle);
    }

    [Fact]
    public void Resolver_KeepsMinimizedTinyWindowFindable()
    {
        var desktop = new FakeDesktop();
        var minimized = desktop.Add(new IntPtr(7), "Notes", width: 60, height: 60, minimized: true);

        var match = WindowTargets.FindWindow(desktop.Surface, "Notes", null);

        Assert.Equal(WindowMatchKind.Found, match.Kind);
        Assert.Equal(minimized.Handle, match.Handle);
    }

    [Fact]
    public void Resolver_SimilarApplicationNames_UsesProcessFilterAndTitle()
    {
        var desktop = new FakeDesktop();
        var notepad = desktop.Add(new IntPtr(11), "Notes - Notepad", process: "notepad", pid: 10);
        var word = desktop.Add(new IntPtr(12), "Notes - Word", process: "WINWORD", pid: 11);

        Assert.Equal(notepad.Handle, WindowTargets.FindWindow(desktop.Surface, "Notes", "notepad").Handle);
        Assert.Equal(word.Handle, WindowTargets.FindWindow(desktop.Surface, "Notes", "winword").Handle);
    }

    [Fact]
    public void Resolver_ProcessFallbackFindsByProcessName()
    {
        var desktop = new FakeDesktop();
        var notepad = desktop.Add(new IntPtr(13), "Untitled", process: "notepad", pid: 10);

        var match = WindowTargets.FindWithProcessFallback(desktop.Surface, "notepad", null);

        Assert.Equal(WindowMatchKind.Found, match.Kind);
        Assert.Equal(notepad.Handle, match.Handle);
    }

    [Fact]
    public async Task Resolution_RetriesThreeTimesWithBoundedDelay()
    {
        var desktop = new FakeDesktop();
        var handler = new MinimizeWindowHandler(NullLogger<MinimizeWindowHandler>.Instance)
            { Windows = desktop.Surface };

        var result = await handler.ExecuteAsync(new MinimizeWindowArgs { WindowPattern = "Missing" }, default);

        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
        Assert.Equal(2, desktop.Delays.Count);
        Assert.All(desktop.Delays, d => Assert.Equal(WindowTargets.ResolutionDelay, d));
    }

    [Fact]
    public void Resolver_PrefersFrontWindowOfNamedProcess()
    {
        var desktop = new FakeDesktop();
        var front = desktop.Add(new IntPtr(21), "Untitled - Notepad", process: "notepad", pid: 10, width: 400, height: 300);
        desktop.Add(new IntPtr(22), "other.txt - Notepad", process: "notepad", pid: 10, width: 1200, height: 900);

        var match = WindowTargets.FindWindow(desktop.Surface, null, "notepad");

        Assert.Equal(front.Handle, match.Handle);
    }

    [Theory]
    [InlineData("MinimizeWindow", "WIN.Manage", RiskTier.Low)]
    [InlineData("MaximizeWindow", "WIN.Manage", RiskTier.Low)]
    [InlineData("RestoreWindow", "WIN.Manage", RiskTier.Low)]
    [InlineData("CloseWindow", "WIN.Manage", RiskTier.Medium)]
    [InlineData("FocusWindow", "WIN.Focus", RiskTier.Low)]
    [InlineData("ShowDesktop", "WIN.Manage", RiskTier.Low)]
    public void WindowCommandAuthorizationMetadataIsUnchanged(string capabilityId, string scope, RiskTier risk)
    {
        var metadata = capabilityId switch
        {
            "MinimizeWindow" => MinimizeWindowHandler.Metadata,
            "MaximizeWindow" => MaximizeWindowHandler.Metadata,
            "RestoreWindow" => RestoreWindowHandler.Metadata,
            "CloseWindow" => CloseWindowHandler.Metadata,
            "FocusWindow" => FocusWindowHandler.Metadata,
            "ShowDesktop" => ShowDesktopHandler.Metadata,
            _ => throw new InvalidOperationException()
        };
        Assert.Equal(scope, metadata.PermissionScope);
        Assert.Equal(risk, metadata.RiskTier);
    }
}

/// <summary>One fake window; a fake desktop can flip its state like a real window would.</summary>
internal sealed class FakeWindow
{
    public IntPtr Handle { get; init; }
    public string Title { get; set; } = "";
    public string ClassName { get; init; } = "Notepad";
    public string? ProcessName { get; init; } = "notepad";
    public uint Pid { get; set; }
    public bool Exists { get; set; } = true;
    public bool Visible { get; set; } = true;
    public bool Minimized { get; set; }
    public bool Maximized { get; set; }
    public int Width { get; init; } = 800;
    public int Height { get; init; } = 600;
    public List<string> Children { get; } = [];
}

internal sealed class FakeDesktop
{
    public const uint DefaultOwnPid = 4242;

    public uint OwnPid { get; init; } = DefaultOwnPid;
    public List<FakeWindow> Windows { get; } = [];
    public IntPtr Foreground { get; set; }
    public bool ShowWindowAppliesState { get; set; } = true;
    public bool ShowWindowReturnValue { get; set; } = true;
    public bool MinimizeFallbackAppliesState { get; set; } = true;
    public bool PostCloseResult { get; set; } = true;
    public bool CloseOnPostClose { get; set; } = true;
    public bool BringToFrontFails { get; set; }

    public List<(IntPtr Handle, int Command)> ShowWindowCalls { get; } = [];
    public List<IntPtr> SetForegroundCalls { get; } = [];
    public List<IntPtr> BringToFrontCalls { get; } = [];
    public List<IntPtr> SendMinimizeCalls { get; } = [];
    public List<IntPtr> PostCloseCalls { get; } = [];
    public List<TimeSpan> Delays { get; } = [];
    public int SleepCalls { get; private set; }

    public Action? OnEnumerationComplete { get; set; }
    public Func<IntPtr, int, bool>? OnShowWindow { get; set; }
    public Action<FakeWindow>? OnPostClose { get; set; }
    public Action<TimeSpan>? OnDelay { get; set; }

    public FakeWindow Add(IntPtr handle, string title, string process = "notepad", uint pid = 100,
        string className = "Notepad", bool visible = true, bool minimized = false, bool maximized = false,
        int width = 800, int height = 600)
    {
        var window = new FakeWindow
        {
            Handle = handle, Title = title, ProcessName = process, Pid = pid, ClassName = className,
            Visible = visible, Minimized = minimized, Maximized = maximized, Width = width, Height = height
        };
        Windows.Add(window);
        return window;
    }

    public (FakeWindow Content, FakeWindow Frame) AddUwpCalculator(string title, bool minimized = false)
    {
        var content = Add(new IntPtr(301), title, process: "CalculatorApp", pid: 301,
            className: "Windows.UI.Core.CoreWindow", minimized: minimized);
        var frame = Add(new IntPtr(302), title, process: "ApplicationFrameHost", pid: 302,
            className: "ApplicationFrameWindow", minimized: minimized);
        frame.Children.Add("CalculatorApp");
        return (content, frame);
    }

    private FakeWindow? Find(IntPtr handle) => Windows.FirstOrDefault(w => w.Handle == handle);

    public WindowSurface Surface => new()
    {
        OwnProcessId = OwnPid,
        ForegroundWindow = () => Foreground,
        EnumWindows = visitor =>
        {
            foreach (var window in Windows.ToList())
            {
                if (!window.Exists) continue;
                if (!visitor(window.Handle)) break;
            }
            OnEnumerationComplete?.Invoke();
        },
        IsWindow = h => Find(h)?.Exists == true,
        IsVisible = h => Find(h)?.Visible == true,
        IsMinimized = h => Find(h)?.Minimized == true,
        IsMaximized = h => Find(h)?.Maximized == true,
        Title = h => Find(h)?.Title ?? "",
        ClassName = h => Find(h)?.ClassName ?? "",
        Bounds = h => Find(h) is { } w ? (0, 0, w.Width, w.Height) : (0, 0, 0, 0),
        ProcessId = h => Find(h)?.Pid ?? 0,
        ProcessName = h => Find(h)?.ProcessName,
        ChildProcessNames = h => Find(h)?.Children ?? (IReadOnlyList<string>)[],
        ShowWindow = (h, cmd) =>
        {
            ShowWindowCalls.Add((h, cmd));
            var window = Find(h);
            if (window is null || !window.Exists) return false;
            if (OnShowWindow is not null) return OnShowWindow(h, cmd);
            if (ShowWindowAppliesState) Apply(window, cmd);
            return ShowWindowReturnValue;
        },
        SetForeground = h => { SetForegroundCalls.Add(h); return true; },
        BringToFront = h =>
        {
            BringToFrontCalls.Add(h);
            if (!BringToFrontFails && Find(h) is { Exists: true })
                Foreground = h;
        },
        IsForeground = h => Foreground == h,
        SendMinimize = h =>
        {
            SendMinimizeCalls.Add(h);
            var window = Find(h);
            if (window is { Exists: true } && MinimizeFallbackAppliesState)
            {
                window.Minimized = true;
                window.Maximized = false;
            }
            return true;
        },
        PostClose = h =>
        {
            PostCloseCalls.Add(h);
            var window = Find(h);
            if (!PostCloseResult || window is null) return PostCloseResult;
            if (OnPostClose is not null) OnPostClose(window);
            else if (CloseOnPostClose) window.Exists = false;
            return true;
        },
        Delay = (delay, ct) =>
        {
            Delays.Add(delay);
            OnDelay?.Invoke(delay);
            return Task.CompletedTask;
        },
        Sleep = _ => SleepCalls++
    };

    private static void Apply(FakeWindow window, int command)
    {
        switch (command)
        {
            case WindowTargets.SW_MINIMIZE:
                window.Minimized = true;
                window.Maximized = false;
                break;
            case WindowTargets.SW_MAXIMIZE:
                window.Maximized = true;
                window.Minimized = false;
                break;
            case WindowTargets.SW_RESTORE:
                window.Minimized = false;
                window.Maximized = false;
                window.Visible = true;
                break;
        }
    }
}
