using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.ResultIntelligence.Grounded;

public sealed record ResultFieldDescriptor(
    string Name,
    string DisplayName,
    GroundedFieldKind Kind,
    string? Unit = null,
    MeasurementDimension Dimension = MeasurementDimension.None,
    string? ItemLabelField = null,
    IReadOnlyList<ResultFieldDescriptor>? ItemFields = null,
    IReadOnlyList<ResultFieldDescriptor>? ObjectFields = null,
    int MaxTextLength = 500,
    bool AllowSnapshot = true);

public sealed record MetricSample(
    string Label,
    double Value,
    string? Unit,
    MeasurementDimension Dimension,
    string SourceField);

public sealed record RankingDescriptor(
    string ListField,
    string MetricField,
    string ItemLabelField,
    bool Descending,
    string MetricDisplayName,
    string? MetricUnit,
    MeasurementDimension Dimension);

/// <summary>
/// Explicit, default-deny description of one read-only capability result: which fields may
/// be grounded, with which types/units, at which privacy tier, and how its list can be ranked.
/// </summary>
public sealed record ResultCapabilityDescriptor
{
    public required CapabilityId CapabilityId { get; init; }
    public required string DisplayName { get; init; }
    public PrivacyTier Sensitivity { get; init; } = PrivacyTier.Internal;
    public bool IsReadOnly { get; init; } = true;
    public bool CollectPayload { get; init; } = true;
    public IReadOnlyList<ResultFieldDescriptor> Fields { get; init; } = [];
    public string? TimestampField { get; init; }
    public RankingDescriptor? DefaultRanking { get; init; }
    public Func<GroundedResult, MetricSample?>? PrimaryMetric { get; init; }
}

internal static class GroundMetrics
{
    internal static double? Number(GroundedResult result, string field)
    {
        var value = result.Field(field);
        return value is { Kind: GroundedFieldKind.Number, Number: { } n } && double.IsFinite(n) ? n : null;
    }

    internal static MetricSample? NumericSample(GroundedResult result, string field, string label, string? unit, MeasurementDimension dimension)
    {
        var number = Number(result, field);
        return number is null ? null : new MetricSample(label, number.Value, unit, dimension, field);
    }

    internal static MetricSample? MemoryUsagePercent(GroundedResult result)
    {
        var used = Number(result, "ramUsedMb");
        var total = Number(result, "ramTotalMb");
        if (used is null || total is null || total <= 0 || used < 0 || used > total) return null;
        return new MetricSample("RAM usage", Math.Round(used.Value / total.Value * 100.0, 2), "%", MeasurementDimension.Percent, "ramUsedMb/ramTotalMb");
    }
}

/// <summary>Built-in descriptor allowlist for the read-only capabilities whose payload shape is known.</summary>
public static class BuiltInResultDescriptors
{
    private static readonly ResultFieldDescriptor[] BatteryFields =
    [
        new("isPresent", "Battery present", GroundedFieldKind.Boolean),
        new("chargePercent", "Battery charge", GroundedFieldKind.Number, "%", MeasurementDimension.Percent),
        new("isCharging", "Charging", GroundedFieldKind.Boolean),
        new("isOnAcPower", "On AC power", GroundedFieldKind.Boolean),
    ];

    private static readonly ResultFieldDescriptor[] DriveFields =
    [
        new("name", "Drive", GroundedFieldKind.Text, MaxTextLength: 32),
        new("totalGb", "Total", GroundedFieldKind.Number, "GB", MeasurementDimension.Size),
        new("freeGb", "Free", GroundedFieldKind.Number, "GB", MeasurementDimension.Size),
        new("usedGb", "Used space", GroundedFieldKind.Number, "GB", MeasurementDimension.Size),
        new("usedPercent", "Used", GroundedFieldKind.Number, "%", MeasurementDimension.Percent),
    ];

    private static readonly ResultFieldDescriptor[] ProcessFields =
    [
        new("pid", "PID", GroundedFieldKind.Number, null, MeasurementDimension.Count),
        new("name", "Process", GroundedFieldKind.Text, MaxTextLength: 120),
        new("memoryMb", "Memory", GroundedFieldKind.Number, "MB", MeasurementDimension.Size),
        new("cpuTimeSeconds", "CPU time", GroundedFieldKind.Number, "s", MeasurementDimension.TimeDuration),
    ];

    public static IReadOnlyList<ResultCapabilityDescriptor> All { get; } =
    [
        new()
        {
            CapabilityId = CapabilityId.GetCpuInfo,
            DisplayName = "CPU info",
            Sensitivity = PrivacyTier.Internal,
            Fields =
            [
                new("cpuUsagePercent", "CPU usage", GroundedFieldKind.Number, "%", MeasurementDimension.Percent),
            ],
            PrimaryMetric = r => GroundMetrics.NumericSample(r, "cpuUsagePercent", "CPU usage", "%", MeasurementDimension.Percent),
        },
        new()
        {
            CapabilityId = CapabilityId.GetMemoryInfo,
            DisplayName = "Memory info",
            Sensitivity = PrivacyTier.Internal,
            Fields =
            [
                new("ramUsedMb", "RAM used", GroundedFieldKind.Number, "MB", MeasurementDimension.Size),
                new("ramTotalMb", "RAM total", GroundedFieldKind.Number, "MB", MeasurementDimension.Size),
            ],
            PrimaryMetric = GroundMetrics.MemoryUsagePercent,
        },
        new()
        {
            CapabilityId = CapabilityId.GetDiskInfo,
            DisplayName = "Disk info",
            Sensitivity = PrivacyTier.Internal,
            Fields =
            [
                new("drives", "Drives", GroundedFieldKind.List, ItemLabelField: "name", ItemFields: DriveFields),
            ],
            DefaultRanking = new("drives", "freeGb", "name", Descending: true, "free storage", "GB", MeasurementDimension.Size),
        },
        new()
        {
            CapabilityId = CapabilityId.GetBatteryInfo,
            DisplayName = "Battery info",
            Sensitivity = PrivacyTier.Internal,
            Fields = BatteryFields,
            PrimaryMetric = r => GroundMetrics.NumericSample(r, "chargePercent", "Battery charge", "%", MeasurementDimension.Percent),
        },
        new()
        {
            CapabilityId = CapabilityId.ListProcesses,
            DisplayName = "Process list",
            Sensitivity = PrivacyTier.Sensitive,
            Fields =
            [
                new("processes", "Processes", GroundedFieldKind.List, ItemLabelField: "name", ItemFields: ProcessFields),
            ],
            DefaultRanking = new("processes", "memoryMb", "name", Descending: true, "memory", "MB", MeasurementDimension.Size),
        },
        new()
        {
            CapabilityId = CapabilityId.GetSystemHealthReport,
            DisplayName = "System health",
            Sensitivity = PrivacyTier.Internal,
            TimestampField = "capturedAt",
            Fields =
            [
                new("capturedAt", "Captured at", GroundedFieldKind.Timestamp),
                new("uptimeSeconds", "Uptime", GroundedFieldKind.Number, "s", MeasurementDimension.TimeDuration),
                new("cpuUsagePercent", "CPU usage", GroundedFieldKind.Number, "%", MeasurementDimension.Percent),
                new("ramUsedMb", "RAM used", GroundedFieldKind.Number, "MB", MeasurementDimension.Size),
                new("ramTotalMb", "RAM total", GroundedFieldKind.Number, "MB", MeasurementDimension.Size),
                new("drives", "Drives", GroundedFieldKind.List, ItemLabelField: "name", ItemFields: DriveFields),
                new("battery", "Battery", GroundedFieldKind.Object, ObjectFields: BatteryFields),
            ],
            PrimaryMetric = r => GroundMetrics.NumericSample(r, "cpuUsagePercent", "CPU usage", "%", MeasurementDimension.Percent),
        },
        new()
        {
            CapabilityId = CapabilityId.GetCurrentTime,
            DisplayName = "Current time",
            Sensitivity = PrivacyTier.Internal,
            Fields =
            [
                new("currentTimeUtc", "Time (UTC)", GroundedFieldKind.Text, MaxTextLength: 40),
                new("localTime12h", "Time", GroundedFieldKind.Text, MaxTextLength: 20),
                new("localTime24h", "Time (24h)", GroundedFieldKind.Text, MaxTextLength: 20),
                new("longDate", "Date", GroundedFieldKind.Text, MaxTextLength: 60),
                new("dayOfWeek", "Day", GroundedFieldKind.Text, MaxTextLength: 20),
                new("timezoneName", "Time zone", GroundedFieldKind.Text, MaxTextLength: 120),
                new("utcOffset", "UTC offset", GroundedFieldKind.Text, MaxTextLength: 12),
                new("requestedZone", "Requested zone", GroundedFieldKind.Text, MaxTextLength: 60),
            ],
        },
        new()
        {
            CapabilityId = CapabilityId.ReadFileContent,
            DisplayName = "File content",
            Sensitivity = PrivacyTier.CloudExcluded,
            Fields =
            [
                new("path", "Path", GroundedFieldKind.Text, MaxTextLength: 260, AllowSnapshot: false),
                new("truncated", "Truncated", GroundedFieldKind.Boolean),
                new("text", "Content", GroundedFieldKind.Text, MaxTextLength: 500, AllowSnapshot: false),
            ],
        },
    ];

    public static IReadOnlyList<ResultCapabilityDescriptor> NeverCollectedPrivacyCritical { get; } =
    [
        new() { CapabilityId = CapabilityId.RecallMemory, DisplayName = "Memory recall", Sensitivity = PrivacyTier.PrivacyCritical, CollectPayload = false },
        new() { CapabilityId = CapabilityId.GetConfigValue, DisplayName = "Config value", Sensitivity = PrivacyTier.PrivacyCritical, CollectPayload = false },
        new() { CapabilityId = CapabilityId.ListReminders, DisplayName = "Reminder list", Sensitivity = PrivacyTier.PrivacyCritical, CollectPayload = false },
        new() { CapabilityId = CapabilityId.GetReminder, DisplayName = "Reminder", Sensitivity = PrivacyTier.PrivacyCritical, CollectPayload = false },
        new() { CapabilityId = CapabilityId.ListWorkflows, DisplayName = "Workflow list", Sensitivity = PrivacyTier.Sensitive, CollectPayload = false },
    ];
}
