using JARVIS.AIGateway;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Host;
using JARVIS.Infrastructure.Configuration;
using JARVIS.Infrastructure.EventBus;
using JARVIS.Infrastructure.Secrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

public sealed class HostConfigurationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("jarvis-startup-test-");
    private readonly string _environmentPrefix = "JARVIS_TEST_" + Guid.NewGuid().ToString("N") + "_";

    [Fact]
    public async Task CapabilityWritesEffectiveLiveValuesAndQueuesRestartSettings()
    {
        var profile = Profile("a");
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var overlay = new UserConfigOverlay(Path.Combine(profile.DataDirectory, HostConfiguration.FileName),
            profile.UserValues, profile.TrustedOverrides, bus, NullLogger<UserConfigOverlay>.Instance);
        var setter = new SetConfigValueHandler(overlay, NullLogger<SetConfigValueHandler>.Instance);
        var getter = new GetConfigValueHandler(new JarvisConfigurationSnapshot(profile.Effective),
            NullLogger<GetConfigValueHandler>.Instance);

        Assert.Equal(CapabilityResultOutcome.Success,
            (await setter.ExecuteAsync(new SetConfigValueArgs { Key = "Shell:AlwaysOnTop", Value = "false" }, default)).Outcome);
        Assert.False(profile.Effective.GetValue<bool>("Shell:AlwaysOnTop"));

        Assert.Equal(CapabilityResultOutcome.Success,
            (await setter.ExecuteAsync(new SetConfigValueArgs { Key = "AI:MaxTokensPerTurn", Value = "512" }, default)).Outcome);
        Assert.Equal(1024, profile.Effective.GetValue<int>("AI:MaxTokensPerTurn"));
        Assert.Equal(512, Profile("a").Effective.GetValue<int>("AI:MaxTokensPerTurn"));
        Assert.Equal(1024, Profile("b").Effective.GetValue<int>("AI:MaxTokensPerTurn"));

        var envKey = _environmentPrefix + "AI__MaxTokensPerTurn";
        try
        {
            Environment.SetEnvironmentVariable(envKey, "768");
            var restarted = Profile("a");
            Assert.Equal(768, restarted.Effective.GetValue<int>("AI:MaxTokensPerTurn"));
            var managed = new UserConfigOverlay(Path.Combine(restarted.DataDirectory, HostConfiguration.FileName),
                restarted.UserValues, restarted.TrustedOverrides, bus, NullLogger<UserConfigOverlay>.Instance);
            Assert.False((await managed.SetAsync("AI:MaxTokensPerTurn", "256")).Succeeded);
        }
        finally { Environment.SetEnvironmentVariable(envKey, null); }

        foreach (var key in new[] { "Secrets:Nested:Api-Key", "Auth:RefreshToken" })
        {
            Assert.Equal(CapabilityResultOutcome.Failure,
                (await getter.ExecuteAsync(new GetConfigValueArgs { Key = key }, default)).Outcome);
            Assert.Equal(CapabilityResultOutcome.Failure,
                (await setter.ExecuteAsync(new SetConfigValueArgs { Key = key, Value = "synthetic" }, default)).Outcome);
        }
        Assert.Equal(CapabilityResultOutcome.Failure,
            (await setter.ExecuteAsync(new SetConfigValueArgs { Key = "Testing:HttpApiEnabled", Value = "true" }, default)).Outcome);
    }

    [Fact]
    public void PrivacyNotice_IsSkippedOnlyForAnExplicitTestingProfile()
    {
        var test = Profile("testing").DataDirectory;
        var other = Profile("other").DataDirectory;
        string[] asked = ["--testing", "--skip-privacy-notice"];

        Assert.True(PrivacyNotice.SkippedForTesting(asked, test, test));
        Assert.False(File.Exists(Path.Combine(test, ".privacy-notice-1")));

        Assert.False(PrivacyNotice.SkippedForTesting(asked, null, other));       // no testing profile
        Assert.False(PrivacyNotice.SkippedForTesting(asked, test, other));       // some other profile's data
        Assert.False(PrivacyNotice.SkippedForTesting(["--testing"], test, test));
        Assert.False(PrivacyNotice.SkippedForTesting(["--skip-privacy-notice"], test, test));

        // The run that skipped it left no acceptance behind.
        Assert.False(PrivacyNotice.Accepted(test, () => false));
    }

    [Fact]
    public async Task PrivacyAndGatewayCredentialsAreProfileSpecific()
    {
        var a = Profile("a");
        var b = Profile("b");
        Assert.True(PrivacyNotice.Accepted(a.DataDirectory, () => true));
        Assert.False(PrivacyNotice.Accepted(b.DataDirectory, () => false));
        Assert.True(PrivacyNotice.Accepted(a.DataDirectory, () => throw new InvalidOperationException()));
        Assert.False(File.Exists(Path.Combine(b.DataDirectory, ".privacy-notice-1")));
        Assert.Equal(Path.Combine(b.DataDirectory, "logs"), b.LogDirectory);
        Assert.Equal(Path.Combine(b.DataDirectory, "vault"), b.VaultDirectory);
        Assert.Equal(Path.Combine(b.DataDirectory, "Plans"), b.Effective["JARVIS:PlanDirectory"]);

        var vaultA = Vault(a);
        var vaultB = Vault(b);
        Assert.False(new ApiKeySetup(vaultA).HasAnyKey());
        await vaultA.SetSecretAsync("AI:GroqApiKey", "synthetic-groq-value", ModuleIdentity.AIGateway);
        Assert.True(new ApiKeySetup(Vault(Profile("a"))).HasAnyKey());
        Assert.False(new ApiKeySetup(vaultB).HasAnyKey());
        await Assert.ThrowsAsync<SecretNotFoundException>(() => vaultB.GetSecretAsync("AI:GroqApiKey", ModuleIdentity.AIGateway));
    }

    private sealed class FixedCheck(ApiKeyCheck answer) : ICheckApiKey
    {
        public string? Provider { get; private set; }
        public Task<ApiKeyCheck> CheckAsync(string providerId, string apiKey, CancellationToken ct = default)
        {
            Provider = providerId;
            return Task.FromResult(answer);
        }
    }

    [Theory]
    [InlineData(ApiKeyCheck.Accepted, "new-synthetic")]
    [InlineData(ApiKeyCheck.NotChecked, "new-synthetic")]   // an outage says nothing about the key
    [InlineData(ApiKeyCheck.Rejected, "old-synthetic")]     // the stored key is left alone
    public async Task SetupSavesAKeyUnlessTheProviderRefusesIt(ApiKeyCheck answer, string stored)
    {
        var vault = Vault(Profile("setup-" + answer));
        await vault.SetSecretAsync("AI:GroqApiKey", "old-synthetic", ModuleIdentity.AIGateway);
        var check = new FixedCheck(answer);
        Assert.Equal(answer, await new ApiKeySetup(vault, check).SaveIfUsableAsync("AI:GroqApiKey", " new-synthetic "));
        Assert.Equal("groq", check.Provider);
        Assert.Equal(stored, await vault.GetSecretAsync("AI:GroqApiKey", ModuleIdentity.AIGateway));
    }

    [Fact]
    public void ModuleUsesTheSameDefaultsAndPreservesConfiguredModels()
    {
        AIGatewayConfig Bind(Dictionary<string, string?> values)
        {
            using var provider = new ServiceCollection()
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build())
                .AddAIGateway().BuildServiceProvider();
            return provider.GetRequiredService<AIGatewayConfig>();
        }

        var expected = new AIGatewayConfig();
        var actual = Bind([]);
        Assert.Equal(expected.GroqModel, actual.GroqModel);
        Assert.Equal(expected.GeminiModel, actual.GeminiModel);
        Assert.Equal(expected.OpenRouterModel, actual.OpenRouterModel);
        Assert.Equal(expected.FallbackProviders, actual.FallbackProviders);
        Assert.Equal(expected.DefaultMaxTokens, actual.DefaultMaxTokens);
        var configured = Bind(new() { ["AI:GroqModel"] = "synthetic-model", ["AI:Temperature"] = "0.4" });
        Assert.Equal("synthetic-model", configured.GroqModel);
        Assert.Equal(0.4, configured.Temperature);
    }

    private HostConfiguration Profile(string name) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["JARVIS:DataDirectory"] = Path.Combine(_root.FullName, name),
        ["Shell:AlwaysOnTop"] = "true",
        ["AI:MaxTokensPerTurn"] = "1024",
        ["Secrets:Nested:Api-Key"] = "synthetic-key",
        ["Auth:RefreshToken"] = "synthetic-token"
    }).Build(), new ConfigurationBuilder().AddEnvironmentVariables(_environmentPrefix).Build());

    private static WindowsSecretsAdapter Vault(HostConfiguration profile) =>
        new(profile.VaultDirectory, new TestLogger(), NullLogger<WindowsSecretsAdapter>.Instance);

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class TestLogger : IJarvisLogger
    {
        public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null) { }
        public void LogUserActivity(string message, CorrelationId correlationId, object? data = null) { }
        public void LogAudit(AuditEntry entry) { }
    }
}
