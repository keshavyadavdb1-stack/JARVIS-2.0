using JARVIS.Contracts.Interfaces;

namespace JARVIS.Understanding;

/// <summary>How a contextual reference ("that file", "us folder", "the second one") resolved.</summary>
public enum ContextReferenceStatus
{
    None,
    Resolved,
    Unresolved,
    Ambiguous,
    Expired,
    Incompatible
}

/// <summary>One plausible referent, with a display label that never carries hidden identifiers.</summary>
public sealed record ContextCandidate(EntityType Type, string Label);

/// <summary>
/// Structured outcome of interpreting a back-reference against the current session's entity context.
/// Carries the exact entity identity when resolved; never executes anything and confers no authority.
/// </summary>
public sealed record ContextReference(
    ContextReferenceStatus Status,
    IReadOnlyList<EntityType> CompatibleTypes,
    EntityType? ResolvedType,
    string? Identifier,
    IReadOnlyList<ContextCandidate> Candidates,
    string ReferentText,
    bool Plural,
    bool Ordinal)
{
    public static readonly ContextReference None =
        new(ContextReferenceStatus.None, [], null, null, [], string.Empty, false, false);

    public bool IsReference => Status != ContextReferenceStatus.None;

    /// <summary>True when the reference cannot be acted on and a targeted clarification is due.</summary>
    public bool NeedsClarification => Status is ContextReferenceStatus.Unresolved
        or ContextReferenceStatus.Ambiguous or ContextReferenceStatus.Expired or ContextReferenceStatus.Incompatible;
}

/// <summary>
/// Deterministic clarification contract for unresolved contextual references. The classifier emits
/// IntentName <see cref="IntentName"/>; the orchestrator renders the question without invoking a provider
/// or dispatching any capability.
/// </summary>
public static class ContextualClarification
{
    public const string IntentName = "ContextualClarification";
    public const string QuestionEntity = "clarificationQuestion";
    public const string StatusEntity = "contextReferenceStatus";
    public const string TypeEntity = "contextReferenceType";
    public const string CandidatesEntity = "contextReferenceCandidates";
    public const int MaxCandidateLabels = 3;

    public static string What(IReadOnlyList<EntityType> types)
    {
        if (types.Count == 0) return "item";
        if (types.Contains(EntityType.File) && types.Contains(EntityType.Folder)) return "file or folder";
        if (types.Contains(EntityType.Window) || types.Contains(EntityType.Application))
            return types.Contains(EntityType.Browser) ? "window, app or tab" : "app or window";
        return types[0] switch
        {
            EntityType.File => "file",
            EntityType.Folder => "folder",
            EntityType.Reminder => "reminder",
            EntityType.Process => "process",
            EntityType.Browser => "browser tab",
            _ => "item"
        };
    }

    public static string Question(ContextReference reference)
    {
        var what = What(reference.CompatibleTypes);
        return reference.Status switch
        {
            ContextReferenceStatus.Unresolved =>
                $"Which {what} do you mean? I don't have a recent {what} in this conversation to refer to.",
            ContextReferenceStatus.Incompatible =>
                $"There is no recent {what} in this conversation to refer to. Which {what} do you mean?",
            ContextReferenceStatus.Expired =>
                $"That {what} was mentioned earlier, but that context has expired. Please name the {what} again.",
            ContextReferenceStatus.Ambiguous => AmbiguousQuestion(what, reference),
            _ => $"Which {what} do you mean?"
        };
    }

    private static string AmbiguousQuestion(string what, ContextReference reference)
    {
        var labels = reference.Candidates
            .Select(candidate => candidate.Label)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxCandidateLabels)
            .ToArray();
        if (labels.Length == 0)
            return $"There is more than one {what} that could be. Which {what} do you mean?";
        var options = labels.Length == 1
            ? labels[0]
            : string.Join(", ", labels.Take(labels.Length - 1)) + " or " + labels[^1];
        return $"There is more than one {what} that could be. Did you mean {options}? Please say which one.";
    }
}

/// <summary>
/// Deterministic acknowledgement for a resolved reference that carries no executable action
/// ("No, I meant the other application"). It names the resolved entity by its privacy-safe label
/// and confers no authority; the orchestrator renders it without a provider call or dispatch.
/// </summary>
public static class ContextualResolution
{
    public const string IntentName = "ContextualResolution";
    public const string LabelEntity = "contextReferenceLabel";
    public const string TypeEntity = "contextReferenceType";

    public static string Reply(string label) =>
        string.IsNullOrWhiteSpace(label) ? "Understood." : $"Understood — you mean {label}.";
}
