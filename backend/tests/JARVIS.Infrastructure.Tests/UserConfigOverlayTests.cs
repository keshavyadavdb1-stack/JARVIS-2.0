using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Infrastructure.Tests;

// Ensure tests run in isolation to prevent shared state issues
[Collection("UserConfigOverlay")]
public sealed class UserConfigOverlayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"jarvis-cfg-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task SecretKey_Rejected()
    {
        var overlay = Overlay();
        var result = await overlay.SetAsync("AI:GroqApiKey", "sk-leak");
        Assert.False(result.Succeeded);
        Assert.Contains("secret", result.FailureDetail, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_dir, "userconfig.json")));
    }

    [Fact]
    public async Task DynamicSafeKey_WritesAndPublishesEvt16()
    {
        var bus = new RecordingBus();
        var overlay = Overlay(bus);
        var result = await overlay.SetAsync("Shell:AlwaysOnTop", "false");
        Assert.True(result.Succeeded);
        Assert.False(result.RestartRequired);
        Assert.Contains(bus.Published, e => e is ConfigurationChanged c && c.ChangedKeys.Contains("Shell:AlwaysOnTop"));
        Assert.Contains("AlwaysOnTop", File.ReadAllText(Path.Combine(_dir, "userconfig.json")));
    }

    [Theory]
    [InlineData("Database:Path")]
    [InlineData("Plugins:EnabledPlugins")]
    [InlineData("Voice:WakeWordModelPath")]
    [InlineData("AI:LocalModelPath")]
    [InlineData("Updates:Channel")]
    public async Task RestrictedRestartRequiredKey_IsRejectedWithoutWritingOrPublishing(string key)
    {
        var bus = new RecordingBus();
        var overlay = Overlay(bus);
        var result = await overlay.SetAsync(key, "replacement");
        Assert.False(result.Succeeded);
        Assert.False(result.RestartRequired);
        Assert.Contains("security-relevant", result.FailureDetail);
        Assert.Empty(bus.Published);
        Assert.False(File.Exists(Path.Combine(_dir, "userconfig.json")));
    }

    [Theory]
    [InlineData("Shell:AlwaysOnTop", "true", false)]
    [InlineData("Shell:StartMinimised", "true", true)]
    [InlineData("AI:PreferredProvider", "gemini", true)]
    [InlineData("AI:Temperature", "0.4", true)]
    [InlineData("AI:MaxTokensPerTurn", "512", true)]
    [InlineData("AI:MaxCostPerTurnUsd", "0.04", true)]
    [InlineData("Logging:LogLevel:Default", "Warning", false)]
    [InlineData("BrowserBridge:Enabled", "true", true)]
    public async Task AllowlistedValuesAreValidatedAndTakeEffectAtTheReportedTime(string key, string value, bool restart)
    {
        var path = Path.Combine(_dir, "userconfig.json");
        var live = UserConfigOverlay.Load(path, _ => { });
        var overlay = new UserConfigOverlay(path, live, new ConfigurationBuilder().Build(),
            new RecordingBus(), NullLogger<UserConfigOverlay>.Instance);
        var result = await overlay.SetAsync(key, value);
        Assert.True(result.Succeeded);
        Assert.Equal(restart, result.RestartRequired);
        Assert.Equal(restart ? null : value, live[key]);
        Assert.Equal(value, UserConfigOverlay.Load(path, _ => { })[key]);
        Assert.Equal(restart, new JarvisConfigurationSnapshot(live).IsRestartRequired(key));
        Assert.False((await overlay.SetAsync(key, "invalid-value")).Succeeded);
        Assert.Equal(value, UserConfigOverlay.Load(path, _ => { })[key]);
    }

    [Theory]
    [InlineData("Testing:HttpApiEnabled")]
    [InlineData("JARVIS:VaultDirectory")]
    [InlineData("Unknown:Setting")]
    [InlineData("AI:Providers:Groq:API-Key")]
    [InlineData("Auth:Nested:RefreshToken")]
    public async Task ProtectedUnknownAndSecretValuesCannotBeLoadedOrWritten(string key)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "userconfig.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, string> { [key] = "synthetic-value" }));
        var warnings = new List<string>();
        Assert.Null(UserConfigOverlay.Load(path, warnings.Add)[key]);
        Assert.NotEmpty(warnings);
        Assert.False((await Overlay().SetAsync(key, "synthetic-value")).Succeeded);
        Assert.All(warnings, warning => Assert.DoesNotContain("synthetic-value", warning));
    }

    [Fact]
    public async Task MalformedOverlayIsReportedAndPreserved()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "userconfig.json");
        const string malformed = "{ invalid JSON";
        await File.WriteAllTextAsync(path, malformed);
        var warnings = new List<string>();
        Assert.Null(UserConfigOverlay.Load(path, warnings.Add)["Shell:AlwaysOnTop"]);
        Assert.Single(warnings);
        Assert.False((await Overlay().SetAsync("Shell:AlwaysOnTop", "false")).Succeeded);
        Assert.Equal(malformed, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ConcurrentWritesPreserveBothSettingsAndLeaveNoTemporaryFiles()
    {
        var overlay = Overlay();
        var results = await Task.WhenAll(
            Task.Run(() => overlay.SetAsync("Shell:AlwaysOnTop", "false")),
            Task.Run(() => overlay.SetAsync("AI:MaxTokensPerTurn", "768")));
        Assert.All(results, result => Assert.True(result.Succeeded));
        var loaded = UserConfigOverlay.Load(Assert.Single(Directory.GetFiles(_dir)), _ => { });
        Assert.Equal("false", loaded["Shell:AlwaysOnTop"]);
        Assert.Equal("768", loaded["AI:MaxTokensPerTurn"]);
    }

    private UserConfigOverlay Overlay(RecordingBus? bus = null)
    {
        var live = UserConfigOverlay.Load(Path.Combine(_dir, "userconfig.json"), _ => { });
        return new UserConfigOverlay(Path.Combine(_dir, "userconfig.json"), live,
            new ConfigurationBuilder().Build(), bus ?? new RecordingBus(), NullLogger<UserConfigOverlay>.Instance);
    }

    private sealed class RecordingBus : IEventBus
    {
        public List<JarvisEventBase> Published { get; } = [];
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase => Published.Add(evt);
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
