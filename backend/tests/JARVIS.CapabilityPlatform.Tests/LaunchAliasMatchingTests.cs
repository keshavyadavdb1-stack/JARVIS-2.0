using JARVIS.CapabilityPlatform.Handlers;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// "open X" alias resolution: exact names, then partial matches on WHOLE words only.
/// Plain substring matching sent "date" to Windows Update and "pc" to About this PC.
/// </summary>
public sealed class LaunchAliasMatchingTests
{
    [Theory]
    [InlineData("chrome", "chrome.exe")]
    [InlineData("google chrome browser", "chrome.exe")]
    [InlineData("microsoft edge browser", "msedge.exe")]
    [InlineData("bluetooth settings", "ms-settings:bluetooth")]
    [InlineData("the sound settings page", "ms-settings:sound")]
    [InlineData("notepad++", "notepad++.exe")]
    public void KnownNames_Resolve(string said, string expected) =>
        Assert.Equal(expected, LaunchApplicationHandler.ResolveTarget(said));

    [Theory]
    [InlineData("date", "ms-settings:windowsupdate")]
    [InlineData("pc", "ms-settings:about")]
    [InlineData("paint", "PaintDotNet.exe")]
    public void SubstringsInsideOtherWords_DoNotMatch(string said, string wrong) =>
        Assert.NotEqual(wrong, LaunchApplicationHandler.ResolveTarget(said));
}
