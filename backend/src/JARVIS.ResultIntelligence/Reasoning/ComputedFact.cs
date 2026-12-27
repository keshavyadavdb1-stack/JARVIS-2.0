using JARVIS.ResultIntelligence.Grounded;

namespace JARVIS.ResultIntelligence.Reasoning;

public enum FactKind
{
    Measurement,
    DerivedMeasurement,
    Comparison,
    Difference,
    Ratio,
    Ranking,
    Filter,
    Status,
    Missing
}

public sealed record RankedEntry(string Label, double Value, string? Unit);

/// <summary>
/// One authoritative, locally computed fact. Numbers, orderings and relations here are derived
/// only from grounded measurements and are the source of truth for display and synthesis validation.
/// </summary>
public sealed record ComputedFact
{
    public required string Id { get; init; }
    public required FactKind Kind { get; init; }
    public required string Label { get; init; }
    public double? NumericValue { get; init; }
    public string? TextValue { get; init; }
    public string? Unit { get; init; }
    public MeasurementDimension Dimension { get; init; }
    public string? Relation { get; init; }
    public string? OtherLabel { get; init; }
    public double? OtherNumericValue { get; init; }
    public IReadOnlyList<RankedEntry>? Entries { get; init; }
    public IReadOnlyList<string>? Winners { get; init; }
    public IReadOnlyList<string>? Lowest { get; init; }
    public DateTimeOffset? MeasuredAt { get; init; }
    public bool IsStale { get; init; }
    public bool IsDerived { get; init; }
    public IReadOnlyList<string> SourceCapabilities { get; init; } = [];
    public IReadOnlyList<string> SourceFields { get; init; } = [];
    public string? Provenance { get; init; }
}
