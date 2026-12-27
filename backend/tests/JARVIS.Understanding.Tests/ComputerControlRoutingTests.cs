using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Computer-control commands routed locally (no AI tokens), the bugs found while testing them,
/// and near-misses that must keep their previous routing.
/// </summary>
public sealed class ComputerControlRoutingTests
{
    private static DeterministicMatch Match(string text)
    {
        var m = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(m);
        return m!;
    }

    [Theory]
    [InlineData("increase volume by 10", "SetSystemVolume", 10.0)]
    [InlineData("turn the volume up by 15", "SetSystemVolume", 15.0)]
    [InlineData("volume down 20", "SetSystemVolume", -20.0)]
    public void VolumeByAmount_IsADelta(string text, string intent, double delta)
    {
        var m = Match(text);
        Assert.Equal(intent, m.IntentName);
        Assert.Equal(delta, Convert.ToDouble(m.Entities["delta"]));
        Assert.False(m.Entities.ContainsKey("level"));
    }

    [Theory]
    [InlineData("set volume to 30", 30.0)]
    [InlineData("increase volume to 60", 60.0)]
    public void VolumeToAmount_IsALevel(string text, double level) =>
        Assert.Equal(level, Convert.ToDouble(Match(text).Entities["level"]));

    [Fact]
    public void UnmuteTheVolume_Unmutes() => Assert.Equal(false, Match("unmute the volume").Entities["mute"]);

    [Theory]
    [InlineData("lower the brightness by 20", -20)]
    [InlineData("make the screen darker", -10)]
    [InlineData("make the screen brighter", 10)]
    public void BrightnessChanges_RouteToBrightness(string text, int delta)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.SetDisplayBrightness, m.CapabilityId);
        Assert.Equal(delta, Convert.ToInt32(m.Entities["delta"]));
    }

    [Theory]
    [InlineData("copy", "copy")]
    [InlineData("copy that", "copy")]
    [InlineData("paste it", "paste")]
    [InlineData("select everything", "select all")]
    [InlineData("undo", "undo")]
    [InlineData("open a new tab", "new tab")]
    [InlineData("close this tab", "close tab")]
    [InlineData("refresh the page", "refresh")]
    [InlineData("press ctrl c", "ctrl+c")]
    [InlineData("press ctrl+shift+esc", "ctrl+shift+esc")]
    [InlineData("press alt tab", "alt+tab")]
    [InlineData("press windows d", "win+d")]
    public void Shortcuts_RouteToSendKeyboardShortcut(string text, string shortcut)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.SendKeyboardShortcut, m.CapabilityId);
        Assert.Equal(shortcut, m.Entities["shortcut"]);
    }

    [Theory]
    [InlineData("press enter", "enter")]
    [InlineData("hit the escape key", "esc")]
    [InlineData("press page down", "pagedown")]
    [InlineData("press f5", "f5")]
    public void SingleKeys_RouteToSendKeyboardShortcut(string text, string key)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.SendKeyboardShortcut, m.CapabilityId);
        Assert.Equal(key, m.Entities["key"]);
    }

    [Theory]
    [InlineData("type hello world", "hello world")]
    [InlineData("type \"Hello there\"", "Hello there")]
    public void Type_RoutesToTypeText(string text, string typed)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.TypeText, m.CapabilityId);
        Assert.Equal(typed, m.Entities["text"]);
    }

    [Theory]
    [InlineData("scroll down", -1)]
    [InlineData("scroll up", 1)]
    [InlineData("scroll down 5", -5)]
    public void Scroll_RoutesToScrollMouse(string text, int lines)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ScrollMouse, m.CapabilityId);
        Assert.Equal(lines, m.Entities["lines"]);
    }

    [Theory]
    [InlineData("click", "left", false)]
    [InlineData("right click", "right", false)]
    [InlineData("double-click here", "left", true)]
    public void Click_RoutesToClickMouse(string text, string button, bool doubleClick)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ClickMouse, m.CapabilityId);
        Assert.Equal(button, m.Entities["button"]);
        Assert.Equal(doubleClick, m.Entities["doubleClick"]);
    }

    [Fact]
    public void MoveMouse_ToCoordinates()
    {
        var m = Match("move the cursor to 800, 400");
        Assert.Equal(CapabilityId.MoveMouse, m.CapabilityId);
        Assert.Equal(800, m.Entities["x"]);
        Assert.Equal(400, m.Entities["y"]);
    }

    [Theory]
    [InlineData("close paint", "paint")]
    [InlineData("close the calculator window", "calculator")]
    [InlineData("quit spotify", "spotify")]
    public void CloseAnyApp_RoutesToCloseWindow(string text, string target)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.CloseWindow, m.CapabilityId);
        Assert.Equal(target, m.Entities["windowPattern"]);
    }

    [Fact]
    public void EndTask_RoutesToTerminateProcess() =>
        Assert.Equal("paint", Match("end task paint").Entities["processName"]);

    [Theory]
    [InlineData("resume")]
    [InlineData("resume music")]
    [InlineData("unpause")]
    public void Resume_PlaysMedia(string text) => Assert.Equal("Play", Match(text).Entities["command"]);

    [Fact]
    public void WhatAppsAreRunning_ListsOpenApps() =>
        Assert.Equal(CapabilityId.ListOpenWindows, Match("what apps are running").CapabilityId);

    [Fact]
    public void OpenFileExplorer_LaunchesExplorer()
    {
        var m = Match("open file explorer");
        Assert.Equal(CapabilityId.LaunchApplication, m.CapabilityId);
        Assert.Equal("explorer", m.Entities["appIdentifier"]);
    }

    [Fact]
    public void CopyFile_UsesTheNamedFile()
    {
        var m = Match("copy file notes.txt to documents");
        Assert.Equal(CapabilityId.CopyFile, m.CapabilityId);
        Assert.Equal("notes.txt", m.Entities["sourcePath"]);
    }

    [Theory]
    [InlineData("hide file extensions", "showfileextensions", false)]
    [InlineData("disable file extensions", "showfileextensions", false)]
    [InlineData("show file extensions", "showfileextensions", true)]
    [InlineData("hide hidden files", "showhiddenfiles", false)]
    [InlineData("show hidden files", "showhiddenfiles", true)]
    [InlineData("disable dark mode", "darkmode", false)]
    [InlineData("dark mode on", "darkmode", true)]
    public void SettingToggles_ReadOnOffAsWholeWords(string text, string setting, bool enable)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ToggleSystemSetting, m.CapabilityId);
        Assert.Equal(setting, m.Entities["setting"]);
        Assert.Equal(enable, m.Entities["enable"]);
    }

    [Theory]
    [InlineData("minimize all windows", "minimizeall")]
    [InlineData("hide everything", "minimizeall")]
    [InlineData("restore all windows", "restoreall")]
    [InlineData("bring back my windows", "restoreall")]
    [InlineData("show all windows", "restoreall")]
    [InlineData("undo minimize all", "restoreall")]
    [InlineData("tile windows", "tile")]
    [InlineData("tile my windows", "tile")]
    [InlineData("arrange windows side by side", "vertical")]
    [InlineData("cascade windows", "cascade")]
    public void WindowLayouts_RouteToArrangeWindows(string text, string layout)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ArrangeWindows, m.CapabilityId);
        Assert.Equal(layout, m.Entities["layout"]);
    }

    [Theory]
    [InlineData("show desktop")]
    [InlineData("show my desktop")]
    [InlineData("show the desktop")]
    [InlineData("show me the desktop")]
    public void ShowDesktopPhrases_RouteToShowDesktop(string text)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ShowDesktop, m.CapabilityId);
    }

    [Fact]
    public void RestoreOneWindow_StaysSingleWindow() =>
        Assert.Equal(CapabilityId.RestoreWindow, Match("restore notepad").CapabilityId);

    [Theory]
    [InlineData("pause", "Pause")]
    [InlineData("play", "Play")]
    [InlineData("pause the music", "Pause")]
    [InlineData("next song", "Next")]
    [InlineData("previous track", "Previous")]
    public void MediaCommands_RouteToControlMediaPlayback(string text, string command)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ControlMediaPlayback, m.CapabilityId);
        Assert.Equal(command, m.Entities["command"]);
    }

    [Theory]
    [InlineData("shut down", "Shutdown")]
    [InlineData("shutdown the computer", "Shutdown")]
    [InlineData("turn off my computer", "Shutdown")]
    [InlineData("restart", "Restart")]
    [InlineData("restart my pc now", "Restart")]
    [InlineData("reboot the computer", "Restart")]
    [InlineData("go to sleep", "Sleep")]
    [InlineData("put the computer to sleep", "Sleep")]
    [InlineData("hibernate", "Hibernate")]
    [InlineData("lock", "Lock")]
    [InlineData("lock the screen", "Lock")]
    [InlineData("please lock my pc", "Lock")]
    public void WholePowerCommands_RouteToSetPowerState(string text, string state)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.SetPowerState, m.CapabilityId);
        Assert.Equal(state, m.Entities["state"]);
    }

    // These used to ask to shut down / restart / sleep / lock the computer.
    [Theory]
    [InlineData("restart spotify")]
    [InlineData("restart the song")]
    [InlineData("restart the app")]
    [InlineData("set a sleep timer")]
    [InlineData("how did i sleep")]
    [InlineData("lock the door")]
    [InlineData("lock screen timeout")]
    [InlineData("shut down chrome")]
    public void NotAPowerCommand_NeverRoutesToSetPowerState(string text) =>
        Assert.NotEqual(CapabilityId.SetPowerState, DeterministicCommandMatcher.TryMatch(text)?.CapabilityId);

    [Theory]
    [InlineData("shut down chrome", "chrome")]
    [InlineData("exit spotify", "spotify")]
    public void ShutDownOrExitAnApp_ClosesIt(string text, string target)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.CloseWindow, m.CapabilityId);
        Assert.Equal(target, m.Entities["windowPattern"]);
    }

    [Theory]
    [InlineData("snap window left", "win+left")]
    [InlineData("snap this window to the right", "win+right")]
    [InlineData("next tab", "ctrl+tab")]
    public void WindowAndTabSwitching_RouteToShortcuts(string text, string shortcut)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.SendKeyboardShortcut, m.CapabilityId);
        Assert.Equal(shortcut, m.Entities["shortcut"]);
    }

    [Theory]
    [InlineData("what window is active")]
    [InlineData("What window is active?")]
    public void WhatWindowIsActive_GetsActiveWindowInfo(string command) =>
        Assert.Equal(CapabilityId.GetActiveWindowInfo, Match(command).CapabilityId);

    [Fact]
    public void FindButtonScopesTheSearchToButtons()
    {
        var result = Match("Find button QaCounter517");
        Assert.Equal(CapabilityId.FindUiElement, result.CapabilityId);
        Assert.Equal("button", result.Entities["controlType"]);
        Assert.Equal("QaCounter517", result.Entities["name"]);
    }

    [Theory]
    [InlineData("next window", "next")]
    [InlineData("switch windows", "next")]
    [InlineData("switch to the next window", "next")]
    [InlineData("previous window", "previous")]
    [InlineData("switch back", "previous")]
    [InlineData("go back to the last window", "previous")]
    public void WindowCycling_RoutesToFocusWindow(string text, string cycle)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.FocusWindow, m.CapabilityId);
        Assert.Equal(cycle, m.Entities["cycle"]);
    }

    [Fact]
    public void SwitchToNamedApp_StillFocusesIt() =>
        Assert.Equal("chrome", Match("switch to chrome").Entities["windowPattern"]);

    [Fact]
    public void GoBack_IsStillPreviousTrack() =>
        Assert.Equal("Previous", Match("go back").Entities["command"]);

    [Theory]
    [InlineData("restart spotify", "spotify")]
    [InlineData("relaunch google chrome", "google chrome")]
    [InlineData("restart the paint app", "paint")]
    public void RestartApp_SplitsIntoCloseThenOpen(string text, string app)
    {
        Assert.Equal(CapabilityId.LaunchApplication, Match(text).CapabilityId);
        Assert.True(CompoundCommandParser.IsCompoundCommand(text));
        var split = CompoundCommandParser.TrySplit(text);
        Assert.NotNull(split);
        Assert.Equal(new[] { $"close {app}", $"open {app}" }, split!.Segments);
    }

    [Theory]
    [InlineData("restart the song")]
    [InlineData("restart it")]
    [InlineData("restart the app")]
    [InlineData("restart jarvis")]
    [InlineData("restart my computer")]
    [InlineData("restart")]
    public void RestartNonApps_AreNotExpanded(string text) =>
        Assert.Null(CompoundCommandParser.TrySplit(text));

    // Near-misses: not a whole input command, so they keep going to the AI.
    [Theory]
    [InlineData("hit me with a joke")]
    [InlineData("press the submit button")]
    [InlineData("type hello in notepad")]
    [InlineData("what type of file is this")]
    [InlineData("click the submit button")]
    [InlineData("scroll to the bottom")]
    [InlineData("close it")]
    [InlineData("close the reminder")]
    public void NearMisses_AreNotMatchedLocally(string text) =>
        Assert.Null(DeterministicCommandMatcher.TryMatch(text));
}
