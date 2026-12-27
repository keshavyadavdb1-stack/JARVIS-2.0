using System.Globalization;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;

namespace JARVIS.ResultIntelligence.Synthesis;

public enum SynthesisValidationOutcome
{
    Accepted,
    AcceptedWithQualification,
    Rejected
}

public sealed record GroundedSynthesisContext
{
    public required IReadOnlyList<GroundedResult> GroundedResults { get; init; }
    public required IReadOnlyList<ComputedFact> Facts { get; init; }
    public bool IsStale { get; init; }
    public IReadOnlyList<string> MissingDisclosures { get; init; } = [];
}

public sealed record SynthesisValidationResult(
    SynthesisValidationOutcome Outcome,
    IReadOnlyList<string> Violations,
    string? QualificationText = null);

/// <summary>
/// Verifies provider-generated text against authoritative grounded facts: numeric values,
/// units, comparative direction, ranking conclusions, freshness claims, outcome claims and
/// missing-information disclosure. Unverifiable or contradictory text is rejected or qualified.
/// </summary>
public sealed class GroundedSynthesisValidator
{
    private static readonly Regex ActionClaim = new(
        @"\b(I|I've|I have|I just|I will|I'll|I'm going to|Let me|JARVIS has)\s+(opened|launched|closed|created|deleted|removed|changed|modified|set|sent|canceled|cancelled|scheduled|renamed|moved|copied|installed|enabled|disabled|started|stopped|typed|clicked|saved|wrote|executed|invoked)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SuccessClaim = new(
        @"\b(everything|all (the |of the )?(checks|steps|reads|measurements|operations))\s+(succeeded|worked|completed successfully)\b|\bno (errors|failures|problems)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FreshnessClaim = new(
        @"\b(right now|currently|current value|current|live|just now|just measured|at this moment)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MissingDisclosure = new(
        @"\b(could not|couldn't|unavailable|failed|not available|missing|did not|didn't|was not|wasn't|unable|no data|not confirmed|unconfirmed|not verified|cannot be verified|excluded)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NumberWithUnit = new(
        @"(?<![\w.])-?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?(?:\s*(?<unit>%|percent|mb|gb|kb|tb|ms|seconds?|secs?|minutes?|mins?|hours?|hrs?|s)\b)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TemporalLiteral = new(
        @"\b\d{1,2}:\d{2}(?::\d{2})?\b|\b\d{4}-\d{2}-\d{2}\b|\b\d{1,2}/\d{1,2}/\d{2,4}\b",
        RegexOptions.Compiled);

    private static readonly Regex ComparativeClaim = new(
        @"(?<a>[A-Za-z][A-Za-z0-9 %_-]{0,40}?)\s+(?:is|was|uses|consumes|shows|has|experiences)\s+(?:currently\s+|slightly\s+|much\s+|significantly\s+|far\s+)?(?:under\s+)?(?<dir>higher|greater|larger|more|above|lower|smaller|less|below)\s+(?:load\s+)?(?:than|compared to|vs\.?|versus)\s+(?<b>[A-Za-z][A-Za-z0-9 %_-]{0,40})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ComparativeExceeds = new(
        @"(?<a>[A-Za-z][A-Za-z0-9 %_-]{0,40}?)\s+(?<dir>exceeds|is above|is below)\s+(?<b>[A-Za-z][A-Za-z0-9 %_-]{0,40})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SuperlativeCue = new(
        @"\b(most|highest|largest|greatest|maximum|max|top|best|least|lowest|smallest|minimum|min|worst)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SentenceSplit = new(@"(?<=[.!?;])\s+", RegexOptions.Compiled);

    private static readonly HashSet<string> PositiveCues = new(StringComparer.OrdinalIgnoreCase)
    {
        "most", "highest", "largest", "greatest", "maximum", "max", "top", "best", "more", "higher", "greater", "larger", "above", "exceeds"
    };

    public SynthesisValidationResult Validate(string? candidateText, GroundedSynthesisContext context)
    {
        var violations = new List<string>();
        var text = candidateText?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return new SynthesisValidationResult(SynthesisValidationOutcome.Rejected, ["empty provider response"]);

        if (ActionClaim.IsMatch(text))
            violations.Add("claims to have performed an action");

        var hasNonSuccess = context.GroundedResults.Any(r => r.Outcome != GroundedOutcomeStatus.Success) ||
            context.MissingDisclosures.Count > 0;
        if (hasNonSuccess && SuccessClaim.IsMatch(text))
            violations.Add("claims overall success while some results are missing or did not succeed");

        if (context.IsStale && FreshnessClaim.IsMatch(text))
            violations.Add("presents stale measurements as current");

        ValidateNumbers(text, context, violations);
        ValidateComparisons(text, context, violations);
        ValidateRankings(text, context, violations);

        if (violations.Count > 0)
            return new SynthesisValidationResult(SynthesisValidationOutcome.Rejected, violations);

        if (context.MissingDisclosures.Count > 0 && !MissingDisclosure.IsMatch(text))
        {
            var qualification = "Note: " + string.Join(" ", context.MissingDisclosures.Select(d => d.TrimEnd('.') + "."));
            return new SynthesisValidationResult(SynthesisValidationOutcome.AcceptedWithQualification, [], qualification);
        }

        return new SynthesisValidationResult(SynthesisValidationOutcome.Accepted, []);
    }

    private static void ValidateNumbers(string text, GroundedSynthesisContext context, List<string> violations)
    {
        var allowed = CollectAllowedNumbers(context);
        var scrubbed = TemporalLiteral.Replace(text, " ");
        foreach (Match match in NumberWithUnit.Matches(scrubbed))
        {
            var raw = match.Value;
            var numberPart = Regex.Match(raw, @"-?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?").Value;
            if (!double.TryParse(numberPart.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                continue;
            var unit = match.Groups["unit"].Success ? match.Groups["unit"].Value : null;
            if (!IsAllowed(value, unit, raw, allowed))
                violations.Add($"unverified numeric claim '{raw.Trim()}'");
        }
    }

    private static List<(double Value, string? Unit, MeasurementDimension Dimension)> CollectAllowedNumbers(GroundedSynthesisContext context)
    {
        var allowed = new List<(double, string?, MeasurementDimension)>();
        foreach (var fact in context.Facts)
        {
            if (fact.NumericValue is { } value && double.IsFinite(value))
                allowed.Add((value, fact.Unit, fact.Dimension));
            if (fact.OtherNumericValue is { } other && double.IsFinite(other))
                allowed.Add((other, fact.Unit, fact.Dimension));
            if (fact.Entries is not null)
                foreach (var entry in fact.Entries)
                    allowed.Add((entry.Value, entry.Unit, fact.Dimension));
        }
        foreach (var result in context.GroundedResults.Where(r => r.EligibleForReasoning && r.EligibleForCloud))
        {
            foreach (var field in FlattenFields(result.Fields))
            {
                if (field.Kind == GroundedFieldKind.Number && field.Number is { } number && double.IsFinite(number))
                    allowed.Add((number, field.Unit, field.Dimension));
            }
        }
        return allowed;
    }

    private static IEnumerable<GroundedFieldValue> FlattenFields(IEnumerable<GroundedFieldValue> fields)
    {
        foreach (var field in fields)
        {
            yield return field;
            if (field.Rows is not null)
                foreach (var row in field.Rows)
                    foreach (var child in row.Fields.Values)
                        yield return child;
            if (field.ObjectFields is not null)
                foreach (var child in field.ObjectFields)
                    yield return child;
        }
    }

    private static bool IsAllowed(
        double value,
        string? unit,
        string raw,
        List<(double Value, string? Unit, MeasurementDimension Dimension)> allowed)
    {
        var hasUnit = !string.IsNullOrWhiteSpace(unit);
        var tokenDecimals = value % 1 == 0 ? 0 : raw.Contains('.') ? 2 : 0;
        if (hasUnit)
        {
            if (!LocalResultEvaluator.TryGetUnit(unit, out var tokenDim, out var tokenFactor))
                return allowed.Any(a => string.Equals(a.Unit, unit, StringComparison.OrdinalIgnoreCase) && Close(value, a.Value));
            var tokenCanonical = value * tokenFactor;
            foreach (var candidate in allowed)
            {
                if (candidate.Dimension != tokenDim) continue;
                double candidateCanonical = candidate.Value;
                if (!string.IsNullOrWhiteSpace(candidate.Unit))
                {
                    if (!LocalResultEvaluator.TryGetUnit(candidate.Unit, out var dim, out var factor) || dim != tokenDim) continue;
                    candidateCanonical = candidate.Value * factor;
                }
                var candidateInTokenUnit = candidateCanonical / tokenFactor;
                if (Close(value, candidateInTokenUnit, tokenDecimals)) return true;
            }
            return false;
        }

        foreach (var candidate in allowed)
            if (Close(value, candidate.Value, tokenDecimals)) return true;
        return false;
    }

    private static bool Close(double token, double allowed, int tokenDecimals = 2)
    {
        var tolerance = Math.Max(0.05, Math.Abs(allowed) * 0.005);
        if (Math.Abs(token - allowed) <= tolerance) return true;
        if (tokenDecimals == 0)
        {
            var rounded = Math.Round(allowed, 0, MidpointRounding.AwayFromZero);
            if (Math.Abs(token - rounded) <= 1e-9) return true;
            var floored = Math.Floor(allowed);
            if (Math.Abs(token - floored) <= 1e-9) return true;
            var ceiled = Math.Ceiling(allowed);
            if (Math.Abs(token - ceiled) <= 1e-9) return true;
        }
        return false;
    }

    private static void ValidateComparisons(string text, GroundedSynthesisContext context, List<string> violations)
    {
        var comparisons = context.Facts.Where(f => f.Kind == FactKind.Comparison && f.Relation is not null && f.Label is not null && f.OtherLabel is not null).ToList();
        if (comparisons.Count == 0) return;
        var labels = comparisons.SelectMany(c => new[] { c.Label, c.OtherLabel! }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var knownLabels = context.Facts.Where(f => f.Label is not null && f.Kind is FactKind.Measurement or FactKind.DerivedMeasurement)
            .Select(f => f.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        IEnumerable<Match> matches = ComparativeClaim.Matches(text).Cast<Match>().Concat(ComparativeExceeds.Matches(text).Cast<Match>());
        foreach (var match in matches)
        {
            var a = Clean(match.Groups["a"].Value);
            var b = Clean(match.Groups["b"].Value);
            var dir = match.Groups["dir"].Value.ToLowerInvariant();
            var labelA = MatchLabel(a, labels);
            var labelB = MatchLabel(b, labels);
            if (labelA is null || labelB is null || string.Equals(labelA, labelB, StringComparison.OrdinalIgnoreCase)) continue;

            var direction = PositiveCues.Contains(dir) || dir.Contains("greater") || dir.Contains("higher") || dir.Contains("larger") || dir.Contains("more") || dir.Contains("above") || dir.Contains("exceed")
                ? ComparisonDirection.Greater
                : ComparisonDirection.Less;
            var fact = comparisons.FirstOrDefault(c =>
                (string.Equals(c.Label, labelA, StringComparison.OrdinalIgnoreCase) && string.Equals(c.OtherLabel, labelB, StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(c.Label, labelB, StringComparison.OrdinalIgnoreCase) && string.Equals(c.OtherLabel, labelA, StringComparison.OrdinalIgnoreCase)));
            if (fact is null)
            {
                violations.Add($"unverified comparative claim between '{labelA}' and '{labelB}'");
                continue;
            }
            var expected = fact.Relation switch
            {
                "greater" => ComparisonDirection.Greater,
                "less" => ComparisonDirection.Less,
                _ => ComparisonDirection.Equal
            };
            if (string.Equals(fact.Label, labelA, StringComparison.OrdinalIgnoreCase))
            {
                if (expected != direction)
                    violations.Add($"contradicts computed comparison between '{labelA}' and '{labelB}'");
            }
            else
            {
                // Reversed subject/object order flips the expected direction.
                var flipped = expected == ComparisonDirection.Greater ? ComparisonDirection.Less : expected == ComparisonDirection.Less ? ComparisonDirection.Greater : ComparisonDirection.Equal;
                if (flipped != direction)
                    violations.Add($"contradicts computed comparison between '{labelA}' and '{labelB}'");
            }
        }
    }

    private static void ValidateRankings(string text, GroundedSynthesisContext context, List<string> violations)
    {
        var rankings = context.Facts.Where(f => f.Kind == FactKind.Ranking && f.Entries is { Count: > 0 }).ToList();
        if (rankings.Count == 0) return;

        foreach (var sentence in SentenceSplit.Split(text))
        {
            var cue = SuperlativeCue.Match(sentence);
            if (!cue.Success) continue;
            var positive = PositiveCues.Contains(cue.Value);
            var cueIndex = cue.Index;

            foreach (var fact in rankings)
            {
                var entries = fact.Entries!;
                var candidates = entries.Select(e => e.Label).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                var mentioned = new List<(string Label, int Index)>();
                foreach (var label in candidates)
                {
                    foreach (Match m in Regex.Matches(sentence, @"(?<![\w])" + Regex.Escape(label) + @"(?![\w])", RegexOptions.IgnoreCase))
                        mentioned.Add((label, m.Index));
                }
                if (mentioned.Count == 0) continue;

                var claimed = mentioned.OrderBy(m => Math.Abs(m.Index - cueIndex)).First().Label;
                var max = entries.Max(e => e.Value);
                var min = entries.Min(e => e.Value);
                var topLabels = entries.Where(e => Math.Abs(e.Value - max) <= 1e-9 * Math.Max(1, Math.Abs(max))).Select(e => e.Label).ToList();
                var bottomLabels = entries.Where(e => Math.Abs(e.Value - min) <= 1e-9 * Math.Max(1, Math.Abs(min))).Select(e => e.Label).ToList();
                var expected = positive ? topLabels : bottomLabels;
                if (!expected.Contains(claimed, StringComparer.OrdinalIgnoreCase))
                    violations.Add($"contradicts computed ranking for '{fact.Label}': '{claimed}' is not {((positive) ? "highest" : "lowest")}");
            }
        }
    }

    private static string? MatchLabel(string endpoint, List<string> labels)
    {
        var cleaned = Clean(endpoint);
        if (cleaned.Length == 0) return null;
        return labels.FirstOrDefault(l => string.Equals(l, cleaned, StringComparison.OrdinalIgnoreCase))
            ?? labels.FirstOrDefault(l => cleaned.Contains(l, StringComparison.OrdinalIgnoreCase))
            ?? labels.FirstOrDefault(l => l.Contains(cleaned, StringComparison.OrdinalIgnoreCase) && cleaned.Length >= 3);
    }

    private static string Clean(string value) =>
        value.Trim().Trim('\'', '"', '.', ',', ':', ';', '!', '?', '(', ')').Trim();
}
