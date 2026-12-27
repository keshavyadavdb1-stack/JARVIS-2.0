using JARVIS.Shell.Services;
using Xunit;

namespace JARVIS.Shell.Tests;

public sealed class MicrophoneAccessTests
{
    [Theory]
    [InlineData("Deny", "Allow", "Allow", "off for this PC")]
    [InlineData("Allow", "Deny", "Allow", "off for apps")]
    [InlineData("Allow", "Allow", "Deny", "off for desktop apps")]
    public void BlockedSwitch_IsNamed(string device, string user, string desktop, string expected) =>
        Assert.Contains(expected, MicrophoneAccess.Describe(device, user, desktop));

    [Theory]
    [InlineData("Allow")]
    [InlineData(null)]
    public void NothingDenied_IsNotReportedAsBlocked(string? value) =>
        Assert.Null(MicrophoneAccess.Describe(value, value, value));
}
