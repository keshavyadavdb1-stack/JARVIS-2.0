using System.Text.RegularExpressions;
using System.Threading.Channels;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Phase4CAdapter;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.Understanding;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Phase 5B production result-reasoning seam. Consumes already-executed StepExecutionResults and
/// the shared RequestStructure; produces display text only. It never dispatches capabilities,
/// edits plans, authorizes anything or replays actions.
/// </summary>
internal sealed partial class TurnOrchestrator
{
    private readonly ResultReasoner? _resultReasoner;
    private readonly IDisposable? _resultContextLifetime;

    private sealed record ResultReasoningResult(string DisplayText, bool Satisfied, ResultReasoningOutcome? Outcome);

    private static readonly Phase4CReasoningAdapter ResultReasoningAdapter = new();

    private static readonly Regex ResultFollowUpCue = new(
        @"\b(?:that|this|the|previous|last|earlier|above|first|second)\s+(?:result|answer|response|reply|reading|comparison|measurement)s?\b" +
        @"|\b(?:previous|last)\s+answer\b" +
        @"|\bwhich\s+one\s+is\s+(?:better|higher|lower|more|less)\b" +
        @"|\bwhy\s+did\s+you\s+say\b" +
        @"|\bwhat\s+was\s+the\s+difference\b" +
        @"|\bhow\s+much\s+(?:more|less|higher|lower)\b" +
        @"|\bshorten\b|\bmore\s+concise\b|\bbrief\b" +
        @"|\bexplain\s+that\b|\bexplain\s+the\s+result\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool LooksLikeResultFollowUp(string? text) =>
        !string.IsNullOrWhiteSpace(text) && ResultFollowUpCue.IsMatch(text);

    /// <summary>
    /// Reasoning (or result snapshot capture) is invoked only when the validated request has a
    /// non-executable response requirement or a required information read to ground.
    /// </summary>
    private bool ShouldInvokeResultReasoning(RequestStructure structure) =>
        _resultReasoner is not null &&
        (structure.ResponseRequirements.Any(requirement => !requirement.HandledByCapability && !requirement.Unresolved) ||
         structure.RequiredReads.Any(requirement => !requirement.Unresolved));

    private async Task<ResultReasoningResult> ReasonAboutResultsAsync(
        ClassifiedRequest request,
        RequestStructure structure,
        IReadOnlyList<StepExecutionResult> stepResults,
        CancellationToken ct)
    {
        if (!ShouldInvokeResultReasoning(structure))
            return new ResultReasoningResult(string.Empty, true, null);

        var reasoningRequest = ResultReasoningAdapter.ToReasoningRequest(
            structure,
            stepResults,
            request.SessionId,
            request.CorrelationId,
            request.PlanningBudget,
            requiresFreshMeasurement: FollowUpIntentDetector.RequiresFreshMeasurement(request.OriginalText));
        var outcome = await _resultReasoner!.ReasonAsync(reasoningRequest, ct);
        var satisfied = outcome.Status is ResultReasoningStatus.Completed or ResultReasoningStatus.NoReasoningRequired;
        return new ResultReasoningResult(outcome.DisplayText ?? string.Empty, satisfied, outcome);
    }

    /// <summary>
    /// Follow-up questions about the previous result are answered from the bounded in-memory
    /// session snapshot. A live re-read request is routed back through existing validated
    /// classification/orchestration; the reasoner itself never dispatches anything.
    /// </summary>
    private async Task<bool> TryHandleResultFollowUpAsync(
        ClassifiedRequest request, ChannelWriter<TurnStateUpdate> writer, CancellationToken ct)
    {
        if (_resultReasoner is null || !LooksLikeResultFollowUp(request.OriginalText)) return false;
        if (FollowUpIntentDetector.Detect(request.OriginalText) == FollowUpKind.General) return false;

        var followUp = _resultReasoner.AnswerFollowUp(new FollowUpRequest
        {
            SessionId = request.SessionId,
            CorrelationId = request.CorrelationId,
            UserText = request.OriginalText,
            PlanningBudget = request.PlanningBudget,
        });
        ct.ThrowIfCancellationRequested();

        if (followUp.Status == FollowUpStatus.RequiresLiveRetrieval)
        {
            var liveClassified = await _classifier.ClassifyAsync(
                request.OriginalText,
                new SessionContextReference(request.SessionId, request.CorrelationId)
                {
                    PlanningBudget = request.PlanningBudget
                }, ct);
            if (liveClassified.RequestType == RequestType.DeterministicCommand)
            {
                await RunStateMachineAsync(request with { Classification = ToStep(liveClassified) }, writer, ct);
                return true;
            }
            await writer.WriteAsync(Terminal(request.CorrelationId, TurnState.Clarifying, followUp.DisplayText), ct);
            return true;
        }

        await writer.WriteAsync(Terminal(request.CorrelationId, TurnState.Presented, followUp.DisplayText,
            completion: TurnCompletion.Conversation), ct);
        return true;
    }
}
