using System.Globalization;
using System.Text;
using JARVIS.ResultIntelligence.Grounded;

namespace JARVIS.ResultIntelligence.Reasoning;

/// <summary>
/// Generic deterministic rendering of computed facts and result status. Output text only;
/// never parsed by anything as a plan, command or capability invocation.
/// </summary>
public static class FactRenderer
{
    public static string RenderFacts(IReadOnlyList<ComputedFact> facts)
    {
        var builder = new StringBuilder();
        foreach (var fact in facts)
        {
            var line = RenderFact(fact);
            if (!string.IsNullOrWhiteSpace(line)) builder.AppendLine(line);
        }
        return builder.ToString().TrimEnd();
    }

    public static string RenderFact(ComputedFact fact)
    {
        switch (fact.Kind)
        {
            case FactKind.Measurement:
            case FactKind.DerivedMeasurement:
                return RenderMeasurement(fact);
            case FactKind.Comparison:
                return $"- {fact.Label} ({Format(fact.NumericValue)} {fact.Unit}) is {RelationText(fact.Relation)} {fact.OtherLabel} ({Format(fact.OtherNumericValue)} {fact.Unit}).";
            case FactKind.Difference:
                return $"- Difference between {fact.Label} and {fact.OtherLabel}: {Format(Math.Abs(fact.NumericValue ?? 0))} {fact.Unit} ({fact.Label} − {fact.OtherLabel} = {Format(fact.NumericValue)} {fact.Unit}).";
            case FactKind.Ratio:
                return $"- Ratio {fact.Label} to {fact.OtherLabel}: {Format(fact.NumericValue)} ({Format(fact.NumericValue * 100)}%).";
            case FactKind.Ranking:
                return RenderRanking(fact);
            case FactKind.Filter:
                return $"- {fact.Label}: {fact.TextValue ?? "no matching entries"}";
            case FactKind.Missing:
                return $"- {fact.Label}: unavailable{(string.IsNullOrWhiteSpace(fact.TextValue) ? "" : $" ({fact.TextValue})")}.";
            default:
                return $"- {fact.Label}: {fact.TextValue ?? Format(fact.NumericValue)} {fact.Unit}".TrimEnd();
        }
    }

    private static string RenderMeasurement(ComputedFact fact)
    {
        var stale = fact.IsStale && fact.MeasuredAt is { } at
            ? $" (stale; measured {at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)})"
            : string.Empty;
        if (fact.NumericValue is { } number)
            return $"- {fact.Label}: {Format(number)} {fact.Unit}{stale}".Replace("  ", " ");
        return $"- {fact.Label}: {fact.TextValue}{stale}";
    }

    private static string RenderRanking(ComputedFact fact)
    {
        if (fact.Entries is null || fact.Entries.Count == 0) return $"- {fact.Label}: no entries.";
        var direction = fact.Relation == "ascending" ? "lowest" : "highest";
        var tied = fact.Winners is { Count: > 1 };
        var winners = fact.Winners is { Count: > 0 } ? string.Join(", ", fact.Winners) : "unknown";
        var ordered = string.Join("; ", fact.Entries.Select((e, i) => $"{i + 1}. {e.Label} {Format(e.Value)} {e.Unit}".TrimEnd()));
        var header = tied
            ? $"- Tied {direction} {fact.Label}: {winners}. Ranking: {ordered}"
            : $"- {char.ToUpperInvariant(direction[0])}{direction[1..]} {fact.Label}: {winners}. Ranking: {ordered}";
        return header;
    }

    private static string RelationText(string? relation) => relation switch
    {
        "greater" => "higher than",
        "less" => "lower than",
        "equal" => "equal to",
        _ => "compared with"
    };

    public static string Format(double? value)
    {
        if (value is null) return "n/a";
        return LocalResultEvaluator.FormatNumber(value.Value);
    }

    public static string RenderStatusNotes(IReadOnlyList<GroundedResult> grounded)
    {
        var builder = new StringBuilder();
        foreach (var result in grounded)
        {
            if (result.Outcome == GroundedOutcomeStatus.Success) continue;
            var line = result.Outcome switch
            {
                GroundedOutcomeStatus.Failed => $"- {result.CapabilityDisplayName} failed: {result.FailureMessage ?? result.FailureCause?.ToString() ?? "unknown error"}.",
                GroundedOutcomeStatus.Denied => $"- {result.CapabilityDisplayName} was not authorized: {result.FailureMessage ?? result.FailureCause?.ToString() ?? "denied"}.",
                GroundedOutcomeStatus.Skipped => $"- {result.CapabilityDisplayName} was skipped.",
                GroundedOutcomeStatus.Partial => $"- {result.CapabilityDisplayName} only partially completed: {result.CompensationRequired ?? "the remaining work is incomplete"}.",
                GroundedOutcomeStatus.Indeterminate => $"- {result.CapabilityDisplayName} outcome is unconfirmed: {result.ReconciliationGuidance ?? "reconciliation is required"}.",
                GroundedOutcomeStatus.Unverified => $"- {result.CapabilityDisplayName} result could not be verified.",
                GroundedOutcomeStatus.Unavailable => $"- {result.CapabilityDisplayName} returned no usable data: {result.ExclusionReason ?? result.FailureMessage ?? "unavailable"}.",
                GroundedOutcomeStatus.MutatingNotReasoned => null,
                GroundedOutcomeStatus.UnclassifiedNotReasoned => null,
                _ => null
            };
            if (line is not null) builder.AppendLine(line);
        }
        return builder.ToString().TrimEnd();
    }
}
