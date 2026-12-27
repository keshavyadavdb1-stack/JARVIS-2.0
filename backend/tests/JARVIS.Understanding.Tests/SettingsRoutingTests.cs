using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Wi-Fi / Bluetooth on-off and the extra Windows settings route locally (no AI tokens);
/// sentences that only mention these words keep their previous routing.
/// </summary>
public sealed class SettingsRoutingTests
{
    private static DeterministicMatch Match(string text)
    {
        var m = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(m);
        return m!;
    }

    [Theory]
    [InlineData("turn off wifi", "wifi", false)]
    [InlineData("turn on the wi-fi", "wifi", true)]
    [InlineData("turn wifi off", "wifi", false)]
    [InlineData("disable wifi", "wifi", false)]
    [InlineData("disconnect wifi", "wifi", false)]
    [InlineData("wifi on", "wifi", true)]
    [InlineData("turn on bluetooth", "bluetooth", true)]
    [InlineData("please turn off bluetooth", "bluetooth", false)]
    [InlineData("switch bluetooth on", "bluetooth", true)]
    public void RadioOnOff_RoutesToSetRadioState(string text, string radio, bool enable)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.SetRadioState, m.CapabilityId);
        Assert.Equal(radio, m.Entities["radio"]);
        Assert.Equal(enable, m.Entities["enable"]);
    }

    [Fact]
    public void ToggleBluetooth_HasNoEnable()
    {
        var m = Match("toggle bluetooth");
        Assert.Equal(CapabilityId.SetRadioState, m.CapabilityId);
        Assert.False(m.Entities.ContainsKey("enable"));
    }

    [Theory]
    [InlineData("mute the microphone", false)]
    [InlineData("mute my mic", false)]
    [InlineData("unmute the mic", true)]
    [InlineData("turn off the microphone", false)]
    [InlineData("turn the mic on", true)]
    public void Microphone_IsNotTheSpeakerVolume(string text, bool enable)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ToggleSystemSetting, m.CapabilityId);
        Assert.Equal("microphone", m.Entities["setting"]);
        Assert.Equal(enable, m.Entities["enable"]);
    }

    [Theory]
    [InlineData("turn off transparency", false)]
    [InlineData("enable transparency effects", true)]
    public void Transparency_Toggles(string text, bool enable)
    {
        var m = Match(text);
        Assert.Equal("transparency", m.Entities["setting"]);
        Assert.Equal(enable, m.Entities["enable"]);
    }

    [Theory]
    [InlineData("set the screen timeout to 10 minutes", "screentimeout", 10)]
    [InlineData("set screen timeout to 1 hour", "screentimeout", 60)]
    [InlineData("turn off the screen after 5 minutes", "screentimeout", 5)]
    [InlineData("never turn off the screen", "screentimeout", 0)]
    [InlineData("set sleep timeout to 30 minutes", "sleeptimeout", 30)]
    [InlineData("put the computer to sleep after 20 minutes", "sleeptimeout", 20)]
    [InlineData("sleep timeout never", "sleeptimeout", 0)]
    public void Timeouts_CarryMinutes(string text, string setting, int minutes)
    {
        var m = Match(text);
        Assert.Equal(CapabilityId.ToggleSystemSetting, m.CapabilityId);
        Assert.Equal(setting, m.Entities["setting"]);
        Assert.Equal(minutes, m.Entities["minutes"]);
    }

    [Theory]
    [InlineData("set power mode to best performance", "best performance")]
    [InlineData("switch to balanced mode", "balanced")]
    [InlineData("enable battery saver mode", "battery saver")]
    [InlineData("change the power mode to best power efficiency", "best power efficiency")]
    public void PowerMode_CarriesMode(string text, string mode)
    {
        var m = Match(text);
        Assert.Equal("powermode", m.Entities["setting"]);
        Assert.Equal(mode, m.Entities["mode"]);
    }

    [Theory]
    [InlineData("never turn off the screen")]
    [InlineData("never let the pc sleep")]
    public void NeverTimeout_IsNotANegatedCommand(string text) =>
        Assert.Null(DeterministicCommandMatcher.TryMatchForNegation(text));

    [Fact]
    public void RealNegation_StillDetected() =>
        Assert.NotNull(DeterministicCommandMatcher.TryMatchForNegation("don't turn off the wifi"));

    // Existing routes that must not change.
    [Theory]
    [InlineData("mute", "SetSystemVolume")]
    [InlineData("unmute the volume", "SetSystemVolume")]
    [InlineData("put the computer to sleep", "SetPowerState")]
    [InlineData("turn on dark mode", "ToggleSystemSetting")]
    public void ExistingCommands_KeepTheirRoute(string text, string intent) =>
        Assert.Equal(intent, Match(text).IntentName);

    [Theory]
    [InlineData("how do i turn on bluetooth")]
    [InlineData("connect to wifi")]
    [InlineData("disconnect my bluetooth headphones")]
    [InlineData("disconnect bluetooth")]
    [InlineData("what is my screen timeout")]
    [InlineData("switch to performance")]
    [InlineData("my mic is not working")]
    public void NotASettingsCommand_IsNotMatchedAsOne(string text)
    {
        var m = DeterministicCommandMatcher.TryMatch(text);
        Assert.True(m is null || (m.CapabilityId != CapabilityId.SetRadioState
                                  && !(m.Entities.TryGetValue("setting", out var s) && s is "microphone" or "screentimeout" or "powermode")),
            $"'{text}' matched {m?.IntentName}");
    }
}
