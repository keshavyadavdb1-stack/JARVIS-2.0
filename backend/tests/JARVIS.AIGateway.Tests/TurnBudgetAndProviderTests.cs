using System.Net;
using System.Runtime.CompilerServices;
using JARVIS.AIGateway.Providers;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.AIGateway.Tests;

public sealed class TurnBudgetAndProviderTests
{
    [Fact]
    public async Task AttemptsShareBudgetAndAnIndependentTurnCanStillRun()
    {
        var adapter = new FixtureAdapter();
        var gateway = MakeGateway(.20m, adapter);
        var budget = new AiTurnBudget();
        using (budget.Enter())
        {
            var first = await Collect(gateway, Request());
            var second = await Collect(gateway, Request() with { Modality = GenerationModality.Summarization });
            Assert.Null(Final(first).Error);
            Assert.Equal(AIGatewayError.BudgetExceeded, Final(second).Error);
            Assert.Single(adapter.Requests);
        }

        using (new AiTurnBudget().Enter())
            Assert.Null(Final(await Collect(gateway, Request())).Error);
        Assert.Equal(2, adapter.Requests.Count);
    }

    [Fact]
    public async Task ReportedUsageReleasesUnusedReservation()
    {
        var adapter = new FixtureAdapter(usage: new ProviderUsage(8, 2, 6, 1, .01m));
        var gateway = MakeGateway(.20m, adapter);
        using var scope = new AiTurnBudget().Enter();

        Assert.Equal(10, Final(await Collect(gateway, Request())).TotalTokensConsumed);
        Assert.Null(Final(await Collect(gateway, Request())).Error);
        Assert.Equal(2, adapter.Requests.Count);
    }

    [Fact]
    public async Task ConcurrentRequestsCannotSpendTheSameReservation()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new FixtureAdapter(release: release.Task);
        var gateway = MakeGateway(.20m, adapter);
        using var scope = new AiTurnBudget().Enter();

        var first = Collect(gateway, Request());
        try
        {
            await adapter.Invoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AIGatewayError.BudgetExceeded, Final(await Collect(gateway, Request())).Error);
            Assert.Single(adapter.Requests);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Null(Final(await first).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedGroqStreamOnlyFallsBackBeforeTextIsPublished(bool publish)
    {
        const string partial = "data: {\"choices\":[{\"delta\":{\"content\":\"discarded\"}}]}\n\n";
        using var groq = new HttpClient(new Transport(partial));
        var fallback = new Transport(
            """{"choices":[{"finish_reason":"stop","message":{"content":"complete"}}],"usage":{"prompt_tokens":24,"completion_tokens":6,"cost":0.0003}}""");
        using var router = new HttpClient(fallback);
        var gateway = MakeGateway(1m, new GroqAdapter(groq), new OpenRouterAdapter(router));

        var result = await Collect(gateway, Request() with { IsInternalTask = !publish, StreamingEnabled = publish });
        if (publish)
        {
            Assert.Equal(AIGatewayError.Unknown, Final(result).Error);
            Assert.Equal("discarded", Text(result));
            Assert.Equal(0, fallback.Attempts);
        }
        else
        {
            Assert.Null(Final(result).Error);
            Assert.Equal("complete", Text(result));
            Assert.True(Final(result).FallbackOccurred);
            Assert.Equal(30, Final(result).TotalTokensConsumed);
            Assert.Equal(1, fallback.Attempts);
        }
    }

    [Fact]
    public async Task InterruptedInternalAttemptConsumesReservationAndCanBlockFallback()
    {
        var primary = new FixtureAdapter("fixture", failAfterText: true);
        var fallback = new FixtureAdapter("other");
        var gateway = MakeGateway(.20m, primary, fallback);
        var fragments = await Collect(gateway, Request());
        Assert.Equal(AIGatewayError.BudgetExceeded, Final(fragments).Error);
        Assert.Empty(Text(fragments));
        Assert.Single(primary.Requests);
        Assert.Empty(fallback.Requests);
    }

    [Fact]
    public async Task FailedStreamWithOnlyWhitespaceMayFallBack()
    {
        var primary = new FixtureAdapter(failAfterText: true, token: "   ");
        var fallback = new FixtureAdapter("other");
        var fragments = await Collect(MakeGateway(1m, primary, fallback),
            Request() with { IsInternalTask = false, StreamingEnabled = true });

        Assert.Null(Final(fragments).Error);
        Assert.Equal("synthetic answer", Text(fragments));
        Assert.Single(fallback.Requests);
    }

    [Fact]
    public async Task GeminiCompactResponseUsesHeaderAndIgnoresThoughtText()
    {
        var transport = new Transport(
            """[{"candidates":[{"content":{"parts":[{"text":"internal","thought":true},{"text":"complete"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":30,"totalTokenCount":45,"thoughtsTokenCount":8,"cachedContentTokenCount":10}}]""");
        using var http = new HttpClient(transport);
        var result = await Collect(MakeGateway(1m, new GeminiAdapter(http)), Request());
        Assert.DoesNotContain("key=", transport.Uri!.Query);
        Assert.True(transport.KeyHeaderPresent);
        Assert.Equal("complete", Text(result));
        Assert.Equal(45, Final(result).TotalTokensConsumed);
    }

    [Fact]
    public async Task ContextDropsDisallowedItemsAndDuplicateFactsBeforeSending()
    {
        var adapter = new FixtureAdapter();
        var request = Request();
        var fact = Item(ContextItemSource.ExplicitPreference, "synthetic preference", PrivacyTier.Sensitive);
        var gateway = MakeGateway(1m, adapter);
        await Collect(gateway, request with
        {
            Context = request.Context with
            {
                Items = [..request.Context.Items, fact, fact with { AsOf = fact.AsOf.AddMinutes(-1) },
                    Item(ContextItemSource.SemanticMemory, "blocked fixture record", PrivacyTier.CloudExcluded),
                    Item(ContextItemSource.RecentTurns, "private fixture record", PrivacyTier.PrivacyCritical)]
            }
        });
        var sent = Assert.Single(adapter.Requests).SystemPrompt;
        Assert.Equal(2, sent.Split("synthetic preference", StringSplitOptions.None).Length);
        Assert.DoesNotContain("blocked fixture record", sent);
        Assert.DoesNotContain("private fixture record", sent);
    }

    private static GenerationRequest Request()
    {
        var id = CorrelationId.New();
        return new()
        {
            Context = new ContextPackage
            {
                Items = [Item(ContextItemSource.CurrentTurn, "Synthetic input", PrivacyTier.Internal)],
                CorrelationId = id, Degraded = false, ExclusionSummary = "", TotalTokensUsed = 4
            },
            CorrelationId = id, PrivacyClassification = PrivacyTier.Internal,
            Modality = GenerationModality.FreeText, Deadline = TimeSpan.FromSeconds(5),
            StreamingEnabled = false, IsInternalTask = true, MaxTokens = 16
        };
    }

    private static ContextItem Item(ContextItemSource source, string content, PrivacyTier tier) =>
        new() { Source = source, Content = content, Sensitivity = tier, AsOf = DateTimeOffset.UtcNow };

    private static async Task<List<GenerationFragment>> Collect(CloudAIGateway gateway, GenerationRequest request)
    {
        var fragments = new List<GenerationFragment>();
        await foreach (var item in gateway.GenerateStreamAsync(request)) fragments.Add(item);
        return fragments;
    }

    private static GenerationResult Final(List<GenerationFragment> fragments) =>
        Assert.Single(fragments, item => item.Kind == GenerationFragmentKind.FinalResult).FinalResult!;
    private static string Text(List<GenerationFragment> fragments) => string.Concat(fragments.Select(f => f.TextChunk));

    private static CloudAIGateway MakeGateway(decimal cap, params IProviderAdapter[] adapters)
    {
        var bus = new Bus();
        return new(adapters.Select(adapter => (adapter, new CircuitBreaker(adapter.ProviderId, bus))).ToArray(),
            new Secrets(), bus, NullLogger<CloudAIGateway>.Instance, new AIGatewayConfig { MaxCostPerTurnUsd = cap });
    }

    private sealed class Transport(string body) : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public Uri? Uri { get; private set; }
        public bool KeyHeaderPresent { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Attempts++;
            Uri = request.RequestUri;
            KeyHeaderPresent = request.Headers.Contains("x-goog-api-key");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class FixtureAdapter(string name = "fixture", ProviderUsage? usage = null, Task? release = null,
        bool failAfterText = false, string token = "synthetic answer") : IProviderAdapter
    {
        public string ProviderId => name;
        public PrivacyTier MaxPrivacyTier => PrivacyTier.Sensitive;
        public decimal CostPer1KTokens => 1m;
        public System.Collections.Concurrent.ConcurrentQueue<ProviderRequest> Requests { get; } = new();
        public TaskCompletionSource Invoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> StreamAsync(ProviderRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Enqueue(request);
            Invoked.TrySetResult();
            if (release is not null) await release.WaitAsync(ct);
            if (usage is not null) request.ReportUsage(usage);
            yield return token;
            if (failAfterText) throw new ProviderException("Fixture connection interrupted.", ProviderErrorKind.NetworkError);
        }
    }

    private sealed class Secrets : ISecretsAdapter
    {
        public Task<string> GetSecretAsync(string key, string caller, CancellationToken ct = default) => Task.FromResult("fixture-key");
        public Task SetSecretAsync(string key, string value, string caller, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSecretAsync(string key, string caller, CancellationToken ct = default) => Task.CompletedTask;
        public bool SecretExists(string key) => true;
    }

    private sealed class Bus : IEventBus
    {
        public void Publish<TEvent>(TEvent item) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new Subscription();
        private sealed class Subscription : IDisposable { public void Dispose() { } }
    }
}
