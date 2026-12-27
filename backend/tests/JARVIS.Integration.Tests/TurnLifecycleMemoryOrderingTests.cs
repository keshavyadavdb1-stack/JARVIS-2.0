using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.EventBus;
using JARVIS.InteractionAndSession;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

/// <summary>
/// F33: post-turn memory persistence (archive + fact extraction) runs in the background. A later
/// memory turn must observe it, a newer single-valued fact replaces the older one, and a quick
/// note is not stored a second time as an extracted fact.
/// </summary>
public sealed class TurnLifecycleMemoryOrderingTests
{
    private readonly Guid _session = Guid.NewGuid();
    private readonly FakeMemory _memory = new();
    private readonly ScriptedClassifier _classifier = new();
    private readonly RecordingOrchestrator _orchestrator;
    private readonly TurnLifecycle _lifecycle;

    public TurnLifecycleMemoryOrderingTests()
    {
        _orchestrator = new RecordingOrchestrator(_memory);
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        _lifecycle = new TurnLifecycle(_orchestrator, _classifier,
            new SessionManager(bus, NullLogger<SessionManager>.Instance), bus,
            NullLogger<TurnLifecycle>.Instance, _memory, conversationHistory: null,
            factExtractor: null, governance: _memory);
    }

    [Fact]
    public async Task DeleteTurn_WaitsForPreviousTurnsFactWrite()
    {
        _memory.HoldFactWrites();
        await RunTurnAsync("my favourite colour is blue", RequestType.Conversational, capability: null);

        _classifier.Script("forget my favourite colour", RequestType.DeterministicCommand, CapabilityId.DeleteMemory);
        var deleteTurn = RunTurnAsync("forget my favourite colour", RequestType.DeterministicCommand, CapabilityId.DeleteMemory);

        await Task.Delay(300);
        Assert.False(deleteTurn.IsCompleted); // still waiting for the fact write

        _memory.ReleaseFactWrites();
        await deleteTurn.WaitAsync(TimeSpan.FromSeconds(30));

        var seen = _orchestrator.FactsVisibleAt["forget my favourite colour"];
        Assert.Contains(seen, f => f.StartsWith("User's favorite colour is blue", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PersonalisedChatTurn_SeesPreviousTurnsFact()
    {
        _memory.HoldFactWrites();
        await RunTurnAsync("my favourite cuisine is thai", RequestType.Conversational, capability: null);

        const string ask = "recommend dinner based on my favourite cuisine";
        var chatTurn = RunTurnAsync(ask, RequestType.Conversational, capability: null);

        await Task.Delay(300);
        Assert.False(chatTurn.IsCompleted); // the context it would assemble is still being written

        _memory.ReleaseFactWrites();
        await chatTurn.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains(_orchestrator.FactsVisibleAt[ask],
            f => f.StartsWith("User's favorite cuisine is thai", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeviceCommand_DoesNotWaitForPersistence()
    {
        _memory.HoldFactWrites();
        await RunTurnAsync("my favourite colour is blue", RequestType.Conversational, capability: null);

        await RunTurnAsync("open notepad", RequestType.DeterministicCommand, CapabilityId.LaunchApplication)
            .WaitAsync(TimeSpan.FromSeconds(30)); // the held write never finishes, so any bound proves no wait

        _memory.ReleaseFactWrites();
    }

    [Fact]
    public async Task NewerSingleValuedFact_ReplacesOlderOne()
    {
        await RunTurnAsync("my favourite colour is blue", RequestType.Conversational, capability: null);
        await RunTurnAsync("my favourite colour is red", RequestType.Conversational, capability: null);
        await DrainAsync();

        var facts = _memory.LiveFacts().Where(f => f.StartsWith("User's favorite colour is", StringComparison.Ordinal)).ToList();
        Assert.Equal(["User's favorite colour is red"], facts);
    }

    [Fact]
    public async Task RepeatedFact_IsStoredOnce()
    {
        await RunTurnAsync("i live in Pune", RequestType.Conversational, capability: null);
        await RunTurnAsync("i live in Pune", RequestType.Conversational, capability: null);
        await DrainAsync();

        Assert.Single(_memory.LiveFacts(), f => f == "User lives in Pune");
    }

    [Fact]
    public async Task MultiValuedFacts_AreKept()
    {
        await RunTurnAsync("i like chess", RequestType.Conversational, capability: null);
        await RunTurnAsync("i like tea", RequestType.Conversational, capability: null);
        await DrainAsync();

        Assert.Contains("User likes chess", _memory.LiveFacts());
        Assert.Contains("User likes tea", _memory.LiveFacts());
    }

    [Fact]
    public async Task QuickNoteTurn_DoesNotAlsoStoreAnExtractedFact()
    {
        await RunTurnAsync("my favourite colour is blue", RequestType.DeterministicCommand, CapabilityId.CreateQuickNote);
        await DrainAsync();

        Assert.DoesNotContain(_memory.LiveFacts(), f => f.StartsWith("User's favorite", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OrdinaryTurnsWriteDistinctArchiveRolesAndTemporaryTurnsWriteNone()
    {
        for (var turn = 0; turn < 14; turn++)
            await RunTurnAsync($"Synthetic conversation turn {turn}", RequestType.Conversational, capability: null);
        await DrainAsync();

        var archives = _memory.Archives();
        Assert.Equal(28, archives.Count);
        Assert.Equal(28, archives.Select(record => record.ProvenanceSource).Distinct().Count());
        Assert.Equal(14, archives.Count(record => record.Content.StartsWith("User: ", StringComparison.Ordinal)));
        Assert.Equal(14, archives.Count(record => record.Content.StartsWith("Assistant: ", StringComparison.Ordinal)));

        await RunTurnAsync("remember for this session that my synthetic marker is teal",
            RequestType.DeterministicCommand, CapabilityId.CreateQuickNote);
        await RunTurnAsync("what is my synthetic marker", RequestType.DeterministicCommand, CapabilityId.RecallMemory);
        await DrainAsync();
        Assert.Equal(28, _memory.Archives().Count);
    }

    private async Task RunTurnAsync(string text, RequestType type, CapabilityId? capability)
    {
        _classifier.Script(text, type, capability);
        var input = new TurnInput
        {
            SessionId = _session,
            CorrelationId = CorrelationId.New(),
            Text = text,
            Modality = InputModality.Text,
            SubmittedAt = DateTimeOffset.UtcNow
        };
        await foreach (var _ in _lifecycle.ExecuteTurnAsync(input, TurnIngress.Programmatic)) { }
    }

    private Task DrainAsync() => _lifecycle.WaitForPendingPersistenceAsync(_session, CancellationToken.None);

    // ── Fakes ──

    private sealed class ScriptedClassifier : IRequestClassifier
    {
        private readonly ConcurrentDictionary<string, (RequestType Type, CapabilityId? Capability)> _script = new();
        public void Script(string text, RequestType type, CapabilityId? capability) => _script[text] = (type, capability);

        public ClassificationResult Classify(string normalizedText, SessionContextReference? sessionContext = null) =>
            ClassifyAsync(normalizedText, sessionContext).GetAwaiter().GetResult();

        public Task<ClassificationResult> ClassifyAsync(string normalizedText, SessionContextReference? sessionContext = null, CancellationToken ct = default)
        {
            var (type, capability) = _script[normalizedText];
            return Task.FromResult(new ClassificationResult
            {
                RequestType = type,
                CapabilityId = capability,
                Confidence = 1,
                CorrelationId = CorrelationId.New()
            });
        }
    }

    private sealed class RecordingOrchestrator(FakeMemory memory) : IOrchestrateTurn
    {
        public ConcurrentDictionary<string, IReadOnlyList<string>> FactsVisibleAt { get; } = new();

        public async IAsyncEnumerable<TurnStateUpdate> OrchestrateAsync(ClassifiedRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            FactsVisibleAt[request.OriginalText] = memory.LiveFacts();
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
                    AssistantText = "OK."
                }
            };
        }
    }

    /// <summary>In-memory store acting as both writer and governance.</summary>
    private sealed class FakeMemory : IMemoryWrite, IMemoryGovernance
    {
        private readonly ConcurrentDictionary<Guid, MemoryRecord> _records = new();
        private volatile TaskCompletionSource _gate = CompletedGate();

        private static TaskCompletionSource CompletedGate()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gate.SetResult();
            return gate;
        }

        public void HoldFactWrites() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseFactWrites() => _gate.TrySetResult();

        public IReadOnlyList<MemoryRecord> Archives() => _records.Values
            .Where(record => record.RecordType == MemoryRecordType.ConversationArchive).ToList();

        public IReadOnlyList<string> LiveFacts() => _records.Values
            .Where(r => r.RecordType != MemoryRecordType.ConversationArchive)
            .OrderBy(r => r.CreatedAt).Select(r => r.Content).ToList();

        public async Task<MemoryWriteResult> WriteAsync(MemoryWriteRequest request, CancellationToken ct = default)
        {
            if (request.RecordType != MemoryRecordType.ConversationArchive)
                await _gate.Task;
            var id = Guid.NewGuid();
            _records[id] = new MemoryRecord
            {
                RecordId = id,
                RecordType = request.RecordType,
                Content = request.Content,
                SensitivityClassification = request.SensitivityClassification,
                ProvenanceSource = request.ProvenanceSource,
                CreatedAt = DateTimeOffset.UtcNow,
                LastConfirmedAt = DateTimeOffset.UtcNow,
                Confidence = 1
            };
            return new MemoryWriteResult(Committed: true) { RecordId = id };
        }

        public Task<IReadOnlyList<MemoryRecord>> ViewAsync(MemorySelector selector, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryRecord>>(_records.Values
                .Where(r => selector.AllRecords || (selector.RecordId is { } id ? r.RecordId == id : r.RecordType == selector.Category))
                .ToList());

        public Task<MemoryGovernanceResult> DeleteAsync(MemorySelector selector, CancellationToken ct = default)
        {
            if (selector.RecordId is { } id) _records.TryRemove(id, out _);
            return Task.FromResult(MemoryGovernanceResult.Success());
        }

        public Task<MemoryGovernanceResult> CorrectAsync(Guid recordId, string correctedContent, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<MemoryExportResult> ExportAsync(MemorySelector selector, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
