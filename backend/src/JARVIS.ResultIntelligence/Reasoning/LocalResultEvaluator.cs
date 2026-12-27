using System.Globalization;
using JARVIS.Contracts.Capabilities;
using JARVIS.ResultIntelligence.Grounded;

namespace JARVIS.ResultIntelligence.Reasoning;

public enum LocalFailureKind
{
    None,
    MissingOperand,
    InvalidNumericValue,
    IncompatibleUnits,
    IncompatibleMeasurementTypes,
    InconsistentTimestamps,
    StaleResult,
    DivisionByZero,
    UnsupportedOperation,
    NoData
}

public sealed record MetricValue
{
    public required string Label { get; init; }
    public required double Value { get; init; }
    public string? Unit { get; init; }
    public required MeasurementDimension Dimension { get; init; }
    public required string SourceCapabilityId { get; init; }
    public required string SourceField { get; init; }
    public DateTimeOffset? MeasuredAt { get; init; }
    public bool IsStale { get; init; }
    public bool IsDerived { get; init; }
}

public enum ComparisonDirection { Equal, Greater, Less }

public sealed record EvaluationResult<T>
{
    public bool Success { get; init; }
    public T? Value { get; init; }
    public LocalFailureKind Failure { get; init; }
    public string? Detail { get; init; }

    public static EvaluationResult<T> Ok(T value) => new() { Success = true, Value = value };
    public static EvaluationResult<T> Fail(LocalFailureKind kind, string detail) => new() { Success = false, Failure = kind, Detail = detail };
}

public sealed record RankingEntryInput(string Label, double? Value, string? Unit, MeasurementDimension Dimension, string SourceCapabilityId, string? MissingReason = null);

public sealed record RankingOutcome
{
    public required string MetricLabel { get; init; }
    public string? Unit { get; init; }
    public MeasurementDimension Dimension { get; init; }
    public bool Descending { get; init; }
    public IReadOnlyList<RankedEntry> Ordered { get; init; } = [];
    public IReadOnlyList<string> Winners { get; init; } = [];
    public IReadOnlyList<string> Lowest { get; init; } = [];
    public IReadOnlyList<string> Skipped { get; init; } = [];
    public bool IsTie => Winners.Count > 1;
    public bool AllTied => Ordered.Count > 1 && Ordered.Select(e => e.Value).Distinct().Count() == 1;
}

/// <summary>
/// Deterministic numeric reasoning over grounded measurements only: comparison, arithmetic,
/// differences, ratios/percentages, unit conversion, ranking and filtering. No provider, no I/O,
/// no capability access. Incompatible or invalid inputs fail explicitly instead of guessing.
/// </summary>
public sealed class LocalResultEvaluator
{
    private readonly ResultReasoningOptions _options;

    public LocalResultEvaluator(ResultReasoningOptions options) => _options = options;

    private static readonly Dictionary<string, (MeasurementDimension Dimension, double ToCanonical)> UnitTable =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["%"] = (MeasurementDimension.Percent, 1),
            ["percent"] = (MeasurementDimension.Percent, 1),
            ["mb"] = (MeasurementDimension.Size, 1),
            ["gb"] = (MeasurementDimension.Size, 1024),
            ["kb"] = (MeasurementDimension.Size, 1.0 / 1024),
            ["tb"] = (MeasurementDimension.Size, 1024 * 1024),
            ["b"] = (MeasurementDimension.Size, 1.0 / (1024 * 1024)),
            ["s"] = (MeasurementDimension.TimeDuration, 1),
            ["sec"] = (MeasurementDimension.TimeDuration, 1),
            ["seconds"] = (MeasurementDimension.TimeDuration, 1),
            ["ms"] = (MeasurementDimension.TimeDuration, 0.001),
            ["min"] = (MeasurementDimension.TimeDuration, 60),
            ["minutes"] = (MeasurementDimension.TimeDuration, 60),
            ["h"] = (MeasurementDimension.TimeDuration, 3600),
            ["hours"] = (MeasurementDimension.TimeDuration, 3600),
        };

    public static bool TryGetUnit(string? unit, out MeasurementDimension dimension, out double toCanonical)
    {
        if (!string.IsNullOrWhiteSpace(unit) && UnitTable.TryGetValue(unit.Trim(), out var info))
        {
            dimension = info.Dimension;
            toCanonical = info.ToCanonical;
            return true;
        }
        dimension = MeasurementDimension.None;
        toCanonical = 1;
        return false;
    }

    /// <summary>Convert a value between compatible units. Fails on incompatible or unsupported units.</summary>
    public EvaluationResult<double> Convert(double value, string fromUnit, string toUnit)
    {
        if (!double.IsFinite(value)) return EvaluationResult<double>.Fail(LocalFailureKind.InvalidNumericValue, "Value is not a finite number.");
        if (!TryGetUnit(fromUnit, out var fromDim, out var fromFactor))
            return EvaluationResult<double>.Fail(LocalFailureKind.IncompatibleUnits, $"Unknown source unit '{fromUnit}'.");
        if (!TryGetUnit(toUnit, out var toDim, out var toFactor))
            return EvaluationResult<double>.Fail(LocalFailureKind.IncompatibleUnits, $"Unknown target unit '{toUnit}'.");
        if (fromDim != toDim)
            return EvaluationResult<double>.Fail(LocalFailureKind.IncompatibleMeasurementTypes, $"'{fromUnit}' and '{toUnit}' measure different quantities.");
        return EvaluationResult<double>.Ok(value * fromFactor / toFactor);
    }

    public EvaluationResult<ComparisonDirection> Compare(MetricValue? left, MetricValue? right, bool requireFresh = false)
    {
        var validation = ValidatePair(left, right, requireFresh);
        if (validation is not null) return EvaluationResult<ComparisonDirection>.Fail(validation.Value.Kind, validation.Value.Detail);

        var (l, r) = (Normalize(left!), Normalize(right!));
        var epsilon = 1e-9 * Math.Max(1, Math.Max(Math.Abs(l), Math.Abs(r)));
        var direction = Math.Abs(l - r) <= epsilon
            ? ComparisonDirection.Equal
            : l > r ? ComparisonDirection.Greater : ComparisonDirection.Less;
        return EvaluationResult<ComparisonDirection>.Ok(direction);
    }

    public EvaluationResult<double> Difference(MetricValue? left, MetricValue? right, bool requireFresh = false)
    {
        var validation = ValidatePair(left, right, requireFresh);
        if (validation is not null) return EvaluationResult<double>.Fail(validation.Value.Kind, validation.Value.Detail);
        return EvaluationResult<double>.Ok(Normalize(left!) - Normalize(right!));
    }

    public EvaluationResult<double> Subtract(MetricValue? left, MetricValue? right, bool requireFresh = false) => Difference(left, right, requireFresh);

    public EvaluationResult<double> Add(MetricValue? left, MetricValue? right, bool requireFresh = false)
    {
        var validation = ValidatePair(left, right, requireFresh);
        if (validation is not null) return EvaluationResult<double>.Fail(validation.Value.Kind, validation.Value.Detail);
        return EvaluationResult<double>.Ok(Normalize(left!) + Normalize(right!));
    }

    public EvaluationResult<double> Ratio(MetricValue? numerator, MetricValue? denominator, bool requireFresh = false)
    {
        var validation = ValidatePair(numerator, denominator, requireFresh);
        if (validation is not null) return EvaluationResult<double>.Fail(validation.Value.Kind, validation.Value.Detail);
        var d = Normalize(denominator!);
        if (Math.Abs(d) < 1e-12) return EvaluationResult<double>.Fail(LocalFailureKind.DivisionByZero, "Denominator is zero.");
        return EvaluationResult<double>.Ok(Normalize(numerator!) / d);
    }

    public EvaluationResult<double> Percentage(MetricValue? part, MetricValue? whole, bool requireFresh = false)
    {
        var ratio = Ratio(part, whole, requireFresh);
        return ratio.Success
            ? EvaluationResult<double>.Ok(ratio.Value! * 100.0)
            : EvaluationResult<double>.Fail(ratio.Failure, ratio.Detail ?? "Percentage failed.");
    }

    public EvaluationResult<RankingOutcome> Rank(
        IReadOnlyList<RankingEntryInput> entries,
        string metricLabel,
        bool descending = true,
        bool requireFresh = false)
    {
        if (entries.Count == 0)
            return EvaluationResult<RankingOutcome>.Fail(LocalFailureKind.MissingOperand, "No entries to rank.");

        var skipped = new List<string>();
        var valid = new List<(RankingEntryInput Input, double Value, string? Unit, MeasurementDimension Dim)>();
        foreach (var entry in entries)
        {
            if (entry.Value is null)
            {
                skipped.Add($"{entry.Label} ({entry.MissingReason ?? "missing value"})");
                continue;
            }
            if (!double.IsFinite(entry.Value.Value))
            {
                skipped.Add($"{entry.Label} (invalid numeric value)");
                continue;
            }
            valid.Add((entry, entry.Value.Value, entry.Unit, entry.Dimension));
        }

        if (valid.Count == 0)
            return EvaluationResult<RankingOutcome>.Fail(LocalFailureKind.MissingOperand, "No valid numeric entries to rank.");

        // Normalize compatible units to one canonical scale; reject mixed dimensions.
        var firstDim = valid[0].Dim;
        double canonicalUnitFactor = 1;
        if (valid[0].Unit is { Length: > 0 } firstUnit && TryGetUnit(firstUnit, out var d, out var f) && d == firstDim)
            canonicalUnitFactor = f;

        foreach (var item in valid)
        {
            if (item.Dim != firstDim)
                return EvaluationResult<RankingOutcome>.Fail(LocalFailureKind.IncompatibleMeasurementTypes, $"Entries '{valid[0].Input.Label}' and '{item.Input.Label}' measure different quantities.");
            if (item.Unit is { Length: > 0 } unit)
            {
                if (!TryGetUnit(unit, out var dim, out _) || dim != firstDim)
                    return EvaluationResult<RankingOutcome>.Fail(LocalFailureKind.IncompatibleUnits, $"Unit '{unit}' is incompatible with the other entries.");
            }
        }

        var scaled = valid.Select(v =>
        {
            var factor = v.Unit is { Length: > 0 } u && TryGetUnit(u, out var dim, out var f) && dim == firstDim ? f : 1;
            return (v.Input, Canonical: v.Value * factor / canonicalUnitFactor, v.Unit);
        }).ToList();

        var ordered = descending
            ? scaled.OrderByDescending(x => x.Canonical).ThenBy(x => x.Input.Label, StringComparer.OrdinalIgnoreCase).ToList()
            : scaled.OrderBy(x => x.Canonical).ThenBy(x => x.Input.Label, StringComparer.OrdinalIgnoreCase).ToList();

        var extreme = ordered[0].Canonical;
        var winners = ordered.Where(x => Math.Abs(x.Canonical - extreme) <= 1e-9 * Math.Max(1, Math.Abs(extreme)))
            .Select(x => x.Input.Label).ToList();
        var otherExtreme = ordered[^1].Canonical;
        var lowest = ordered.Where(x => Math.Abs(x.Canonical - otherExtreme) <= 1e-9 * Math.Max(1, Math.Abs(otherExtreme)))
            .Select(x => x.Input.Label).ToList();

        var outcome = new RankingOutcome
        {
            MetricLabel = metricLabel,
            Unit = valid[0].Unit,
            Dimension = firstDim,
            Descending = descending,
            Ordered = ordered.Select(x => new RankedEntry(x.Input.Label, x.Canonical, x.Unit)).ToList(),
            Winners = winners,
            Lowest = lowest,
            Skipped = skipped,
        };
        return EvaluationResult<RankingOutcome>.Ok(outcome);
    }

    public IReadOnlyList<RankingEntryInput> Filter(IReadOnlyList<RankingEntryInput> entries, FilterOperator op, double threshold)
    {
        bool Matches(double? value)
        {
            if (value is null || !double.IsFinite(value.Value)) return false;
            var v = value.Value;
            return op switch
            {
                FilterOperator.GreaterThan => v > threshold,
                FilterOperator.GreaterOrEqual => v >= threshold,
                FilterOperator.LessThan => v < threshold,
                FilterOperator.LessOrEqual => v <= threshold,
                FilterOperator.Equal => Math.Abs(v - threshold) <= 1e-9,
                _ => false
            };
        }

        return entries.Where(e => Matches(e.Value)).ToList();
    }

    /// <summary>Selects rows by their label (drive label normalization included); never invents rows.</summary>
    public IReadOnlyList<RankingEntryInput> FilterByLabel(
        IReadOnlyList<RankingEntryInput> entries,
        FilterLabelOperator op,
        IReadOnlyList<string> labels)
    {
        if (op == FilterLabelOperator.Any || labels.Count == 0) return entries.ToList();
        bool Matches(RankingEntryInput entry) => labels.Any(label => LabelMatches(entry.Label, label));
        return op switch
        {
            FilterLabelOperator.In => entries.Where(Matches).ToList(),
            FilterLabelOperator.NotIn => entries.Where(entry => !Matches(entry)).ToList(),
            _ => entries.ToList()
        };
    }

    /// <summary>Case-insensitive label equality with canonical drive-label matching ("D:" matches "D:\\").</summary>
    public static bool LabelMatches(string? actual, string? expected)
    {
        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(expected)) return false;
        if (DriveLabel.Normalize(actual) is { } left && DriveLabel.Normalize(expected) is { } right)
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        return string.Equals(actual.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Maximum and minimum entries with tie detection.</summary>
    public EvaluationResult<RankingOutcome> Max(IReadOnlyList<RankingEntryInput> entries, string metricLabel) => Rank(entries, metricLabel, descending: true);
    public EvaluationResult<RankingOutcome> Min(IReadOnlyList<RankingEntryInput> entries, string metricLabel) => Rank(entries, metricLabel, descending: false);

    private (LocalFailureKind Kind, string Detail)? ValidatePair(MetricValue? left, MetricValue? right, bool requireFresh)
    {
        if (left is null || right is null)
            return (LocalFailureKind.MissingOperand, left is null && right is null ? "Both operands are missing." : left is null ? "Left operand is missing." : "Right operand is missing.");
        if (!double.IsFinite(left.Value) || !double.IsFinite(right.Value))
            return (LocalFailureKind.InvalidNumericValue, "An operand is not a finite number.");
        if (left.Dimension is MeasurementDimension.None or MeasurementDimension.Unknown ||
            right.Dimension is MeasurementDimension.None or MeasurementDimension.Unknown)
            return (LocalFailureKind.IncompatibleMeasurementTypes, "An operand has an undefined measurement type.");
        if (left.Dimension != right.Dimension)
            return (LocalFailureKind.IncompatibleMeasurementTypes, $"'{left.Label}' ({left.Dimension}) and '{right.Label}' ({right.Dimension}) measure different quantities.");
        if (!HasCompatibleUnits(left) || !HasCompatibleUnits(right))
            return (LocalFailureKind.IncompatibleUnits, $"Unsupported unit for '{left.Label}' or '{right.Label}'.");
        if (left.MeasuredAt is not null && right.MeasuredAt is not null)
        {
            var skew = (left.MeasuredAt.Value - right.MeasuredAt.Value).Duration();
            if (skew > _options.MaxTimestampSkew)
                return (LocalFailureKind.InconsistentTimestamps, $"Measurements are {skew.TotalSeconds:0}s apart, more than the allowed {_options.MaxTimestampSkew.TotalSeconds:0}s.");
        }
        if (requireFresh && (left.IsStale || right.IsStale))
            return (LocalFailureKind.StaleResult, "At least one measurement is stale.");
        return null;
    }

    private static bool HasCompatibleUnits(MetricValue metric)
    {
        if (metric.Dimension is MeasurementDimension.Count or MeasurementDimension.Ratio or MeasurementDimension.Timestamp or MeasurementDimension.None)
            return metric.Unit is null or "";
        if (metric.Unit is null or "") return true;
        return TryGetUnit(metric.Unit, out var dim, out _) && dim == metric.Dimension;
    }

    private static double Normalize(MetricValue metric)
    {
        if (metric.Unit is { Length: > 0 } unit && TryGetUnit(unit, out _, out var factor))
            return metric.Value * factor;
        return metric.Value;
    }

    internal static string FormatNumber(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 100) return Math.Round(value, 1).ToString("0.#", CultureInfo.InvariantCulture);
        if (abs >= 1) return Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
        return Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);
    }
}
