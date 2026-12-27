using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;

namespace JARVIS.ResultIntelligence.Reasoning;

public enum FollowUpKind
{
    ExplainResult,
    WhichIsBetter,
    Difference,
    WhyDidYouSayThat,
    ShortenPreviousAnswer,
    CurrentValueRequest,
    General
}

public sealed record FollowUpRequest
{
    public Guid SessionId { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required string UserText { get; init; }
    public FollowUpKind? ExplicitKind { get; init; }
    public bool? ExplicitRequiresFresh { get; init; }
    public TaskPlanningBudget? PlanningBudget { get; init; }
}

public enum FollowUpStatus
{
    AnsweredFromSnapshot,
    MissingContext,
    ExpiredContext,
    RequiresLiveRetrieval,
    Unsupported
}

public sealed record FollowUpOutcome
{
    public required FollowUpKind Kind { get; init; }
    public required FollowUpStatus Status { get; init; }
    public required string DisplayText { get; init; }
    public bool NeedsLiveRetrieval { get; init; }
    public int ProviderCalls { get; init; }
    public IReadOnlyList<ComputedFact> Facts { get; init; } = [];
    public DateTimeOffset? SnapshotCapturedAt { get; init; }
    public bool SnapshotIsStale { get; init; }
    public string? FailureReason { get; init; }
}

/// <summary>Deterministic cue detection for follow-up phrasing. Never executes anything.</summary>
public static class FollowUpIntentDetector
{
    private static readonly System.Text.RegularExpressions.Regex FreshnessCue = new(
        @"\b(right now|currently|current value|current|latest|live|at the moment|still|now)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool RequiresFreshMeasurement(string text) => !string.IsNullOrWhiteSpace(text) && FreshnessCue.IsMatch(text);

    public static FollowUpKind Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return FollowUpKind.General;
        var lowered = text.ToLowerInvariant();
        if (lowered.Contains("shorter") || lowered.Contains("more concise") || lowered.Contains("shorten") || lowered.Contains("brief"))
            return FollowUpKind.ShortenPreviousAnswer;
        if (lowered.Contains("why did you say") || lowered.Contains("why do you say") || lowered.Contains("why did you"))
            return FollowUpKind.WhyDidYouSayThat;
        if (lowered.Contains("difference") || lowered.Contains("how much higher") || lowered.Contains("how much lower") || lowered.Contains("how much more") || lowered.Contains("how much less"))
            return FollowUpKind.Difference;
        if (lowered.Contains("which one is better") || lowered.Contains("which is better") || lowered.Contains("which one is higher") || lowered.Contains("which is higher") || lowered.Contains("which one is lower") || lowered.Contains("which is lower") || lowered.Contains("which one is more") || lowered.Contains("which is more"))
            return FollowUpKind.WhichIsBetter;
        if (lowered.Contains("explain") || lowered.Contains("why"))
            return FollowUpKind.ExplainResult;
        if (RequiresFreshMeasurement(text) && (lowered.Contains("what") || lowered.Contains("check") || lowered.Contains("show") || lowered.Contains("give")))
            return FollowUpKind.CurrentValueRequest;
        return FollowUpKind.General;
    }
}
