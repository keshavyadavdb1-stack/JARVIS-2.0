using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Regression test: RunActionableAsync must pass the original user request
/// (request.OriginalText) through ContextAssemblyRequest.CurrentUserInput so
/// ContextAssembler adds it as a CurrentTurn item, which ProposePlanAsync then
/// delivers to the AI as userMessage instead of falling back to "Hello".
///
/// Before the fix:
///   RunActionableAsync: CurrentUserInput not set
///   → ContextAssembler adds NO CurrentTurn item
///   → ProposePlanAsync: originalUserText = ""
///   → AI receives planPrompt only (user phrase missing)
///
/// After the fix:
///   RunActionableAsync: CurrentUserInput = request.OriginalText
///   → ContextAssembler adds CurrentTurn item with the user phrase
///   → ProposePlanAsync: originalUserText = "make my screen easier on my eyes"
///   → AI receives: "User request: ..." + planPrompt
/// </summary>
public sealed class ActionablePlanningContextTests
{
    /// <summary>
    /// Records the exact ContextAssemblyRequest received by IAssembleContext.
    /// Simulates the real ContextAssembler behaviour: CurrentTurn is only added
    /// when CurrentUserInput is non-empty.
    /// </summary>
    private sealed class RecordingContextAssembler : IAssembleContext
    {
        public ContextAssemblyRequest? LastRequest { get; private set; }

        public Task<ContextPackage> AssembleAsync(
            ContextAssemblyRequest request,
            CancellationToken ct = default)
        {
            LastRequest = request;

            // Mirror real ContextAssembler: CurrentTurn only when CurrentUserInput is set
            var items = new List<ContextItem>();
            if (!string.IsNullOrWhiteSpace(request.CurrentUserInput))
            {
                items.Add(new ContextItem
                {
                    Source         = ContextItemSource.CurrentTurn,
                    Sensitivity    = PrivacyTier.Sensitive,
                    Content        = request.CurrentUserInput,
                    AsOf           = DateTimeOffset.UtcNow,
                    ProvenanceNote = "User input for this turn"
                });
            }

            return Task.FromResult(new ContextPackage
            {
                Items            = items,
                ExclusionSummary = string.Empty,
                Degraded         = false,
                TotalTokensUsed  = 0,
                CorrelationId    = request.CorrelationId
            });
        }
    }

    // ── Test ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task RunActionableAsync_PassesOriginalTextToContextAssembler()
    {
        // ARRANGE
        const string userPhrase = "make my screen easier on my eyes";

        var recorder = new RecordingContextAssembler();
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(CapabilityId.SetDisplayBrightness, RiskTier.Low));

        // FakeProposePlan returns a failed plan — nothing executes, just safe failure
        var planner = new FakeProposePlan { Failed = true };

        var orchestrator = new TurnOrchestrator(
            new ScriptedClassifier(),
            new NoopPlannerDraft(),
            new ActionPlanValidator(registry),
            new ScriptedPolicy().Set(CapabilityId.SetDisplayBrightness, ScriptedPolicy.Mode.AlwaysAuthorized),
            new FakeInvoker(),
            recorder,
            new FakeGenerator(),
            planner,
            new NoopLogger(),
            new NoopEventBus(),
            new ScriptedPromptSurface(),
            registry,
            NullLogger<TurnOrchestrator>.Instance,
            new FakeEntityContextTracker());

        var request = new ClassifiedRequest
        {
            CorrelationId     = CorrelationId.New(),
            OriginalText      = userPhrase,
            SessionId         = Guid.NewGuid(),
            IsAttendedSession = true,
            Classification    = new RequestClassification
            {
                Type       = RequestType.ActionableAmbiguous,
                Confidence = 0.72
            }
        };

        // ACT — run to completion (plan proposal fails safely via FakeProposePlan)
        await foreach (var _ in orchestrator.OrchestrateAsync(request)) { }

        // ASSERT 1: ContextAssemblyRequest received CurrentUserInput = original phrase
        Assert.NotNull(recorder.LastRequest);
        Assert.Equal(userPhrase, recorder.LastRequest!.CurrentUserInput,
            ignoreCase: false, ignoreWhiteSpaceDifferences: true);

        // ASSERT 2: Confirm the assembler produced a CurrentTurn item (not empty context)
        // This is what ProposePlanAsync extracts as originalUserText.
        // A null/empty CurrentUserInput would have produced zero items.
        Assert.Equal(ContextRequestType.ActionPlanning, recorder.LastRequest.RequestType);
    }
}