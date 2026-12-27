using System.Runtime.CompilerServices;
using JARVIS.AIGateway.Providers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.AIGateway.Tests;

/// <summary>
/// Prompt-content tests for the eye-comfort disambiguation block
/// in CloudAIGateway.ProposePlanAsync's planPrompt.
///
/// The CapturingAdapter records the UserMessage that BuildPrompt
/// derives from the planning context (which carries the plan prompt
/// as its CurrentTurn item), so the disambiguation block's key
/// phrases can be asserted.
/// </summary>
public sealed class PlanPromptEyeComfortTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────

    private sealed class CapturingAdapter : IProviderAdapter
    {
        public string      ProviderId      => "capturing";
        public PrivacyTier MaxPrivacyTier  => PrivacyTier.Internal;
        public decimal     CostPer1KTokens => 0m;

        public string? CapturedUserMessage { get; private set; }

        private readonly string _response;
        public CapturingAdapter(string response) => _response = response;

        public async IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            CapturedUserMessage = request.UserMessage;
            await Task.CompletedTask;
            yield return _response;
        }
    }

    private sealed class TestEventBus : IEventBus
    {
        public void Publish<T>(T evt) where T : JarvisEventBase { }
        public IDisposable Subscribe<T>(Func<T, Task> h) where T : JarvisEventBase
            => new NoOp();
        private sealed class NoOp : IDisposable { public void Dispose() { } }
    }

    private sealed class TestSecretsAdapter : ISecretsAdapter
    {
        public Task<string> GetSecretAsync(string key, string caller, CancellationToken ct = default)
            => Task.FromResult("fake-key");
        public Task SetSecretAsync(string key, string value, string caller, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task DeleteSecretAsync(string key, string caller, CancellationToken ct = default)
            => Task.CompletedTask;
        public bool SecretExists(string key) => true;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static ContextPackage MakeContext(string userText = "make my screen easier on my eyes") =>
        new()
        {
            Items = new[]
            {
                new ContextItem
                {
                    Source = ContextItemSource.CurrentTurn, Sensitivity = PrivacyTier.Internal,
                    Content = userText, AsOf = DateTimeOffset.UtcNow, ProvenanceNote = "test"
                }
            },
            ExclusionSummary = string.Empty, Degraded = false,
            TotalTokensUsed = 0, CorrelationId = CorrelationId.New()
        };

    private static IReadOnlyList<CapabilityMetadataSummary> Caps() => new[]
    {
        new CapabilityMetadataSummary("CAP-SYS-002", "Set Display Brightness", "SYS"),
        new CapabilityMetadataSummary("CAP-SYS-004", "Toggle System Setting", "SYS"),
    };

    private static ActionPlanConstraints Constraints() => new()
    {
        MaxSteps = 3, TimeBudget = TimeSpan.FromSeconds(10), MaxTokens = 500
    };

    private static CloudAIGateway MakeGateway(CapturingAdapter adapter)
    {
        var breaker = new CircuitBreaker("capturing", new TestEventBus());
        var config = new AIGatewayConfig
        {
            PreferredProvider = "capturing", FallbackProviders = Array.Empty<string>(),
            DefaultMaxTokens = 500, Temperature = 0.1,
            GroqModel = "test", GeminiModel = "test", OpenRouterModel = "test"
        };
        return new CloudAIGateway(
            new List<(IProviderAdapter, CircuitBreaker)> { (adapter, breaker) },
            new TestSecretsAdapter(), new TestEventBus(),
            NullLogger<CloudAIGateway>.Instance, config);
    }

    private static string ValidBrightnessPlan =>
        """{"steps":[{"stepIndex":0,"capabilityId":"CAP-SYS-002","arguments":{"delta":-10},"declaredRiskTier":"Low"}]}""";

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task PlanPrompt_ContainsEyeComfortDisambiguationRule()
    {
        var adapter = new CapturingAdapter(ValidBrightnessPlan);
        var gw = MakeGateway(adapter);

        var result = await gw.ProposePlanAsync(MakeContext(), Caps(), Constraints(), null);

        Assert.False(result.Failed, "Should succeed: " + result.FailureReason);
        var msg = adapter.CapturedUserMessage;
        Assert.NotNull(msg);
        Assert.Contains("Eye-comfort requests", msg);
        Assert.Contains("brightness adjustments ONLY", msg);
        Assert.Contains("CAP-SYS-002", msg);
        Assert.Contains("Do NOT add ToggleSystemSetting", msg);
        Assert.Contains("NightLight", msg);
        Assert.Contains("not a valid setting value", msg);
        Assert.Contains("use that value in the CAP-SYS-002 step arguments unchanged", msg);
        Assert.Contains("explicitly name dark mode", msg);
    }

    [Fact]
    public async Task PlanPrompt_PreservesCapabilityListAndSchema()
    {
        var adapter = new CapturingAdapter(ValidBrightnessPlan);
        var gw = MakeGateway(adapter);

        await gw.ProposePlanAsync(MakeContext(), Caps(), Constraints(), null);

        var msg = adapter.CapturedUserMessage;
        Assert.NotNull(msg);
        // Capability list still delivered
        Assert.Contains("CAP-SYS-002: Set Display Brightness", msg);
        Assert.Contains("CAP-SYS-004: Toggle System Setting", msg);
        // JSON schema still present
        Assert.Contains("Return ONLY valid JSON in this schema", msg);
        Assert.Contains("steps", msg);
        // Original user request still delivered alongside
        Assert.Contains("make my screen easier on my eyes", msg);
    }

    [Fact]
    public async Task BrightnessOnlyPlan_ParsesAndProducesSingleStep()
    {
        var adapter = new CapturingAdapter(ValidBrightnessPlan);
        var gw = MakeGateway(adapter);

        var result = await gw.ProposePlanAsync(MakeContext(), Caps(), Constraints(), null);

        Assert.False(result.Failed);
        Assert.NotNull(result.Plan);
        Assert.Single(result.Plan!.Steps);
        Assert.Equal("CAP-SYS-002", result.Plan.Steps[0].CapabilityId.Value);
        var args = Assert.IsAssignableFrom<System.Collections.Generic.IReadOnlyDictionary<string, object>>(result.Plan.Steps[0].Arguments);
        Assert.Equal(-10.0, Convert.ToDouble(args["delta"]));
    }
}
