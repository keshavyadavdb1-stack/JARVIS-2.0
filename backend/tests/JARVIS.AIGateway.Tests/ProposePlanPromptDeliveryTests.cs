using System.Runtime.CompilerServices;
using JARVIS.AIGateway.Providers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.AIGateway.Tests;

/// <summary>
/// Regression tests for the planPrompt delivery bug in CloudAIGateway.ProposePlanAsync().
///
/// ROOT CAUSE: planPrompt was built but never injected into the GenerationRequest context.
/// BuildPrompt() fell back to "Hello" because no CurrentTurn item existed in context.
/// The AI received JarvisSystemPrompt + "Hello" and returned conversational text,
/// failing JSON parsing with "AI returned malformed plan JSON".
///
/// FIX: ProposePlanAsync now replaces the CurrentTurn item with one containing
/// planPrompt (prepended by original user text if present), so BuildPrompt delivers
/// the correct user message to the provider.
///
/// These tests use a CapturingAdapter that records what BuildPrompt extracts
/// without making real network calls.
/// </summary>
public sealed class ProposePlanPromptDeliveryTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────

    private sealed class CapturingAdapter : IProviderAdapter
    {
        public string      ProviderId      => "capturing";
        public PrivacyTier MaxPrivacyTier  => PrivacyTier.Internal;
        public decimal     CostPer1KTokens => 0m;

        public string? CapturedSystemPrompt { get; private set; }
        public string? CapturedUserMessage  { get; private set; }
        public int      CallCount           { get; private set; }

        private readonly string _response;
        public CapturingAdapter(string response) => _response = response;

        public async IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            CallCount++;
            CapturedSystemPrompt = request.SystemPrompt;
            CapturedUserMessage  = request.UserMessage;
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

    private static ContextPackage MakeEmptyContext(string? currentTurnContent = null)
    {
        var items = new List<ContextItem>();
        if (currentTurnContent is not null)
        {
            items.Add(new ContextItem
            {
                Source         = ContextItemSource.CurrentTurn,
                Sensitivity    = PrivacyTier.Sensitive,
                Content        = currentTurnContent,
                AsOf           = DateTimeOffset.UtcNow,
                ProvenanceNote = "user-input"
            });
        }
        return new ContextPackage
        {
            Items            = items,
            ExclusionSummary = string.Empty,
            Degraded         = false,
            TotalTokensUsed  = 0,
            CorrelationId    = CorrelationId.New()
        };
    }

    private static IReadOnlyList<CapabilityMetadataSummary> OneCap() =>
        new[] { new CapabilityMetadataSummary("CAP-SYS-002", "Set Display Brightness", "SYS") };

    private static ActionPlanConstraints DefaultConstraints() => new()
    {
        MaxSteps   = 3,
        TimeBudget = TimeSpan.FromSeconds(10),
        MaxTokens  = 500
    };

    private static CloudAIGateway MakeGateway(CapturingAdapter adapter)
    {
        var breaker  = new CircuitBreaker("capturing", new TestEventBus());
        var config   = new AIGatewayConfig
        {
            PreferredProvider  = "capturing",
            FallbackProviders  = Array.Empty<string>(),
            DefaultMaxTokens   = 500,
            Temperature        = 0.1,
            GroqModel          = "test-model",
            GeminiModel        = "test-model",
            OpenRouterModel    = "test-model"
        };
        var providers = new List<(IProviderAdapter, CircuitBreaker)>
        {
            (adapter, breaker)
        };
        return new CloudAIGateway(
            providers,
            new TestSecretsAdapter(),
            new TestEventBus(),
            NullLogger<CloudAIGateway>.Instance,
            config);
    }

    private static string ValidPlanJson(string capId = "CAP-SYS-002") =>
        $$"""{"steps":[{"stepIndex":0,"capabilityId":"{{capId}}","arguments":{"delta":-10},"declaredRiskTier":"Low"}]}""";

    // ── Tests ─────────────────────────────────────────────────────────────

    // 1. User request text reaches the AI (not "Hello")
    [Fact]
    public async Task ProposePlan_OriginalUserRequest_ReachesAI()
    {
        var adapter = new CapturingAdapter(ValidPlanJson());
        var gw      = MakeGateway(adapter);

        var ctx = MakeEmptyContext("make my screen easier on my eyes");
        await gw.ProposePlanAsync(ctx, OneCap(), DefaultConstraints(), null);

        Assert.Equal(1, adapter.CallCount);
        Assert.NotNull(adapter.CapturedUserMessage);
        Assert.Contains("make my screen easier on my eyes",
            adapter.CapturedUserMessage, StringComparison.OrdinalIgnoreCase);
    }

    // 2. Planning schema/instructions reach the AI
    [Fact]
    public async Task ProposePlan_PlanningInstructions_ReachAI()
    {
        var adapter = new CapturingAdapter(ValidPlanJson());
        var gw      = MakeGateway(adapter);

        var ctx = MakeEmptyContext("make my screen easier on my eyes");
        await gw.ProposePlanAsync(ctx, OneCap(), DefaultConstraints(), null);

        Assert.Contains("CAP-SYS-002", adapter.CapturedUserMessage!);
        Assert.Contains("steps", adapter.CapturedUserMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("capabilityId", adapter.CapturedUserMessage!);
    }

    [Fact]
    public async Task ProposePlan_ReceivesTypedOutputAndLiteralArgumentRules()
    {
        var adapter = new CapturingAdapter(ValidPlanJson());
        var caps = new[]
        {
            new CapabilityMetadataSummary("CAP-SYS-006", "Get Current Time", "SYS")
                { OutputSchema = "{LocalTime12h: string}" }
        };
        await MakeGateway(adapter).ProposePlanAsync(MakeEmptyContext("record the time in a file"),
            caps, DefaultConstraints(), null);

        Assert.Contains("outputs {LocalTime12h: string}", adapter.CapturedUserMessage);
        Assert.Contains("For a text argument, select a string field", adapter.CapturedUserMessage);
        Assert.Contains("does not substitute templates", adapter.CapturedUserMessage);
    }

    // 3. AI must NOT receive "Hello" as the fallback for a plan request
    [Fact]
    public async Task ProposePlan_FallbackHello_NeverSentToAI()
    {
        var adapter = new CapturingAdapter(ValidPlanJson());
        var gw      = MakeGateway(adapter);

        // Context with no CurrentTurn item — the failing scenario before the fix
        var ctx = MakeEmptyContext(null);
        await gw.ProposePlanAsync(ctx, OneCap(), DefaultConstraints(), null);

        Assert.Equal(1, adapter.CallCount);
        Assert.Contains("steps", adapter.CapturedUserMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("capabilityId", adapter.CapturedUserMessage!);
        Assert.False(string.Equals("Hello", adapter.CapturedUserMessage, StringComparison.OrdinalIgnoreCase),
            "UserMessage must not fall back to the default Hello string");
    }

    // 4. Valid structured plan is parsed successfully
    [Fact]
    public async Task ProposePlan_ValidJson_ParsedSuccessfully()
    {
        var adapter = new CapturingAdapter(ValidPlanJson());
        var gw      = MakeGateway(adapter);

        var result = await gw.ProposePlanAsync(
            MakeEmptyContext("make my screen easier on my eyes"),
            OneCap(), DefaultConstraints(), null);

        Assert.False(result.Failed, $"Plan failed: {result.FailureReason}");
        Assert.NotNull(result.Plan);
        Assert.Single(result.Plan!.Steps);
        Assert.Equal("CAP-SYS-002", result.Plan.Steps[0].CapabilityId.Value);
        Assert.Equal(RiskTier.Low, result.Plan.Steps[0].DeclaredRiskTier);
    }

    // 5. Malformed output fails safely — plan is null, nothing is executed
    [Fact]
    public async Task ProposePlan_MalformedJson_FailsSafelyWithNoPlan()
    {
        var adapter = new CapturingAdapter("Sure, I'll make your screen dimmer for you!");
        var gw      = MakeGateway(adapter);

        var result = await gw.ProposePlanAsync(
            MakeEmptyContext("make my screen easier on my eyes"),
            OneCap(), DefaultConstraints(), null);

        Assert.True(result.Failed);
        Assert.Null(result.Plan);
        // The conversational-response guard now fires before the JSON parser,
        // producing a more precise error message. Accept either form.
        Assert.True(
            (result.FailureReason ?? "").Contains("malformed plan JSON", StringComparison.OrdinalIgnoreCase) ||
            (result.FailureReason ?? "").Contains("conversational response", StringComparison.OrdinalIgnoreCase),
            $"Unexpected failure reason: {result.FailureReason}");
    }

    // 6. Original user text and plan instructions are both present when user text exists
    [Fact]
    public async Task ProposePlan_WithUserText_UserTextAndPlanBothPresent()
    {
        var adapter = new CapturingAdapter(ValidPlanJson());
        var gw      = MakeGateway(adapter);

        var ctx = MakeEmptyContext("it's too bright in here");
        await gw.ProposePlanAsync(ctx, OneCap(), DefaultConstraints(), null);

        Assert.Contains("it's too bright", adapter.CapturedUserMessage!,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("capabilityId", adapter.CapturedUserMessage!);
    }

    // 7. Empty JSON object fails safely without executing a plan
    [Fact]
    public async Task ProposePlan_EmptyJsonObject_FailsSafelyOrReturnsEmptySteps()
    {
        var adapter = new CapturingAdapter("{}");
        var gw      = MakeGateway(adapter);

        var result = await gw.ProposePlanAsync(
            MakeEmptyContext("do something"),
            OneCap(), DefaultConstraints(), null);

        // {} has no "steps" — parse throws or returns empty steps; either way nothing executes
        if (!result.Failed)
            Assert.True(result.Plan is null || result.Plan.Steps.Count == 0);
        else
            Assert.Null(result.Plan);
    }
}
