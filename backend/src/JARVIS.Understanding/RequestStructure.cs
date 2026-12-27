using JARVIS.Contracts.Capabilities;

namespace JARVIS.Understanding;

/// <summary>What a clause asks the assistant to do.</summary>
public enum RequestClauseRole
{
    Action,
    InformationQuery,
    Assessment,
    Condition,
    NegativeConstraint,
    Discourse,
    Unresolved,
    Comparison,
    Explanation,
    Filtering,
    Ranking
}

public enum RequestPolarity { Positive, Negative }

/// <summary>What a request requirement asks for: an operation or a response over readings.</summary>
public enum RequestRequirementKind
{
    ExecutableAction,
    InformationRead,
    Comparison,
    Assessment,
    Explanation,
    Filtering,
    Ranking,
    Condition,
    Unresolved
}

/// <summary>
/// One requirement of the request. Executable requirements map to a known operation;
/// comparison/assessment/explanation/filtering/ranking requirements are non-executable and
/// point at the information reads they depend on through <see cref="InputRequirementIds"/>.
/// Carries no execution authority.
/// </summary>
public sealed record RequestRequirement(
    string Id,
    RequestRequirementKind Kind,
    int SourceClauseIndex,
    string SourceText,
    IReadOnlyList<string> InputRequirementIds,
    CapabilityId? CapabilityId = null,
    DeterministicMatch? Match = null,
    bool Unresolved = false,
    bool HandledByCapability = false,
    ContextReference? Referent = null)
{
    public bool IsExecutable => Kind is RequestRequirementKind.ExecutableAction or RequestRequirementKind.InformationRead;

    /// <summary>Comparison, assessment, explanation, filtering or ranking answered in the response.</summary>
    public bool IsResponseRequirement => Kind is RequestRequirementKind.Comparison or RequestRequirementKind.Assessment
        or RequestRequirementKind.Explanation or RequestRequirementKind.Filtering or RequestRequirementKind.Ranking;

    /// <summary>Operations an execution path (local compound or plan) runs for this request.</summary>
    public bool IsPlannedOperation => IsExecutable || Kind == RequestRequirementKind.Condition;
}

/// <summary>
/// One clause of a request with its role and polarity. Produced once by
/// <see cref="CompoundCommandParser.ParseStructure(string?)"/> from the same splitting rules
/// used by classification and execution; it carries no execution authority.
/// </summary>
public sealed record RequestClause(
    int Index,
    string Text,
    string OriginalSpan,
    int Start,
    int Length,
    RequestClauseRole Role,
    RequestPolarity Polarity,
    string? Connector = null,
    string? Ordering = null,
    DeterministicMatch? Match = null)
{
    public bool IsPositiveExecutable => Polarity == RequestPolarity.Positive &&
        Role is RequestClauseRole.Action or RequestClauseRole.InformationQuery or RequestClauseRole.Condition;

    public bool IsResponseRequirement => Role is RequestClauseRole.Comparison or RequestClauseRole.Assessment
        or RequestClauseRole.Explanation or RequestClauseRole.Filtering or RequestClauseRole.Ranking;
}

/// <summary>An explicit order required between two clauses (indices in execution order).</summary>
public sealed record OrderingConstraint(int EarlierIndex, int LaterIndex, string Kind);

/// <summary>
/// A scoped prohibition ("don't open Notepad", "Notepad mat kholna", "without opening it").
/// It is never an executable operation; plans are checked against it before dispatch.
/// </summary>
public sealed record NegativeConstraint(
    string SourceText,
    string? ActionText,
    CapabilityId? CapabilityId,
    string? Target,
    bool AnyTarget = false,
    bool Unresolved = false)
{
    /// <summary>True when a step with this capability and arguments would violate the constraint.</summary>
    public bool Prohibits(CapabilityId capability, IReadOnlyDictionary<string, object>? arguments)
    {
        if (CapabilityId is { } id && !id.IsEmpty && id != capability) return false;
        if (AnyTarget) return true;
        if (Unresolved) return true;
        if (Target is not { Length: > 0 }) return CapabilityId is { } exact && !exact.IsEmpty && exact == capability;
        foreach (var (key, value) in arguments ?? new Dictionary<string, object>())
        {
            if (value is not string text) continue;
            if (TargetMatches(key, text, Target)) return true;
        }
        return false;
    }

    private static bool TargetMatches(string key, string actual, string target)
    {
        var candidate = NormalizeTarget(actual);
        var wanted = NormalizeTarget(target);
        if (candidate.Length == 0 || wanted.Length == 0) return false;
        if (string.Equals(candidate, wanted, StringComparison.OrdinalIgnoreCase)) return true;
        if (candidate.EndsWith("\\" + wanted, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(key, "appIdentifier", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "processName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "windowPattern", StringComparison.OrdinalIgnoreCase))
        {
            var normalizedActual = EntityExtractor.NormalizeApplicationName(candidate);
            var normalizedTarget = EntityExtractor.NormalizeApplicationName(wanted);
            if (string.Equals(normalizedActual, normalizedTarget, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string NormalizeTarget(string value) =>
        value.Trim().Trim('"', '\'', '“', '”', '‘', '’').Trim().Replace('/', '\\').TrimEnd('\\');
}

/// <summary>
/// The complete request as the assistant understood it: ordered clauses with roles, polarity,
/// spans, modifiers, ordering relations and negative constraints. It consolidates the existing
/// split/discourse/negation interpretations instead of adding another interpretation path.
/// </summary>
public sealed record RequestStructure
{
    public required string OriginalText { get; init; }
    public required string NormalizedText { get; init; }
    public IReadOnlyList<RequestClause> Clauses { get; init; } = [];
    public IReadOnlyList<RequestRequirement> Requirements { get; init; } = [];
    public IReadOnlyList<NegativeConstraint> NegativeConstraints { get; init; } = [];
    public IReadOnlyList<OrderingConstraint> Ordering { get; init; } = [];
    public IReadOnlyList<string> Modifiers { get; init; } = [];
    public string? DiscoursePrefix { get; init; }
    public bool HasUnresolvedClause { get; init; }
    public bool HasUnresolvedNegativeConstraint { get; init; }

    public IReadOnlyList<RequestClause> PositiveClauses =>
        Clauses.Where(clause => clause.Polarity == RequestPolarity.Positive).ToArray();

    public IReadOnlyList<RequestClause> NegativeClauses =>
        Clauses.Where(clause => clause.Polarity == RequestPolarity.Negative).ToArray();

    public bool IsCompound =>
        Clauses.Count(clause => clause.IsPositiveExecutable || clause.Role == RequestClauseRole.NegativeConstraint) > 1;

    public bool HasAssessment => Clauses.Any(clause => clause.Role == RequestClauseRole.Assessment) ||
        Requirements.Any(requirement => requirement.Kind == RequestRequirementKind.Assessment);

    public IReadOnlyList<RequestRequirement> RequiredReads =>
        Requirements.Where(requirement => requirement.Kind == RequestRequirementKind.InformationRead).ToArray();

    public IReadOnlyList<RequestRequirement> ResponseRequirements =>
        Requirements.Where(requirement => requirement.IsResponseRequirement).ToArray();

    public bool HasResponseRequirements => Requirements.Any(requirement => requirement.IsResponseRequirement);

    public bool HasUnresolvedRequirement => Requirements.Any(requirement => requirement.Unresolved);
}

/// <summary>
/// Phase 5B integration contract: binds one request requirement to the executed step
/// result that can satisfy it. The future result reasoner reads requirement identifiers,
/// kinds, required-read capabilities and typed step outcomes from this link; it never
/// parses the request or dispatches capabilities. Produced only after execution.
/// </summary>
public sealed record RequirementResultLink(
    string RequirementId,
    RequestRequirementKind Kind,
    IReadOnlyList<string> InputRequirementIds,
    IReadOnlyList<CapabilityId> RequiredReadCapabilities,
    int? StepIndex,
    JARVIS.Contracts.Tasks.StepExecutionResult? StepResult,
    bool Satisfied)
{
    /// <summary>
    /// Binds a requirement to one executed step result. A missing, unfinished, failed or
    /// differently-typed step can never satisfy the requirement. Pure contract linkage;
    /// it creates nothing, dispatch stays with the orchestrator.
    /// </summary>
    public static RequirementResultLink Bind(
        RequestRequirement requirement,
        IReadOnlyList<CapabilityId>? requiredReadCapabilities,
        int? stepIndex,
        JARVIS.Contracts.Tasks.StepExecutionResult? stepResult)
    {
        var capabilityMatches = requirement.CapabilityId is not { } required || required.IsEmpty ||
            (stepResult is not null && required == stepResult.CapabilityId);
        var satisfied = capabilityMatches &&
            stepResult is { Status: JARVIS.Contracts.Tasks.StepExecutionStatus.Completed } &&
            stepResult.CapabilityResult is { Outcome: JARVIS.Contracts.Capabilities.CapabilityResultOutcome.Success };
        return new RequirementResultLink(
            requirement.Id, requirement.Kind, requirement.InputRequirementIds,
            requiredReadCapabilities ?? [], stepIndex, stepResult, satisfied);
    }
}
