using JARVIS.Host;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace JARVIS.Integration.Tests;

public sealed class BrowserBridgeSettingsTests
{
    [Fact]
    public void MissingSetting_DefaultsToDisabled()
    {
        var configuration = new ConfigurationBuilder().Build();
        Assert.False(BrowserBridgeSettings.IsEnabled(configuration));
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void BooleanSetting_IsValidatedAndRead(string value, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["BrowserBridge:Enabled"] = value }).Build();
        Assert.Equal(expected, BrowserBridgeSettings.IsEnabled(configuration));
    }

    [Fact]
    public void InvalidSetting_FailsWithClearMessage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["BrowserBridge:Enabled"] = "sometimes" }).Build();
        var error = Assert.Throws<InvalidOperationException>(() => BrowserBridgeSettings.IsEnabled(configuration));
        Assert.Contains("BrowserBridge:Enabled", error.Message);
    }

    [Fact]
    public void UserConfigOverlay_CanReactivateAfterRestart()
    {
        var root = Directory.CreateTempSubdirectory("jarvis-browserbridge-config-");
        try
        {
            var dataDir = Path.Combine(root.FullName, "data");
            var defaults = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JARVIS:DataDirectory"] = dataDir,
                ["BrowserBridge:Enabled"] = "false"
            }).Build();
            var trusted = new ConfigurationBuilder().Build();

            var before = new HostConfiguration(defaults, trusted);
            Assert.False(BrowserBridgeSettings.IsEnabled(before.Effective));

            Directory.CreateDirectory(dataDir);
            File.WriteAllText(Path.Combine(dataDir, HostConfiguration.FileName),
                """{"BrowserBridge":{"Enabled":true}}""");

            var restarted = new HostConfiguration(defaults, trusted);
            Assert.True(BrowserBridgeSettings.IsEnabled(restarted.Effective));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
