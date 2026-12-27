using JARVIS.Contracts.Interfaces;
using JARVIS.ResultIntelligence.Grounded;

namespace JARVIS.ResultIntelligence.Reasoning;

/// <summary>Builds authoritative measurement facts and derived facts from grounded results.</summary>
public static class ResultFactBuilder
{
    public static IReadOnlyList<ComputedFact> BuildMeasurementFacts(
        IReadOnlyList<GroundedResult> results,
        ResultGroundingPolicy policy,
        string idPrefix = "m")
    {
        var facts = new List<ComputedFact>();
        var index = 0;
        foreach (var result in results)
        {
            if (!result.EligibleForReasoning) continue;
            foreach (var field in result.Fields)
            {
                if (field.Kind is GroundedFieldKind.Number or GroundedFieldKind.Boolean or GroundedFieldKind.Text or GroundedFieldKind.Timestamp)
                {
                    facts.Add(FieldFact($"{idPrefix}{index++}", result, field));
                }
                else if (field.Kind == GroundedFieldKind.Object && field.ObjectFields is { Count: > 0 } objects)
                {
                    foreach (var child in objects.Where(f => f.Kind is GroundedFieldKind.Number or GroundedFieldKind.Boolean or GroundedFieldKind.Text))
                        facts.Add(FieldFact($"{idPrefix}{index++}", result, child, $"{field.DisplayName ?? field.Name} "));
                }
            }

            var derived = DeriveFacts(result, idPrefix, index);
            facts.AddRange(derived);
            index += derived.Count;
        }
        return facts;
    }

    public static IReadOnlyList<ComputedFact> DeriveFacts(GroundedResult result, string idPrefix, int startIndex)
    {
        var derived = new List<ComputedFact>();
        if (!result.EligibleForReasoning) return derived;
        var index = startIndex;
        var id = result.CapabilityId;

        if (id == Contracts.Capabilities.CapabilityId.GetMemoryInfo || id == Contracts.Capabilities.CapabilityId.GetSystemHealthReport)
        {
            var used = result.Field("ramUsedMb");
            var total = result.Field("ramTotalMb");
            if (used is { Kind: GroundedFieldKind.Number, Number: { } usedMb } &&
                total is { Kind: GroundedFieldKind.Number, Number: { } totalMb } &&
                double.IsFinite(usedMb) && double.IsFinite(totalMb) && totalMb > 0 && usedMb >= 0 && usedMb <= totalMb)
            {
                derived.Add(new ComputedFact
                {
                    Id = $"{idPrefix}{index++}",
                    Kind = FactKind.DerivedMeasurement,
                    Label = "RAM available",
                    NumericValue = totalMb - usedMb,
                    Unit = "MB",
                    Dimension = MeasurementDimension.Size,
                    MeasuredAt = result.CapturedAt,
                    IsStale = result.IsStale,
                    IsDerived = true,
                    SourceCapabilities = [result.CapabilityId.Value],
                    SourceFields = ["ramUsedMb", "ramTotalMb"],
                    Provenance = result.ProvenanceNote,
                });
                derived.Add(new ComputedFact
                {
                    Id = $"{idPrefix}{index++}",
                    Kind = FactKind.DerivedMeasurement,
                    Label = "RAM usage",
                    NumericValue = Math.Round(usedMb / totalMb * 100.0, 2),
                    Unit = "%",
                    Dimension = MeasurementDimension.Percent,
                    MeasuredAt = result.CapturedAt,
                    IsStale = result.IsStale,
                    IsDerived = true,
                    SourceCapabilities = [result.CapabilityId.Value],
                    SourceFields = ["ramUsedMb", "ramTotalMb"],
                    Provenance = result.ProvenanceNote,
                });
            }
        }

        if (id == Contracts.Capabilities.CapabilityId.GetDiskInfo || id == Contracts.Capabilities.CapabilityId.GetSystemHealthReport)
        {
            var drives = result.Field("drives");
            if (drives is { Kind: GroundedFieldKind.List, Rows: { Count: > 0 } rows })
            {
                var freeValues = new List<double>();
                foreach (var row in rows)
                {
                    if (row.Fields.TryGetValue("freeGb", out var free) && free.Number is { } value && double.IsFinite(value) && value >= 0)
                        freeValues.Add(value);
                }
                if (freeValues.Count > 0)
                {
                    derived.Add(new ComputedFact
                    {
                        Id = $"{idPrefix}{index++}",
                        Kind = FactKind.DerivedMeasurement,
                        Label = "Total free storage across listed drives",
                        NumericValue = Math.Round(freeValues.Sum(), 2),
                        Unit = "GB",
                        Dimension = MeasurementDimension.Size,
                        MeasuredAt = result.CapturedAt,
                        IsStale = result.IsStale,
                        IsDerived = true,
                        SourceCapabilities = [result.CapabilityId.Value],
                        SourceFields = ["drives.freeGb"],
                        Provenance = result.ProvenanceNote,
                    });
                }
            }
        }
        return derived;
    }

    private static ComputedFact FieldFact(string id, GroundedResult result, GroundedFieldValue field, string labelPrefix = "")
    {
        var label = $"{labelPrefix}{field.DisplayName ?? field.Name}";
        if (field.Kind == GroundedFieldKind.Number)
        {
            return new ComputedFact
            {
                Id = id,
                Kind = FactKind.Measurement,
                Label = label,
                NumericValue = field.Number,
                Unit = field.Unit,
                Dimension = field.Dimension,
                MeasuredAt = field.Timestamp ?? result.CapturedAt,
                IsStale = result.IsStale,
                SourceCapabilities = [result.CapabilityId.Value],
                SourceFields = [field.Name],
                Provenance = result.ProvenanceNote,
            };
        }
        if (field.Kind == GroundedFieldKind.Boolean)
        {
            return new ComputedFact
            {
                Id = id,
                Kind = FactKind.Measurement,
                Label = label,
                TextValue = field.Boolean == true ? "yes" : "no",
                MeasuredAt = result.CapturedAt,
                IsStale = result.IsStale,
                SourceCapabilities = [result.CapabilityId.Value],
                SourceFields = [field.Name],
                Provenance = result.ProvenanceNote,
            };
        }
        if (field.Kind == GroundedFieldKind.Timestamp)
        {
            return new ComputedFact
            {
                Id = id,
                Kind = FactKind.Measurement,
                Label = label,
                TextValue = field.Timestamp?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"),
                MeasuredAt = field.Timestamp,
                IsStale = false,
                SourceCapabilities = [result.CapabilityId.Value],
                SourceFields = [field.Name],
                Provenance = result.ProvenanceNote,
            };
        }
        return new ComputedFact
        {
            Id = id,
            Kind = FactKind.Measurement,
            Label = label,
            TextValue = field.Text,
            MeasuredAt = result.CapturedAt,
            IsStale = result.IsStale,
            SourceCapabilities = [result.CapabilityId.Value],
            SourceFields = [field.Name],
            Provenance = result.ProvenanceNote,
        };
    }

    public static MetricValue? ToMetric(GroundedResult result, ResultGroundingPolicy policy)
    {
        if (!result.EligibleForReasoning) return null;
        if (!policy.TryGetDescriptor(result.CapabilityId, out var descriptor) || descriptor.PrimaryMetric is null) return null;
        var sample = descriptor.PrimaryMetric(result);
        if (sample is null) return null;
        return new MetricValue
        {
            Label = sample.Label,
            Value = sample.Value,
            Unit = sample.Unit,
            Dimension = sample.Dimension,
            SourceCapabilityId = result.CapabilityId.Value,
            SourceField = sample.SourceField,
            MeasuredAt = result.CapturedAt,
            IsStale = result.IsStale,
        };
    }

    public static ComputedFact MissingFallbackFact(string id, string label) => new()
    {
        Id = id,
        Kind = FactKind.Missing,
        Label = label,
        TextValue = "unavailable",
    };

    public static string DimensionLabel(MeasurementDimension dimension) => dimension switch
    {
        MeasurementDimension.Percent => "percent",
        MeasurementDimension.Size => "size",
        MeasurementDimension.TimeDuration => "duration",
        MeasurementDimension.Count => "count",
        MeasurementDimension.Ratio => "ratio",
        MeasurementDimension.Timestamp => "timestamp",
        MeasurementDimension.None => "none",
        _ => "unknown"
    };
}
