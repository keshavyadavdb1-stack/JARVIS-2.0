using JARVIS.Contracts.Capabilities;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.MemoryAndKnowledge;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession;

/// <summary>
/// IFC-IS-02 + IFC-IS-03 — ITurnLifecycle + ITurnCancellation
/// Drives the turn state machine via IOrchestrateTurn.
/// Interface Spec §2.2.
///
/// INVARIANT: One turn per session at a time — concurrent turns are rejected with TurnInProgress.
/// INVARIANT: Every turn reaches exactly one terminal state. No turn silently disappears.
/// INVARIANT: Stalled turns (no progress for 30s) are surfaced, never left open indefinitely.
/// INVARIANT: Cancellation token signaled to all active downstream calls within ≤200ms.
/// </summary>
internal sealed class TurnLifecycle : ITurnLifecycle, ITurnCancellation
{
    private readonly IOrchestrateTurn      _orchestrator;
    private readonly IRequestClassifier    _classifier;
    private readonly SessionManager        _sessions;
    private readonly IEventBus             _eventBus;
    private readonly IMemoryWrite?         _memory;              // optional — null if not registered yet
    private readonly IConversationHistory? _conversationHistory; // optional — Phase 4
    private readonly FactExtractor?        _factExtractor;       // optional — for AI-assisted fact extraction
    private readonly IMemoryGovernance?    _governance;          // optional — supersedes replaced facts
    private readonly ILogger<TurnLifecycle> _logger;

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeTurns = new();

    // F33: each session's post-turn persistence (archive + fact extraction) runs in order,
    // and a later turn that reads or changes saved memory waits for it first.
    private readonly ConcurrentDictionary<Guid, Task> _pendingPersistence = new();
    private readonly object _persistenceGate = new();

    /// <summary>Longest a memory turn waits for the previous turn's persistence.</summary>
    internal TimeSpan PersistenceWaitLimit { get; set; } = TimeSpan.FromSeconds(10);


    public TurnLifecycle(
        IOrchestrateTurn orchestrator,
        IRequestClassifier classifier,
        SessionManager sessions,
        IEventBus eventBus,
        ILogger<TurnLifecycle> logger,
        IMemoryWrite? memory = null,
        IConversationHistory? conversationHistory = null,
        FactExtractor? factExtractor = null,
        IMemoryGovernance? governance = null)
    {
        _orchestrator        = orchestrator;
        _classifier          = classifier;
        _sessions            = sessions;
        _eventBus            = eventBus;
        _memory              = memory;
        _conversationHistory = conversationHistory;
        _factExtractor       = factExtractor;
        _governance          = governance;
        _logger              = logger;
    }

    public async IAsyncEnumerable<TurnStateUpdate> ExecuteTurnAsync(
        TurnInput input,
        TurnIngress ingress,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Create per-turn CTS for cancellation (within ≤200ms per spec)
        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Check for concurrent turn in this session. F36: check-and-register must be one atomic
        // step; ContainsKey followed by an assignment let simultaneous submissions both run.
        if (!_activeTurns.TryAdd(input.SessionId, turnCts))
        {
            turnCts.Dispose();
            yield return new TurnStateUpdate
            {
                CorrelationId = input.CorrelationId,
                State         = TurnState.Failed,
                Timestamp     = DateTimeOffset.UtcNow,
                StatusMessage = "TurnInProgress — only one turn per session at a time.",
                FinalOutcome  = new TurnOutcome
                {
                    Kind          = TurnOutcomeKind.Failed,
                    CorrelationId = input.CorrelationId,
                    FailureCause  = "TurnInProgress"
                }
            };
            yield break;
        }

        _sessions.SetActiveTurn(input.SessionId, input.CorrelationId);

        bool archiveTurn = true;
        bool includeInConversation = false;
        bool localCompound = false;
        CapabilityId? turnCapability = null;
        var aiBudget = new AiTurnBudget();
        TurnStateUpdate? last = null;   // hoisted so finally block can access it

        try
        {
            // Classify the input (use async version for AI intent recognition)
            var planningBudget = new TaskPlanningBudget(TimeSpan.FromSeconds(30), maxRequests: 4);
            var sessionRef = new SessionContextReference(input.SessionId, input.CorrelationId)
            {
                PlanningBudget = planningBudget
            };
            JARVIS.Contracts.Interfaces.ClassificationResult classification;
            using (aiBudget.Enter())
                classification = await _classifier.ClassifyAsync(input.Text, sessionRef, turnCts.Token);
            localCompound = classification.IsLocalCompound;

            var memoryClauses = localCompound
                ? JARVIS.Understanding.CompoundCommandParser.TrySplitActionable(input.Text)?.Segments
                : null;
            var managesMemoryInCompound = memoryClauses?.Any(clause =>
                IsMemoryGovernanceCapability(_classifier.Classify(clause, sessionRef).CapabilityId)) == true;

            // Memory-management requests and responses can contain the records being
            // viewed or removed. Avoid creating another copy from the operation.
            var capability = classification.CapabilityId;
            turnCapability = capability;
            archiveTurn = !JARVIS.Understanding.DeterministicCommandMatcher.HasRestrictedMemoryLifetime(input.Text)
                && !managesMemoryInCompound
                && !IsMemoryGovernanceCapability(capability)
                && !(capability == CapabilityId.CreateQuickNote &&
                     classification.ExtractedEntities?.TryGetValue("sessionOnly", out var scope) == true && scope is true);
            // Every archive-eligible turn (commands, planning and conversation) is part of
            // the conversation transcript, not only conversational turns.
            includeInConversation = archiveTurn;

            // A12/AUD-015: attendance comes from the ingress entry point, never from turn data —
            // a TurnInput payload cannot claim a supervised context.
            var isAttended = ingress == TurnIngress.TrustedInteractive;

            var classifiedRequest = new ClassifiedRequest
            {
                PlanningBudget = planningBudget,
                CorrelationId  = input.CorrelationId,
                OriginalText   = input.Text,
                SessionId      = input.SessionId,
                IsAttendedSession = isAttended,
                Classification = new RequestClassification
                {
                    Type              = classification.RequestType,
                    IntentName        = classification.IntentName,
                    CapabilityId      = classification.CapabilityId,
                    Entities          = classification.ExtractedEntities as
                                        IReadOnlyDictionary<string, object>,
                    Confidence        = classification.Confidence,
                    IsAiClassified    = classification.IsAiClassified,
                    DraftPlan         = null  // Filled later if needed
                }
            };

            _eventBus.Publish(new TurnStateChanged
            {
                CorrelationId = input.CorrelationId,
                PriorState    = TurnState.Received.ToString(),
                NewState      = TurnState.Understood.ToString()
            });

            // F33: "forget X" right after "my X is Y" must see the fact the previous turn
            // is still writing in the background, or the fact reappears after the delete.
            if (MayUseSavedMemory(classification.RequestType, capability, localCompound, input.Text))
                await WaitForPendingPersistenceAsync(input.SessionId, turnCts.Token);

            await using (var updates = _orchestrator.OrchestrateAsync(classifiedRequest, turnCts.Token)
                .GetAsyncEnumerator(turnCts.Token))
            {
                while (await aiBudget.RunAsync(updates.MoveNextAsync))
                {
                    last = updates.Current;
                    PublishTurnStateEvent(last);
                    yield return last;
                }
            }

            // Ensure terminal state was reached
            if (last is null || last.FinalOutcome is null && !IsTerminal(last.State))
            {
                yield return new TurnStateUpdate
                {
                    CorrelationId = input.CorrelationId,
                    State         = TurnState.Failed,
                    Timestamp     = DateTimeOffset.UtcNow,
                    StatusMessage = "Turn ended without a terminal state.",
                    FinalOutcome  = new TurnOutcome
                    {
                        Kind = TurnOutcomeKind.Failed,
                        CorrelationId = input.CorrelationId,
                        FailureCause  = "NoTerminalState"
                    }
                };
            }
        }
        finally
        {
            // Remove only this turn's own registration, then dispose it.
            _activeTurns.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(input.SessionId, turnCts));
            _sessions.SetActiveTurn(input.SessionId, null);
            turnCts.Dispose();

            // Persist the user input and assistant response to memory (fire-and-forget)
            // Off the critical path — failure here never blocks the user
            if (archiveTurn && _memory is not null && last?.FinalOutcome is not null)
            {
                _ = EnqueuePersistence(input.SessionId, async () =>
                {
                    using var budgetScope = aiBudget.Enter();
                    try
                    {
                        var userRecord = await _memory.WriteAsync(new MemoryWriteRequest
                        {
                            RecordType                = MemoryRecordType.ConversationArchive,
                            Content                   = $"User: {input.Text}",
                            SensitivityClassification = PrivacyTier.Sensitive,
                            ProvenanceSource          = $"session:{input.SessionId}:user:{input.CorrelationId}",
                            CorrelationId             = input.CorrelationId
                        });

                        if (includeInConversation && _conversationHistory is not null && userRecord.RecordId is Guid userRecordId)
                            await _conversationHistory.AddLinkedTurnAsync(
                                input.SessionId.ToString(), "user", input.Text, userRecordId);

                        if (last.FinalOutcome.AssistantText is { Length: > 0 } response)
                        {
                            var assistantRecord = await _memory.WriteAsync(new MemoryWriteRequest
                            {
                                RecordType                = MemoryRecordType.ConversationArchive,
                                Content                   = $"Assistant: {response}",
                                SensitivityClassification = PrivacyTier.Sensitive,
                                ProvenanceSource          = $"session:{input.SessionId}:assistant:{input.CorrelationId}",
                                CorrelationId             = input.CorrelationId
                            });
                            if (includeInConversation && _conversationHistory is not null && assistantRecord.RecordId is Guid assistantRecordId)
                                await _conversationHistory.AddLinkedTurnAsync(
                                    input.SessionId.ToString(), "assistant", response, assistantRecordId);
                        }

                        // Extract and persist facts from user input.
                        // F33: a quick note IS the saved record; extracting a fact from it too
                        // stored the same thing twice, and two matches block "forget …" (F21).
                        var facts = turnCapability == CapabilityId.CreateQuickNote
                            ? []
                            : _factExtractor is not null && !localCompound
                                ? await _factExtractor.ExtractAsync(input.Text, CancellationToken.None)
                                : FactExtractor.Extract(input.Text); // fallback to static regex-only
                        foreach (var (recordType, content) in facts)
                        {
                            var written = await _memory.WriteAsync(new MemoryWriteRequest
                            {
                                RecordType                = recordType,
                                Content                   = content,
                                SensitivityClassification = PrivacyTier.Sensitive,
                                ProvenanceSource          = $"session:{input.SessionId}:fact:{input.CorrelationId}",
                                CorrelationId             = input.CorrelationId
                            });
                            if (written.Committed && written.RecordId is Guid newFactId)
                                await SupersedeOlderFactsAsync(recordType, content, newFactId);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to persist turn to memory — non-critical");
                    }
                });
            }

            // Record turns to IConversationHistory (fire-and-forget, Phase 4)
            if (archiveTurn && includeInConversation && _memory is null && _conversationHistory is not null && last?.FinalOutcome is not null)
            {
                var sessionIdStr  = input.SessionId.ToString();
                var userText      = input.Text;
                var assistantText = last.FinalOutcome.AssistantText;

                _ = EnqueuePersistence(input.SessionId, async () =>
                {
                    try
                    {
                        await _conversationHistory.AddTurnAsync(sessionIdStr, "user", userText);
                        if (assistantText is { Length: > 0 })
                            await _conversationHistory.AddTurnAsync(sessionIdStr, "assistant", assistantText);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to persist turn to conversation history — non-critical");
                    }
                });
            }
        }
    }

    /// <summary>
    /// Requests that can read, delete, correct or export saved memory: memory capabilities,
    /// and compound or AI-planned requests that may contain one.
    /// </summary>
    private static bool MayUseSavedMemory(RequestType type, CapabilityId? capability, bool localCompound, string input) =>
        localCompound
        // Turns that reference earlier turns wait for the transcript (and saved facts)
        // written by the previous turn's queued persistence before context assembly.
        || JARVIS.Understanding.ConversationContextPolicy.NeedsPriorTurns(input)
        || type is RequestType.Conversational or RequestType.ActionableAmbiguous or RequestType.Ambiguous
        || capability == CapabilityId.RecallMemory
        || capability == CapabilityId.DeleteMemory
        || capability == CapabilityId.CorrectMemory
        || capability == CapabilityId.ExportMemory;

    private static bool IsMemoryGovernanceCapability(CapabilityId? capability) =>
        capability == CapabilityId.RecallMemory || capability == CapabilityId.DeleteMemory ||
        capability == CapabilityId.CorrectMemory || capability == CapabilityId.ExportMemory;

    /// <summary>Runs <paramref name="work"/> after this session's earlier persistence, off the turn's path.</summary>
    internal Task EnqueuePersistence(Guid sessionId, Func<Task> work)
    {
        lock (_persistenceGate)
        {
            var previous = _pendingPersistence.TryGetValue(sessionId, out var pending) ? pending : Task.CompletedTask;
            Task next = null!;
            next = previous.ContinueWith(async _ =>
            {
                try { await work(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Post-turn persistence failed — non-critical"); }
                finally
                {
                    // Drop the entry once nothing newer was queued behind it.
                    lock (_persistenceGate)
                    {
                        _pendingPersistence.TryRemove(new KeyValuePair<Guid, Task>(sessionId, next));
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();
            _pendingPersistence[sessionId] = next;
            return next;
        }
    }

    /// <summary>Waits (bounded) for this session's queued persistence; never fails the turn.</summary>
    internal async Task WaitForPendingPersistenceAsync(Guid sessionId, CancellationToken ct)
    {
        Task? pending;
        lock (_persistenceGate)
            _pendingPersistence.TryGetValue(sessionId, out pending);
        if (pending is null || pending.IsCompleted) return;

        try
        {
            await pending.WaitAsync(PersistenceWaitLimit, ct);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Previous turn's memory writes still running after {Limit}; continuing", PersistenceWaitLimit);
        }
    }

    /// <summary>
    /// F33: a single-valued fact ("User lives in Pune") replaces earlier facts with the same key,
    /// including an identical repeat. Two live versions made recall contradictory and made
    /// "forget where I live" refuse to choose between them (F21).
    /// </summary>
    private async Task SupersedeOlderFactsAsync(MemoryRecordType recordType, string content, Guid newRecordId)
    {
        if (_governance is null || FactExtractor.SupersedeKey(content) is not { } key) return;

        var existing = await _governance.ViewAsync(new MemorySelector { Category = recordType });
        foreach (var record in existing)
        {
            if (record.RecordId == newRecordId ||
                !record.ProvenanceSource.Contains(":fact:", StringComparison.Ordinal) ||
                !record.Content.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                continue;

            var result = await _governance.DeleteAsync(new MemorySelector { RecordId = record.RecordId });
            if (!result.Complete)
                _logger.LogWarning("Could not fully remove superseded fact {RecordId}", record.RecordId);
        }
    }

    public Task RequestCancellationAsync(CorrelationId turnCorrelationId, CancellationSource source)
    {
        // Find the session whose active turn matches this correlation ID
        foreach (var (sessionId, cts) in _activeTurns)
        {
            var state = _sessions.GetSessionState(sessionId);
            if (state?.ActiveTurnCorrelationId == turnCorrelationId)
            {
                _logger.LogInformation(
                    "Cancellation requested for turn {Corr} source={Source}",
                    turnCorrelationId, source);

                _eventBus.Publish(new TurnCancellationRequested
                {
                    CorrelationId = turnCorrelationId,
                    Source        = source.ToString()
                });

                // F36: the turn may have ended and disposed its source since we enumerated it.
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { /* turn already finished — nothing to cancel */ }
                break;
            }
        }
        return Task.CompletedTask;
    }

    private void PublishTurnStateEvent(TurnStateUpdate update)
    {
        _eventBus.Publish(new TurnStateChanged
        {
            CorrelationId = update.CorrelationId,
            PriorState    = "Unknown",   // Prior state is implicit from the sequence
            NewState      = update.State.ToString()
        });
    }

    private static bool IsTerminal(TurnState state) => state is
        TurnState.Presented or TurnState.Denied or TurnState.Failed or
        TurnState.Cancelled or TurnState.Archived or TurnState.PartialSuccess or TurnState.Unsupported or TurnState.Indeterminate;
}



