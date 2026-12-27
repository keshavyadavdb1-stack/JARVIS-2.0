using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class LocalResultEvaluatorTests
{
    private static LocalResultEvaluator Evaluator(ResultReasoningOptions? options = null) => new(options ?? new ResultReasoningOptions());

    private static MetricValue Metric(string label, double value, string? unit, MeasurementDimension dim, DateTimeOffset? at = null, bool stale = false) => new()
    {
        Label = label,
        Value = value,
        Unit = unit,
        Dimension = dim,
        SourceCapabilityId = "CAP-TEST",
        SourceField = "field",
        MeasuredAt = at ?? DevFixtures.BaseTime,
        IsStale = stale,
    };

    [Fact]
    public void Compare_CpuVsRamUsage_ReturnsDirection()
    {
        var cpu = Metric("CPU usage", 45.0, "%", MeasurementDimension.Percent);
        var ram = Metric("RAM usage", 83.01, "%", MeasurementDimension.Percent);
        Assert.Equal(ComparisonDirection.Less, Evaluator().Compare(cpu, ram).Value);
        Assert.Equal(ComparisonDirection.Greater, Evaluator().Compare(ram, cpu).Value);
        Assert.Equal(ComparisonDirection.Equal, Evaluator().Compare(cpu, Metric("CPU usage", 45.0, "%", MeasurementDimension.Percent)).Value);
    }

    [Fact]
    public void Compare_IncompatibleMeasurementTypes_Fails()
    {
        var percent = Metric("CPU usage", 45, "%", MeasurementDimension.Percent);
        var size = Metric("RAM used", 5120, "MB", MeasurementDimension.Size);
        var result = Evaluator().Compare(percent, size);
        Assert.False(result.Success);
        Assert.Equal(LocalFailureKind.IncompatibleMeasurementTypes, result.Failure);
    }

    [Fact]
    public void Compare_IncompatibleUnits_Fails()
    {
        var bad = Metric("CPU usage", 45, "s", MeasurementDimension.Percent);
        var ok = Metric("RAM usage", 50, "%", MeasurementDimension.Percent);
        var result = Evaluator().Compare(bad, ok);
        Assert.False(result.Success);
        Assert.Equal(LocalFailureKind.IncompatibleUnits, result.Failure);
    }

    [Fact]
    public void Compare_MissingOperand_Fails()
    {
        var result = Evaluator().Compare(Metric("CPU usage", 45, "%", MeasurementDimension.Percent), null);
        Assert.False(result.Success);
        Assert.Equal(LocalFailureKind.MissingOperand, result.Failure);
    }

    [Fact]
    public void Compare_InvalidNumericValue_Fails()
    {
        var nan = Metric("CPU usage", double.NaN, "%", MeasurementDimension.Percent);
        var ok = Metric("RAM usage", 50, "%", MeasurementDimension.Percent);
        var result = Evaluator().Compare(nan, ok);
        Assert.False(result.Success);
        Assert.Equal(LocalFailureKind.InvalidNumericValue, result.Failure);
    }

    [Fact]
    public void Compare_InconsistentTimestamps_Fails()
    {
        var a = Metric("CPU usage", 45, "%", MeasurementDimension.Percent, DevFixtures.BaseTime);
        var b = Metric("RAM usage", 50, "%", MeasurementDimension.Percent, DevFixtures.BaseTime.AddMinutes(-10));
        var result = Evaluator(new ResultReasoningOptions { MaxTimestampSkew = TimeSpan.FromMinutes(2) }).Compare(a, b);
        Assert.False(result.Success);
        Assert.Equal(LocalFailureKind.InconsistentTimestamps, result.Failure);
    }

    [Fact]
    public void Compare_StaleResult_OnlyFailsWhenFreshnessRequired()
    {
        var stale = Metric("CPU usage", 45, "%", MeasurementDimension.Percent, stale: true);
        var fresh = Metric("RAM usage", 50, "%", MeasurementDimension.Percent);
        Assert.True(Evaluator().Compare(stale, fresh).Success);
        var strict = Evaluator().Compare(stale, fresh, requireFresh: true);
        Assert.False(strict.Success);
        Assert.Equal(LocalFailureKind.StaleResult, strict.Failure);
    }

    [Fact]
    public void Arithmetic_DifferenceRatioPercentageAddSubtract()
    {
        var eval = Evaluator();
        var a = Metric("RAM total", 8192, "MB", MeasurementDimension.Size);
        var b = Metric("RAM used", 6800, "MB", MeasurementDimension.Size);
        Assert.Equal(1392, eval.Difference(a, b).Value, 6);
        Assert.Equal(1392, eval.Subtract(a, b).Value, 6);
        Assert.Equal(14992, eval.Add(a, b).Value, 6);
        Assert.Equal(6800.0 / 8192.0, eval.Ratio(b, a).Value, 6);
        Assert.Equal(83.0078125, eval.Percentage(b, a).Value, 4);
        var zero = Metric("zero", 0, "MB", MeasurementDimension.Size);
        var div = eval.Ratio(b, zero);
        Assert.False(div.Success);
        Assert.Equal(LocalFailureKind.DivisionByZero, div.Failure);
    }

    [Fact]
    public void UnitConversion_SizeAndPercent_CompatibleAndIncompatible()
    {
        var eval = Evaluator();
        Assert.Equal(5.0, eval.Convert(5120, "MB", "GB").Value, 6);
        Assert.Equal(5120, eval.Convert(5, "GB", "MB").Value, 6);
        Assert.Equal(60, eval.Convert(1, "min", "s").Value, 6);
        var incompatible = eval.Convert(1, "MB", "%");
        Assert.False(incompatible.Success);
        Assert.Equal(LocalFailureKind.IncompatibleMeasurementTypes, incompatible.Failure);
        var unknown = eval.Convert(1, "parsec", "MB");
        Assert.False(unknown.Success);
        Assert.Equal(LocalFailureKind.IncompatibleUnits, unknown.Failure);
    }

    [Fact]
    public void Ranking_MostFreeStorage_HandlesMixedUnitsAndOrder()
    {
        var entries = new List<RankingEntryInput>
        {
            new("C:\\", 120.5, "GB", MeasurementDimension.Size, "cap"),
            new("D:\\", 317324.8, "MB", MeasurementDimension.Size, "cap"),
            new("E:\\", 50000, "MB", MeasurementDimension.Size, "cap"),
        };
        var result = Evaluator().Rank(entries, "free storage", descending: true);
        Assert.True(result.Success);
        var outcome = result.Value!;
        Assert.Equal(new[] { "D:\\" }, outcome.Winners);
        Assert.Equal(317324.8 / 1024.0, outcome.Ordered[0].Value, 3);
        Assert.Equal("C:\\", outcome.Ordered[1].Label);
        Assert.Equal("E:\\", outcome.Ordered[2].Label);
    }

    [Fact]
    public void Ranking_Ties_ReportAllWinners()
    {
        var entries = new List<RankingEntryInput>
        {
            new("C:\\", 100, "GB", MeasurementDimension.Size, "cap"),
            new("D:\\", 100, "GB", MeasurementDimension.Size, "cap"),
            new("E:\\", 50, "GB", MeasurementDimension.Size, "cap"),
        };
        var result = Evaluator().Rank(entries, "free storage");
        Assert.True(result.Success);
        Assert.Equal(new[] { "C:\\", "D:\\" }, result.Value!.Winners);
        Assert.True(result.Value.IsTie);
    }

    [Fact]
    public void Ranking_MissingAndInvalidEntries_AreSkipped_AllInvalidFails()
    {
        var entries = new List<RankingEntryInput>
        {
            new("A", null, "GB", MeasurementDimension.Size, "cap"),
            new("B", 10, "GB", MeasurementDimension.Size, "cap"),
            new("C", double.NaN, "GB", MeasurementDimension.Size, "cap"),
        };
        var result = Evaluator().Rank(entries, "memory");
        Assert.True(result.Success);
        Assert.Equal(new[] { "B" }, result.Value!.Winners);
        Assert.Equal(2, result.Value.Skipped.Count);

        var allInvalid = Evaluator().Rank(new List<RankingEntryInput> { new("A", null, null, MeasurementDimension.None, "cap") }, "memory");
        Assert.False(allInvalid.Success);
        Assert.Equal(LocalFailureKind.MissingOperand, allInvalid.Failure);
    }

    [Fact]
    public void Ranking_IncompatibleDimensionsOrUnits_Fail()
    {
        var mixedDims = new List<RankingEntryInput>
        {
            new("A", 10, "%", MeasurementDimension.Percent, "cap"),
            new("B", 10, "MB", MeasurementDimension.Size, "cap"),
        };
        Assert.Equal(LocalFailureKind.IncompatibleMeasurementTypes, Evaluator().Rank(mixedDims, "x").Failure);

        var badUnit = new List<RankingEntryInput>
        {
            new("A", 10, "GB", MeasurementDimension.Size, "cap"),
            new("B", 10, "s", MeasurementDimension.Size, "cap"),
        };
        Assert.Equal(LocalFailureKind.IncompatibleUnits, Evaluator().Rank(badUnit, "x").Failure);
    }

    [Fact]
    public void Filter_SupportsOperators()
    {
        var entries = new List<RankingEntryInput>
        {
            new("C:\\", 120.5, "GB", MeasurementDimension.Size, "cap"),
            new("D:\\", 310.2, "GB", MeasurementDimension.Size, "cap"),
            new("E:\\", 200, "GB", MeasurementDimension.Size, "cap"),
        };
        var eval = Evaluator();
        Assert.Equal(new[] { "D:\\", "E:\\" }, eval.Filter(entries, FilterOperator.GreaterOrEqual, 200).Select(e => e.Label));
        Assert.Equal(new[] { "C:\\" }, eval.Filter(entries, FilterOperator.LessThan, 200).Select(e => e.Label));
        Assert.Equal(new[] { "D:\\" }, eval.Filter(entries, FilterOperator.Equal, 310.2).Select(e => e.Label));
    }

    [Fact]
    public void DerivedMemoryFacts_CalculateAvailableRamAndUsagePercent()
    {
        var grounder = new ResultGrounder(ResultGroundingPolicy.Default, new ResultReasoningOptions(), new FakeTimeProvider(DevFixtures.BaseTime));
        var grounded = grounder.Ground(DevFixtures.Memory(6800, 8192), DevFixtures.BaseTime);
        var facts = ResultFactBuilder.BuildMeasurementFacts([grounded], ResultGroundingPolicy.Default);

        var available = Assert.Single(facts, f => f.Label == "RAM available");
        Assert.Equal(1392, available.NumericValue);
        Assert.Equal("MB", available.Unit);
        Assert.True(available.IsDerived);
        var usage = Assert.Single(facts, f => f.Label == "RAM usage");
        Assert.Equal(83.01, usage.NumericValue!.Value, 2);
        Assert.Equal("%", usage.Unit);
    }

    [Fact]
    public void PrimaryMetrics_MapCapabilitiesToComparableDimensions()
    {
        var grounder = new ResultGrounder(ResultGroundingPolicy.Default, new ResultReasoningOptions(), new FakeTimeProvider(DevFixtures.BaseTime));
        var cpu = ResultFactBuilder.ToMetric(grounder.Ground(DevFixtures.Cpu(45), DevFixtures.BaseTime), ResultGroundingPolicy.Default)!;
        var ram = ResultFactBuilder.ToMetric(grounder.Ground(DevFixtures.Memory(6800, 8192), DevFixtures.BaseTime), ResultGroundingPolicy.Default)!;
        Assert.Equal("CPU usage", cpu.Label);
        Assert.Equal("RAM usage", ram.Label);
        Assert.Equal(MeasurementDimension.Percent, cpu.Dimension);
        Assert.Equal(MeasurementDimension.Percent, ram.Dimension);
        Assert.Equal(ComparisonDirection.Less, Evaluator().Compare(cpu, ram).Value);
    }
}
