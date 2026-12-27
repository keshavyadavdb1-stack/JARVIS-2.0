using System.Runtime.CompilerServices;
using JARVIS.AIGateway.Providers;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.AIGateway.Tests;

/// <summary>
/// F2: a chat request is bounded by its Deadline. F3: a stream that breaks after partial
/// output is reported as an error, not a complete answer. F5 prerequisite: an outage is
/// reported only in the final result, never as answer text.
/// </summary>
public sealed class ChatStreamIntegrityTests
{
    [Fact]
    public async Task ChatThatStallsAfterFirstToken_EndsAtDeadlineWithTimeout()
    {
        var gateway = MakeGateway(new StallingAdapter("Hello"));
        var started = DateTime.UtcNow;

        var fragments = await CollectAsync(gateway, TimeSpan.FromMilliseconds(500))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        var final = Assert.Single(fragments, f => f.Kind == GenerationFragmentKind.FinalResult).FinalResult!;
        Assert.Equal(AIGatewayError.Timeout, final.Error);
        Assert.Equal("Hello", final.FullText);
    }

    [Fact]
    public async Task CallerCancellation_StillThrows()
    {
        var gateway = MakeGateway(new StallingAdapter("Hello"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in gateway.GenerateStreamAsync(Request(TimeSpan.FromSeconds(30)), cts.Token)) { }
        });
    }

    [Fact]
    public async Task StreamDroppedAfterPartialReply_IsReportedAsError()
    {
        var adapter = new BreakingAdapter("Part one, ");
        var gateway = MakeGateway(adapter);

        var fragments = await CollectAsync(gateway, TimeSpan.FromSeconds(10));

        var final = Assert.Single(fragments, f => f.Kind == GenerationFragmentKind.FinalResult).FinalResult!;
        Assert.NotNull(final.Error);
        Assert.Equal("Part one, ", string.Concat(fragments.Where(f => f.Kind == GenerationFragmentKind.TextChunk).Select(f => f.TextChunk)));
        Assert.Equal(1, adapter.Calls); // not retried: the text was already delivered
    }

    [Fact]
    public async Task AllProvidersDown_OutageTextIsNotStreamedAsAnswer()
    {
        var gateway = MakeGateway(new BreakingAdapter(firstToken: null));

        var fragments = await CollectAsync(gateway, TimeSpan.FromSeconds(30));

        Assert.DoesNotContain(fragments, f => f.Kind == GenerationFragmentKind.TextChunk);
        var final = Assert.Single(fragments, f => f.Kind == GenerationFragmentKind.FinalResult).FinalResult!;
        Assert.Equal(AIGatewayError.AllProvidersUnavailable, final.Error);
    }

    private static async Task<List<GenerationFragment>> CollectAsync(CloudAIGateway gateway, TimeSpan deadline)
    {
        var list = new List<GenerationFragment>();
        await foreach (var f in gateway.GenerateStreamAsync(Request(deadline)))
            list.Add(f);
        return list;
    }

    private static GenerationRequest Request(TimeSpan deadline) => new()
    {
        Context = new ContextPackage
        {
            Items = [new ContextItem
            {
                Source = ContextItemSource.CurrentTurn, Sensitivity = PrivacyTier.Internal,
                Content = "tell me a story", AsOf = DateTimeOffset.UtcNow, ProvenanceNote = "test"
            }],
            ExclusionSummary = string.Empty, Degraded = false, TotalTokensUsed = 0,
            CorrelationId = CorrelationId.New()
        },
        Modality = GenerationModality.Conversational,
        CorrelationId = CorrelationId.New(),
        PrivacyClassification = PrivacyTier.Internal,
        Deadline = deadline,
        StreamingEnabled = true
    };

    private static CloudAIGateway MakeGateway(IProviderAdapter adapter) => new(
        [(adapter, new CircuitBreaker(adapter.ProviderId, new NullBus()))],
        new FakeSecrets(), new NullBus(), NullLogger<CloudAIGateway>.Instance,
        new AIGatewayConfig
        {
            PreferredProvider = adapter.ProviderId, FallbackProviders = [],
            GroqModel = "t", GeminiModel = "t", OpenRouterModel = "t"
        });

    private sealed class StallingAdapter(string token) : IProviderAdapter
    {
        public string ProviderId => "stalling";
        public PrivacyTier MaxPrivacyTier => PrivacyTier.Sensitive;
        public decimal CostPer1KTokens => 0m;

        public async IAsyncEnumerable<string> StreamAsync(ProviderRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return token;
            await Task.Delay(Timeout.Infinite, ct);   // headers arrived, then nothing
        }
    }

    private sealed class BreakingAdapter(string? firstToken) : IProviderAdapter
    {
        public int Calls;
        public string ProviderId => "breaking";
        public PrivacyTier MaxPrivacyTier => PrivacyTier.Sensitive;
        public decimal CostPer1KTokens => 0m;

        public async IAsyncEnumerable<string> StreamAsync(ProviderRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Yield();
            if (firstToken is not null) yield return firstToken;
            throw new HttpRequestException("connection reset");
        }
    }

    private sealed class FakeSecrets : ISecretsAdapter
    {
        public Task<string> GetSecretAsync(string key, string caller, CancellationToken ct = default) => Task.FromResult("k");
        public Task SetSecretAsync(string key, string value, string caller, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSecretAsync(string key, string caller, CancellationToken ct = default) => Task.CompletedTask;
        public bool SecretExists(string key) => true;
    }

    private sealed class NullBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new Nothing();
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }
}
