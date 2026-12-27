using System.Text;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;

namespace JARVIS.Contracts.Common;

/// <summary>
/// A pure text-only split of a compound command into sequential segments.
/// Produced by <c>CompoundCommandParser.TrySplit</c>; classification of each
/// segment happens just-in-time in the orchestrator (so entity tracking from
/// segment N is visible to segment N+1's pronoun resolution). No classification
/// is performed here.
/// </summary>
public sealed record CompoundSplit
{
    /// <summary>Sequential text segments (2-5 per ADR-041), unclassified.</summary>
    public required IReadOnlyList<string> Segments { get; init; }

    /// <summary>Type of coordination detected ("and", "then", "also", "after that", etc.)</summary>
    public required string CoordinationType { get; init; }
    public StepFailurePolicy FailurePolicy { get; init; } = StepFailurePolicy.ContinueOnFailure;
    public int? FailurePolicyStep { get; init; }
}

/// <summary>Per-segment execution outcome for compound command reporting.</summary>
public enum SegmentStatus
{
    Executed,
    Skipped,
    Failed,
    Denied,
    Unsupported,
    ClarificationRequired
}

/// <summary>Outcome of a single compound command segment, for per-segment reporting.</summary>
public sealed record SegmentOutcome
{
    /// <summary>Zero-based segment index.</summary>
    public required int Index { get; init; }

    /// <summary>Intent name of the segment (null when the segment could not be understood).</summary>
    public string? IntentName { get; init; }

    /// <summary>The capability actually executed for this segment, when known.</summary>
    public CapabilityId? CapabilityId { get; init; }

    /// <summary>Terminal status of this segment.</summary>
    public required SegmentStatus Status { get; init; }

    /// <summary>Human-readable per-segment message.</summary>
    public required string Message { get; init; }
}

/// <summary>
/// Represents a compound command decomposed into sequential capability invocations.
/// Per ADR-041: Compound Command Sequential Execution.
/// </summary>
public sealed record CompoundCommand
{
    /// <summary>Sequential steps to execute. Minimum 2, maximum 5 per ADR-041.</summary>
    public required IReadOnlyList<RequestClassification> Steps { get; init; }
    
    /// <summary>Maximum total execution time. Hard caps: 2-step=5s, 3-step=8s, 5-step=15s.</summary>
    public required TimeSpan MaxTimeout { get; init; }
    
    /// <summary>Type of coordination detected ("and", "then", "followed by", etc.)</summary>
    public required string CoordinationType { get; init; }
    
    /// <summary>Original user input before decomposition (for audit trail).</summary>
    public required string OriginalInput { get; init; }
    
    /// <summary>Validates compound command structure per ADR-041 constraints.</summary>
    public bool IsValid() =>
        Steps.Count >= 2 &&
        Steps.Count <= 5 &&
        Steps.All(s => s != null) &&
        MaxTimeout > TimeSpan.Zero &&
        MaxTimeout <= TimeSpan.FromSeconds(15);
}

/// <summary>
/// Result of sequential compound command execution.
/// Per ADR-041: Tracks per-step outcomes and partial success.
/// </summary>
public sealed record SequentialExecutionResult
{
    /// <summary>Number of steps successfully completed (0 to Steps.Count).</summary>
    public required int CompletedSteps { get; init; }
    
    /// <summary>Index of step that failed (null if all succeeded or timeout before any failure).</summary>
    public int? FailedAtStep { get; init; }
    
    /// <summary>True if at least one step succeeded but not all (partial execution).</summary>
    public bool PartialSuccess => CompletedSteps > 0 && (FailedAtStep.HasValue || CompletedSteps < TotalSteps);
    
    /// <summary>Total number of steps in the compound command.</summary>
    public required int TotalSteps { get; init; }
    
    /// <summary>Individual result for each attempted step (may be shorter than TotalSteps if failed early).</summary>
    public required IReadOnlyList<CapabilityResult> IndividualResults { get; init; }

    /// <summary>
    /// Per-segment outcome for every segment (one entry per segment, in order).
    /// Used for per-segment reporting — failures do not cascade, so later
    /// segments appear here even when an earlier segment failed/was denied.
    /// </summary>
    public required IReadOnlyList<SegmentOutcome> SegmentOutcomes { get; init; }

    /// <summary>Reason for stopping execution (Success, PartialSuccess, AllFailed, Timeout, PermissionDenied).</summary>
    public required string TerminationReason { get; init; }

    /// <summary>Total elapsed time for all attempted steps.</summary>
    public required TimeSpan TotalElapsed { get; init; }

    /// <summary>
    /// Human-readable summary of what was accomplished.
    /// Enumerates each segment's outcome, then appends an overall line, e.g.
    /// "1. LaunchApplication: Application launched.\n2. NavigateBrowser: Opened google.com.\nCompleted all 2 steps successfully"
    /// </summary>
    public string GetSummary()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < SegmentOutcomes.Count; i++)
        {
            var outcome = SegmentOutcomes[i];
            var label = string.IsNullOrEmpty(outcome.IntentName) ? "step" : outcome.IntentName;
            sb.AppendLine($"{i + 1}. {label}: {outcome.Message}");
        }
        
        // Effective success = executed steps + intentional negations (user intent satisfied)
        var effectiveSuccessCount = SegmentOutcomes.Count(o => 
            o.Status == SegmentStatus.Executed || 
            (o.Status == SegmentStatus.Skipped && o.IntentName == "NegatedCommand"));
        
        sb.Append(effectiveSuccessCount == TotalSteps
            ? $"Completed all {TotalSteps} steps successfully"
            : $"Completed {effectiveSuccessCount} of {TotalSteps} steps");
        return sb.ToString();
    }
}
