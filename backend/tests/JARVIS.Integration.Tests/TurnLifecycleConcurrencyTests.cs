using JARVIS.Contracts.Tasks;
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
/// F36: one turn per session must hold under truly concurrent submissions, and a cancel that
/// races the end of a turn must never throw (the caller discards the task / runs on the UI thread).
/// </summary>
public sealed class TurnLifecycleConcurrencyTests
{
    [Fact]
    public async Task ConcurrentTurnsOnOneSession_OnlyOneRuns()
    {
        for (var round = 0; round < 50; round++)
        {
            var orchestrator = new GatedOrchestrator();
            var (lifecycle, sessions) = Create(orchestrator);
            var session = Guid.NewGuid();
            using var start = new Barrier(16);

            var rejected = 0;
            // Each waits at the barrier on its own thread. On pool threads, a PC with few cores
            // needs seconds to provide 16, and tests running alongside get none meanwhile.
            var turns = Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(async () =>
            {
                start.SignalAndWait();
                var outcomes = new List<TurnOutcome>();
                await foreach (var update in lifecycle.ExecuteTurnAsync(Input(session), TurnIngress.Programmatic))
                    if (update.FinalOutcome is { } outcome) outcomes.Add(outcome);
                if (outcomes.Any(o => o.FailureCause == "TurnInProgress")) Interlocked.Increment(ref rejected);
                return outcomes;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToList();

            // Hold the admitted turn until every other submission has been answered: releasing
            // after a fixed delay let a descheduled thread start legitimately AFTER the first
            // turn ended, which is not a concurrency violation (flaky under load).
            await orchestrator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var waitUntil = DateTime.UtcNow.AddSeconds(30);
            while (Volatile.Read(ref rejected) < 15 && DateTime.UtcNow < waitUntil)
                await Task.Delay(10);
            orchestrator.Release();
            var results = (await Task.WhenAll(turns)).SelectMany(o => o).ToList();

            Assert.Equal(1, orchestrator.EnteredCount);
            Assert.Equal(15, results.Count(o => o.FailureCause == "TurnInProgress"));
        }
    }

    [Fact]
    public async Task CancelRacingTurnEnd_NeverThrows()
    {
        var orchestrator = new GatedOrchestrator(immediate: true);
        var (lifecycle, sessions) = Create(orchestrator);
        var failures = 0;
        var deadline = DateTime.UtcNow.AddSeconds(2);

        while (DateTime.UtcNow < deadline)
        {
            var session = Guid.NewGuid();
            var input = Input(session);
            var turn = Task.Run(async () => { await foreach (var _ in lifecycle.ExecuteTurnAsync(input, TurnIngress.Programmatic)) { } });
            var cancel = Task.Run(async () =>
            {
                for (var i = 0; i < 20; i++)
                {
                    try { await lifecycle.RequestCancellationAsync(input.CorrelationId, CancellationSource.UserExplicit); }
                    catch (ObjectDisposedException) { Interlocked.Increment(ref failures); }
                }
            });
            await Task.WhenAll(turn, cancel);
        }

        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task AiBudgetSpansClassificationAndIteratorResumptionWithoutLeaking()
    {
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var sessions = new SessionManager(bus, NullLogger<SessionManager>.Instance);
        AiTurnBudget? classificationBudget = null;
        var stages = new List<AiTurnBudget?>();
        var lifecycle = new TurnLifecycle(new GatedOrchestrator(immediate: true, stages.Add),
            new FixedClassifier(budget => classificationBudget = budget), sessions, bus,
            NullLogger<TurnLifecycle>.Instance);

        await foreach (var _ in lifecycle.ExecuteTurnAsync(Input(Guid.NewGuid()), TurnIngress.Programmatic))
            Assert.Null(AiTurnBudget.Current);

        Assert.NotNull(classificationBudget);
        Assert.Equal(2, stages.Count);
        Assert.All(stages, stage => Assert.Same(classificationBudget, stage));

        var firstBudget = classificationBudget;
        await foreach (var _ in lifecycle.ExecuteTurnAsync(Input(Guid.NewGuid()), TurnIngress.Programmatic))
            Assert.Null(AiTurnBudget.Current);
        Assert.NotSame(firstBudget, classificationBudget);
    }

    private static (TurnLifecycle, SessionManager) Create(IOrchestrateTurn orchestrator)
    {
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var sessions = new SessionManager(bus, NullLogger<SessionManager>.Instance);
        return (new TurnLifecycle(orchestrator, new FixedClassifier(), sessions, bus,
            NullLogger<TurnLifecycle>.Instance), sessions);
    }

    private static TurnInput Input(Guid session) => new()
    {
        SessionId = session,
        CorrelationId = CorrelationId.New(),
        Text = "open notepad",
        Modality = InputModality.Text,
        SubmittedAt = DateTimeOffset.UtcNow
    };

    private sealed class FixedClassifier(Action<AiTurnBudget?>? observe = null) : IRequestClassifier
    {
        public ClassificationResult Classify(string text, SessionContextReference? context = null) => Result();
        public Task<ClassificationResult> ClassifyAsync(string text, SessionContextReference? context = null, CancellationToken ct = default) =>
            Observe();
        private Task<ClassificationResult> Observe()
        {
            observe?.Invoke(AiTurnBudget.Current);
            return Task.FromResult(Result());
        }
        private static ClassificationResult Result() => new()
        {
            RequestType = RequestType.DeterministicCommand,
            CapabilityId = CapabilityId.LaunchApplication,
            Confidence = 1,
            CorrelationId = CorrelationId.New()
        };
    }

    private sealed class GatedOrchestrator(bool immediate = false, Action<AiTurnBudget?>? observe = null) : IOrchestrateTurn
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EnteredCount => Volatile.Read(ref _entered);
        public void Release() => _release.TrySetResult();

        public async IAsyncEnumerable<TurnStateUpdate> OrchestrateAsync(ClassifiedRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (observe is not null)
            {
                observe(AiTurnBudget.Current);
                yield return new TurnStateUpdate
                {
                    CorrelationId = request.CorrelationId, State = TurnState.ContextGathering, Timestamp = DateTimeOffset.UtcNow
                };
                observe(AiTurnBudget.Current);
            }
            Interlocked.Increment(ref _entered);
            Entered.TrySetResult();
            if (!immediate) await _release.Task;
            else await Task.Yield();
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
}
