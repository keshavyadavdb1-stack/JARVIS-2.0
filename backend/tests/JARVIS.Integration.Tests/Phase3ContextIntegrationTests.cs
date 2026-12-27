using System.Runtime.CompilerServices;
using JARVIS.AIGateway;
using JARVIS.AIGateway.Providers;
using JARVIS.ContextService;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.EventBus;
using JARVIS.InteractionAndSession;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

/// <summary>
/// Phase 3 RC-7: bounded recent turns reach context-dependent conversational and
/// planning requests (not unrelated ones), deterministic turns are recorded, and the
/// actual provider payload contains the preceding turns only when relevant.
/// </summary>
public sealed class Phase3ContextIntegrationTests
{
    [Theory]
    [InlineData("What did I ask you just now?", true)]
    [InlineData("Abhi maine tumse kya pucha tha?", true)]
    [InlineData("Make your previous answer shorter.", true)]
    [InlineData("Give me an example of that.", true)]
    [InlineData("Now explain it in Hindi.", true)]
    [InlineData("Explain why the sky is blue.", false)]
    [InlineData("What is the capital of France?", false)]
    public async Task ContextAssembler_AttachesTranscriptOnlyToContextDependentTurns(string input, bool expectHistory)
    {
        var history = new RecordingHistory();
        var assembler = new ContextAssembler(new NoMemory(), NullLogger<ContextAssembler>.Instance, history);
        var session = Guid.NewGuid();

        var context = await assembler.AssembleAsync(new ContextAssemblyRequest
        {
            CurrentUserInput = input,
            RequestType = ContextRequestType.Conversational,
            SessionId = session,
            CorrelationId = CorrelationId.New(),
            TargetProviderPrivacyTier = PrivacyTier.Sensitive,
            TokenBudget = 1000
        });

        Assert.Equal(expectHistory, context.Items.Any(i => i.Source == ContextItemSource.RecentTurns));
        Assert.Equal(expectHistory ? session.ToString() : null, history.Session);
    }

    [Theory]
    [InlineData(ContextRequestType.Conversational, PrivacyTier.Sensitive, true)]
    [InlineData(ContextRequestType.ActionPlanning, PrivacyTier.Sensitive, true)]
    [InlineData(ContextRequestType.Conversational, PrivacyTier.Internal, false)]
    public async Task ContextAssembler_UsesBoundedTranscriptForContextualPlanningAndRespectsPrivacy(
        ContextRequestType type, PrivacyTier tier, bool expectHistory)
    {
        var history = new RecordingHistory();
        var assembler = new ContextAssembler(new NoMemory(), NullLogger<ContextAssembler>.Instance, history);

        var context = await assembler.AssembleAsync(new ContextAssemblyRequest
        {
            CurrentUserInput = "Actually, make it 15 minutes from now.",
            RequestType = type,
            SessionId = Guid.NewGuid(),
            CorrelationId = CorrelationId.New(),
            TargetProviderPrivacyTier = tier,
            TokenBudget = 1000
        });

        Assert.Equal(expectHistory, context.Items.Any(i => i.Source == ContextItemSource.RecentTurns));
        if (expectHistory)
        {
            Assert.Equal(4, history.MaxRows);
            Assert.Equal(800, history.MaxChars);
        }
    }

    [Fact]
    public async Task ContextAssembler_IsolatesTranscriptBySession()
    {
        var history = new RecordingHistory();
        var assembler = new ContextAssembler(new NoMemory(), NullLogger<ContextAssembler>.Instance, history);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        foreach (var (session, input) in new[] { (a, "What did I ask you just now?"), (b, "Make your previous answer shorter.") })
        {
            await assembler.AssembleAsync(new ContextAssemblyRequest
            {
                CurrentUserInput = input,
                RequestType = ContextRequestType.Conversational,
                SessionId = session,
                CorrelationId = CorrelationId.New(),
                TargetProviderPrivacyTier = PrivacyTier.Sensitive,
                TokenBudget = 1000
            });
            Assert.Equal(session.ToString(), history.Session);
        }
        Assert.Equal([a.ToString(), b.ToString()], history.RequestedSessions);
    }

    [Fact]
    public async Task TurnLifecycle_RecordsDeterministicTurnInConversationTranscript()
    {
        var session = Guid.NewGuid();
        var memory = new FakeMemory();
        var orchestration = new FakeOrchestrator();
        var classifier = new ScriptedClassifier();
        var history = new CapturingConversationHistory();
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var lifecycle = new TurnLifecycle(orchestration, classifier,
            new SessionManager(bus, NullLogger<SessionManager>.Instance), bus,
            NullLogger<TurnLifecycle>.Instance, memory: null, conversationHistory: history);

        var turn = new TurnInput
        {
            SessionId = session,
            CorrelationId = CorrelationId.New(),
            Text = "open calculator",
            Modality = InputModality.Text,
            SubmittedAt = DateTimeOffset.UtcNow
        };
        await foreach (var _ in lifecycle.ExecuteTurnAsync(turn, TurnIngress.Programmatic)) { }
        await lifecycle.WaitForPendingPersistenceAsync(session, CancellationToken.None);

        Assert.Contains(history.Turns, t => t.Role == "user" && t.Content == "open calculator");
        Assert.Contains(history.Turns, t => t.Role == "assistant" && t.Content == "Done.");
        Assert.Empty(history.OtherSessions);
    }

    [Fact]
    public async Task TurnLifecycle_DoesNotRecordTemporaryOrMemoryGovernanceTurnsInTranscript()
    {
        var session = Guid.NewGuid();
        var orchestration = new FakeOrchestrator();
        var classifier = new ScriptedClassifier();
        var history = new CapturingConversationHistory();
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var lifecycle = new TurnLifecycle(orchestration, classifier,
            new SessionManager(bus, NullLogger<SessionManager>.Instance), bus,
            NullLogger<TurnLifecycle>.Instance, memory: null, conversationHistory: history);

        var turn = new TurnInput
        {
            SessionId = session,
            CorrelationId = CorrelationId.New(),
            Text = "remember for this session that synthetic marker is teal",
            Modality = InputModality.Text,
            SubmittedAt = DateTimeOffset.UtcNow
        };
        await foreach (var _ in lifecycle.ExecuteTurnAsync(turn, TurnIngress.Programmatic)) { }
        await lifecycle.WaitForPendingPersistenceAsync(session, CancellationToken.None);

        Assert.Empty(history.Turns);
    }

    [Fact]
    public async Task ProviderPayload_ContainsPrecedingTurnsForAnswerTransformation_NotUnrelatedRequest()
    {
        var history = new RecordingHistory
        {
            Reply = "[User]: Tell me three advantages of using an SSD.\n" +
                    "[JARVIS]: 1. Speed. 2. Durability. 3. Lower power use."
        };
        var assembler = new ContextAssembler(new NoMemory(), NullLogger<ContextAssembler>.Instance, history);
        var session = Guid.NewGuid();

        var followUp = await assembler.AssembleAsync(new ContextAssemblyRequest
        {
            CurrentUserInput = "Make your previous answer shorter.",
            RequestType = ContextRequestType.Conversational,
            SessionId = session,
            CorrelationId = CorrelationId.New(),
            TargetProviderPrivacyTier = PrivacyTier.Sensitive,
            TokenBudget = 1000
        });

        var adapter = new CapturingAdapter();
        var gateway = MakeGateway(adapter);
        await foreach (var _ in gateway.GenerateStreamAsync(ConversationRequest(followUp))) { }
        var sent = Assert.Single(adapter.Requests);
        Assert.Equal("Make your previous answer shorter.", sent.UserMessage);
        Assert.Contains("[Recent conversation]", sent.SystemPrompt);
        Assert.Contains("Tell me three advantages of using an SSD.", sent.SystemPrompt);
        Assert.Contains("2. Durability.", sent.SystemPrompt);

        var unrelated = await assembler.AssembleAsync(new ContextAssemblyRequest
        {
            CurrentUserInput = "What is the capital of France?",
            RequestType = ContextRequestType.Conversational,
            SessionId = session,
            CorrelationId = CorrelationId.New(),
            TargetProviderPrivacyTier = PrivacyTier.Sensitive,
            TokenBudget = 1000
        });
        Assert.DoesNotContain(unrelated.Items, i => i.Source == ContextItemSource.RecentTurns);
        var adapter2 = new CapturingAdapter();
        var gateway2 = MakeGateway(adapter2);
        await foreach (var _ in gateway2.GenerateStreamAsync(ConversationRequest(unrelated))) { }
        Assert.DoesNotContain("[Recent conversation]", Assert.Single(adapter2.Requests).SystemPrompt);
    }

    private static GenerationRequest ConversationRequest(ContextPackage package)
    {
        var id = CorrelationId.New();
        return new GenerationRequest
        {
            Context = package,
            CorrelationId = id,
            PrivacyClassification = PrivacyTier.Sensitive,
            Modality = GenerationModality.Conversational,
            Deadline = TimeSpan.FromSeconds(5),
            StreamingEnabled = false,
            MaxTokens = 128
        };
    }

    private static CloudAIGateway MakeGateway(CapturingAdapter adapter)
    {
        var bus = new SilentEventBus();
        var config = new AIGatewayConfig
        {
            PreferredProvider = "capturing",
            FallbackProviders = Array.Empty<string>(),
            DefaultMaxTokens = 128,
            Temperature = 0.1,
            GroqModel = "test",
            GeminiModel = "test",
            OpenRouterModel = "test"
        };
        return new CloudAIGateway(
            new List<(IProviderAdapter, CircuitBreaker)> { (adapter, new CircuitBreaker("capturing", bus)) },
            new FakeSecrets(), bus, NullLogger<CloudAIGateway>.Instance, config);
    }

    private sealed class RecordingHistory : IConversationContextBuilder
    {
        public string? Session { get; private set; }
        public int MaxRows { get; private set; }
        public int MaxChars { get; private set; }
        public List<string> RequestedSessions { get; } = [];
        public string Reply { get; set; } = "[JARVIS]: Short sample history.";

        public Task<string> BuildContextAsync(string sessionId, int maxTurns = 10, int maxChars = 2000,
            CancellationToken ct = default)
        {
            Session = sessionId;
            MaxRows = maxTurns;
            MaxChars = maxChars;
            RequestedSessions.Add(sessionId);
            return Task.FromResult(Reply);
        }
    }

    private sealed class NoMemory : IMemoryRetrieve
    {
        public Task<MemoryRetrievalResult> RetrieveAsync(MemoryRetrievalQuery query, CancellationToken ct = default)
            => throw new InvalidOperationException("These requests should never query durable memory.");
    }

    private sealed class CapturingAdapter : IProviderAdapter
    {
        public string ProviderId => "capturing";
        public PrivacyTier MaxPrivacyTier => PrivacyTier.Sensitive;
        public decimal CostPer1KTokens => 0m;
        public List<ProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            await Task.CompletedTask;
            yield return "short answer";
        }
    }

    private sealed class FakeSecrets : ISecretsAdapter
    {
        public Task<string> GetSecretAsync(string key, string caller, CancellationToken ct = default)
            => Task.FromResult("synthetic-key");
        public Task SetSecretAsync(string key, string value, string caller, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task DeleteSecretAsync(string key, string caller, CancellationToken ct = default)
            => Task.CompletedTask;
        public bool SecretExists(string key) => true;
    }

    private sealed class SilentEventBus : IEventBus
    {
        public void Publish<T>(T evt) where T : JarvisEventBase { }
        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : JarvisEventBase => new Noop();
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class FakeMemory : IMemoryWrite
    {
        public Task<MemoryWriteResult> WriteAsync(MemoryWriteRequest request, CancellationToken ct = default) =>
            Task.FromResult(new MemoryWriteResult(false, null));
    }

    private sealed class ScriptedClassifier : IRequestClassifier
    {
        public ClassificationResult Classify(string normalizedText, SessionContextReference? sessionContext = null) =>
            ClassifyAsync(normalizedText, sessionContext).GetAwaiter().GetResult();

        public Task<ClassificationResult> ClassifyAsync(string normalizedText,
            SessionContextReference? sessionContext = null, CancellationToken ct = default) =>
            Task.FromResult(new ClassificationResult
            {
                RequestType = normalizedText.StartsWith("remember for this session", StringComparison.OrdinalIgnoreCase)
                    ? RequestType.Conversational
                    : RequestType.DeterministicCommand,
                CapabilityId = normalizedText.StartsWith("open ", StringComparison.OrdinalIgnoreCase)
                    ? CapabilityId.LaunchApplication
                    : null,
                Confidence = 1,
                CorrelationId = CorrelationId.New()
            });
    }

    private sealed class FakeOrchestrator : IOrchestrateTurn
    {
        public async IAsyncEnumerable<TurnStateUpdate> OrchestrateAsync(ClassifiedRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new TurnStateUpdate
            {
                CorrelationId = request.CorrelationId,
                State = TurnState.Presented,
                Timestamp = DateTimeOffset.UtcNow,
                FinalOutcome = new TurnOutcome
                {
                    Kind = TurnOutcomeKind.Success,
                    CorrelationId = request.CorrelationId,
                    AssistantText = "Done."
                }
            };
        }
    }

    private sealed class CapturingConversationHistory : IConversationHistory
    {
        public List<(string Role, string Content)> Turns { get; } = [];
        public List<string> OtherSessions { get; } = [];

        public Task AddTurnAsync(string sessionId, string role, string content, CancellationToken ct = default)
        {
            Turns.Add((role, content));
            return Task.CompletedTask;
        }

        public Task AddLinkedTurnAsync(string sessionId, string role, string content, Guid memoryRecordId,
            CancellationToken ct = default) => AddTurnAsync(sessionId, role, content, ct);

        public Task<IReadOnlyList<ConversationTurn>> GetRecentAsync(string sessionId, int limit = 10,
            CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ConversationTurn>>([]);

        public Task ClearSessionAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<string> GetSessionSummaryAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult(string.Empty);

        public Task<IReadOnlyList<string>> GetRecentSessionIdsAsync(int limit = 5, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
