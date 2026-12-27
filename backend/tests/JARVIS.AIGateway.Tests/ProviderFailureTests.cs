using System.Net;
using JARVIS.AIGateway.Providers;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway.Tests;

/// <summary>Each provider's reason reaches the reply, and no key or provider text does. HTTP is mocked.</summary>
public sealed class ProviderFailureTests
{
    private const string Key = "fixture-key-value";

    [Theory]
    [InlineData(401, "{\"error\":{\"code\":\"invalid_api_key\"}}", AIProviderFailureKind.CredentialsRejected)]
    [InlineData(403, "{\"error\":{\"status\":\"PERMISSION_DENIED\"}}", AIProviderFailureKind.CredentialsRejected)]
    [InlineData(403, "Access from this network is blocked", AIProviderFailureKind.RequestRejected)]
    [InlineData(400, "{\"error\":{\"message\":\"API key not valid. Please pass a valid API key.\"}}", AIProviderFailureKind.CredentialsRejected)]
    [InlineData(400, "{\"error\":{\"message\":\"malformed\"}}", AIProviderFailureKind.RequestRejected)]
    [InlineData(402, "Insufficient credits", AIProviderFailureKind.QuotaExhausted)]
    [InlineData(429, "{\"error\":{\"code\":\"insufficient_quota\"}}", AIProviderFailureKind.QuotaExhausted)]
    [InlineData(404, "The model `x` does not exist", AIProviderFailureKind.ModelUnavailable)]
    [InlineData(400, "The model `x` has been decommissioned", AIProviderFailureKind.ModelUnavailable)]
    [InlineData(503, "overloaded", AIProviderFailureKind.ServiceUnavailable)]
    public async Task HttpErrorsKeepTheirMeaning(int status, string body, AIProviderFailureKind expected)
    {
        foreach (var make in new Func<HttpClient, IProviderAdapter>[] { h => new GroqAdapter(h), h => new GeminiAdapter(h), h => new OpenRouterAdapter(h) })
        {
            var transport = new Transport(_ => Reply(status, body));
            var adapter = make(new HttpClient(transport));
            var result = await Final(Gateway(new Secrets(Key), adapter));
            Assert.Equal(AIGatewayError.AllProvidersUnavailable, result.Error);
            Assert.Equal(new AIProviderFailure(adapter.ProviderId, expected), Assert.Single(result.ProviderFailures));
            Assert.Equal(1, transport.Attempts);
            Assert.DoesNotContain(Key, result.FailureMessage);
        }
    }

    [Fact]
    public async Task ALongRateLimitIsReportedAsARateLimit()
    {
        var result = await Final(Gateway(new Secrets(Key), new GroqAdapter(new HttpClient(new Transport(_ =>
            Reply(429, "Rate limit reached for tokens per minute (TPM). Please try again in 59s."))))));
        Assert.Equal(AIProviderFailureKind.RateLimited, Assert.Single(result.ProviderFailures).Kind);
        Assert.Contains("limiting requests", result.FailureMessage);
    }

    [Fact]
    public async Task NetworkTimeoutAndIncompleteRepliesAreDifferent()
    {
        async Task<AIProviderFailureKind> Kind(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
            Assert.Single((await Final(Gateway(new Secrets(Key), new OpenRouterAdapter(new HttpClient(new Transport(answer)))), 1)).ProviderFailures).Kind;

        Assert.Equal(AIProviderFailureKind.Unreachable, await Kind(_ => throw new HttpRequestException("no route")));
        Assert.Equal(AIProviderFailureKind.TimedOut, await Kind(_ => throw new TaskCanceledException("client timeout")));
        Assert.Equal(AIProviderFailureKind.IncompleteResponse, await Kind(_ => Reply(200, "{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"half\"}}]}")));
    }

    [Fact]
    public async Task ASuccessfulFallbackIsNotAFailure()
    {
        var result = await Final(Gateway(new Secrets(Key),
            new GroqAdapter(new HttpClient(new Transport(_ => Reply(401, "")))),
            new OpenRouterAdapter(new HttpClient(new Transport(_ => Reply(200, "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"complete\"}}]}"))))));
        Assert.Null(result.Error);
        Assert.Null(result.FailureMessage);
        Assert.Empty(result.ProviderFailures);
        Assert.True(result.FallbackOccurred);
        Assert.Equal("complete", result.FullText);
    }

    [Fact]
    public async Task MissingKeysSayThatNothingIsSetUpOnlyWhenNothingIs()
    {
        var adapter = new GroqAdapter(new HttpClient(new Transport(_ => Reply(401, ""))));
        var none = await Final(Gateway(new Secrets(null), adapter, new GeminiAdapter(new HttpClient())));
        Assert.Equal("No AI provider is set up. Add an API key in JARVIS setup. Direct commands still work.", none.FailureMessage);

        var one = await Final(Gateway(new Secrets(Key, "AI:GroqApiKey"), adapter, new GeminiAdapter(new HttpClient())));
        Assert.Equal([AIProviderFailureKind.CredentialsRejected, AIProviderFailureKind.NotConfigured], one.ProviderFailures.Select(f => f.Kind));
        Assert.Equal("Groq rejected the configured credentials. Update the API key in JARVIS setup. Direct commands still work.", one.FailureMessage);
    }

    [Fact]
    public async Task ASkippedProviderKeepsItsReasonAndANewKeyRecovers()
    {
        var status = 401;
        var transport = new Transport(_ => status == 200
            ? Reply(200, "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"ok\"}}]}") : Reply(status, ""));
        var bus = new Bus();
        var adapter = new OpenRouterAdapter(new HttpClient(transport));
        var breaker = new CircuitBreaker(adapter.ProviderId, bus, failureThreshold: 2, cooldown: TimeSpan.FromMilliseconds(300));
        var gateway = new CloudAIGateway([(adapter, breaker)], new Secrets(Key), bus, new CapturedLog(), new AIGatewayConfig());

        for (var i = 0; i < 4; i++)
            Assert.Equal(AIProviderFailureKind.CredentialsRejected, Assert.Single((await Final(gateway)).ProviderFailures).Kind);
        Assert.Equal(2, transport.Attempts); // the open circuit still explains itself

        status = 200;
        await Task.Delay(400);
        Assert.Null((await Final(gateway)).Error);
    }

    [Fact]
    public void SeveralReasonsAreAllNamedAndBudgetIsItsOwn()
    {
        var text = AIProviderFailure.Describe(AIGatewayError.AllProvidersUnavailable,
            [new("groq", AIProviderFailureKind.CredentialsRejected), new("gemini", AIProviderFailureKind.Unreachable), new("openrouter", AIProviderFailureKind.Unreachable)]);
        Assert.Contains("Groq rejected", text);
        Assert.Contains("couldn't reach Gemini or OpenRouter", text);
        Assert.Equal(JARVIS.Contracts.Tasks.AiTurnBudget.ExhaustedMessage, AIProviderFailure.Describe(AIGatewayError.BudgetExceeded, []));
        Assert.Contains("took too long", AIProviderFailure.Describe(AIGatewayError.Timeout, []));
    }

    [Fact]
    public async Task PlanningReportsTheProviderReason()
    {
        var result = await Gateway(new Secrets(Key), new GroqAdapter(new HttpClient(new Transport(_ => Reply(401, "")))))
            .ProposePlanAsync(Request().Context, [], new ActionPlanConstraints { MaxSteps = 3, TimeBudget = TimeSpan.FromSeconds(5), MaxTokens = 64 }, null);
        Assert.True(result.Failed);
        Assert.True(result.ProviderUnavailable);
        Assert.StartsWith("Groq rejected the configured credentials.", result.FailureReason);
    }

    // ── Checking a key ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("groq", "https://api.groq.com/openai/v1/models")]
    [InlineData("gemini", "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1")]
    [InlineData("openrouter", "https://openrouter.ai/api/v1/key")]
    public async Task KeyChecksAreFreeReadsThatTellARefusalFromAnOutage(string provider, string url)
    {
        async Task<(ApiKeyCheck Check, Transport Sent)> Check(Func<HttpRequestMessage, HttpResponseMessage> answer, string key = Key)
        {
            var transport = new Transport(answer);
            var http = new HttpClient(transport);
            var checker = new ApiKeyChecker(id => id switch { "groq" => new GroqAdapter(http), "gemini" => new GeminiAdapter(http), _ => new OpenRouterAdapter(http) });
            return (await checker.CheckAsync(provider, key), transport);
        }

        var (accepted, sent) = await Check(_ => Reply(200, "{}"));
        Assert.Equal(ApiKeyCheck.Accepted, accepted);
        Assert.Equal((HttpMethod.Get, url, (string?)null), (sent.Method, sent.Url, sent.Body));
        Assert.DoesNotContain(Key, sent.Url);

        Assert.Equal(ApiKeyCheck.Rejected, (await Check(_ => Reply(401, ""))).Check);
        Assert.Equal(ApiKeyCheck.Rejected, (await Check(_ => Reply(400, "API_KEY_INVALID"))).Check);
        Assert.Equal(ApiKeyCheck.NotChecked, (await Check(_ => Reply(403, "blocked network"))).Check);
        Assert.Equal(ApiKeyCheck.NotChecked, (await Check(_ => Reply(429, "rate limit"))).Check);
        Assert.Equal(ApiKeyCheck.NotChecked, (await Check(_ => Reply(503, ""))).Check);
        Assert.Equal(ApiKeyCheck.NotChecked, (await Check(_ => throw new HttpRequestException("offline"))).Check);
        Assert.Equal(ApiKeyCheck.NotChecked, (await Check(_ => throw new TaskCanceledException("slow"))).Check);

        var (pasted, unsent) = await Check(_ => Reply(200, "{}"), "two words\nand a line");
        Assert.Equal((ApiKeyCheck.Rejected, 0), (pasted, unsent.Attempts));
    }

    [Fact]
    public async Task KeysNeverReachTheLog()
    {
        var log = new CapturedLog();
        var bus = new Bus();
        var adapter = new GroqAdapter(new HttpClient(new Transport(_ => Reply(401, $"Incorrect API key provided: {Key}"))));
        var gateway = new CloudAIGateway([(adapter, new CircuitBreaker("groq", bus))], new Secrets(Key), bus, log, new AIGatewayConfig());
        var result = await Final(gateway);
        Assert.DoesNotContain(Key, result.FailureMessage + result.FullText + string.Join('\n', log.Lines));
        Assert.NotEmpty(log.Lines);
    }

    private static HttpResponseMessage Reply(int status, string body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body) };

    private static CloudAIGateway Gateway(Secrets secrets, params IProviderAdapter[] adapters)
    {
        var bus = new Bus();
        return new(adapters.Select(a => (a, new CircuitBreaker(a.ProviderId, bus))).ToArray(), secrets, bus, new CapturedLog(), new AIGatewayConfig());
    }

    private static GenerationRequest Request(int seconds = 5)
    {
        var id = CorrelationId.New();
        return new()
        {
            Context = new ContextPackage
            {
                Items = [new() { Source = ContextItemSource.CurrentTurn, Content = "Synthetic input", Sensitivity = PrivacyTier.Internal, AsOf = DateTimeOffset.UtcNow }],
                CorrelationId = id, Degraded = false, ExclusionSummary = "", TotalTokensUsed = 4
            },
            CorrelationId = id, PrivacyClassification = PrivacyTier.Internal, Modality = GenerationModality.FreeText,
            Deadline = TimeSpan.FromSeconds(seconds), StreamingEnabled = false, IsInternalTask = true, MaxTokens = 16
        };
    }

    private static async Task<GenerationResult> Final(CloudAIGateway gateway, int seconds = 5)
    {
        GenerationResult? result = null;
        await foreach (var fragment in gateway.GenerateStreamAsync(Request(seconds))) result = fragment.FinalResult ?? result;
        return result!;
    }

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Url { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Attempts++;
            (Method, Url) = (request.Method, request.RequestUri!.ToString());
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return answer(request);
        }
    }

    private sealed class Secrets(string? value, string? only = null) : ISecretsAdapter
    {
        public Task<string> GetSecretAsync(string key, string caller, CancellationToken ct = default) =>
            value is not null && (only is null || only == key) ? Task.FromResult(value) : throw new KeyNotFoundException(key);
        public Task SetSecretAsync(string key, string v, string caller, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSecretAsync(string key, string caller, CancellationToken ct = default) => Task.CompletedTask;
        public bool SecretExists(string key) => value is not null;
    }

    private sealed class CapturedLog : ILogger<CloudAIGateway>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            Lines.Enqueue(format(state, error) + error);
    }

    private sealed class Bus : IEventBus
    {
        public void Publish<TEvent>(TEvent item) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new Subscription();
        private sealed class Subscription : IDisposable { public void Dispose() { } }
    }
}
