using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-DIAG-002 — ExportDiagnosticLogs
/// Exports system diagnostic logs to a file for troubleshooting.
///
/// Risk: Medium — writes to file system, may expose system internals in logs.
/// Idempotent: yes.
///
/// Argument contract:
///   { "outputPath": string }         — required: file path for export
///   { "startTime": DateTimeOffset? }  — optional: start of time range
///   { "endTime": DateTimeOffset? }    — optional: end of time range
///   { "moduleFilter": string[]? }     — optional: filter by module names
///   { "format": string? }             — optional: "json" (default) or "text"
/// </summary>
public sealed class ExportDiagnosticLogsHandler : CapabilityHandlerBase<ExportDiagnosticLogsArgs>
{
    private readonly string _logDirectory;

    public ExportDiagnosticLogsHandler(string logDirectory, ILogger<ExportDiagnosticLogsHandler> logger) : base(logger)
    {
        _logDirectory = logDirectory;
    }

    protected override Task<CapabilityResult> ExecuteAsync(
        ExportDiagnosticLogsArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // No path given ("export diagnostic logs"): default to a timestamped file in
            // Documents\JARVIS Diagnostics. A relative/hinted path resolves under the profile.
            if (string.IsNullOrWhiteSpace(args.OutputPath))
            {
                var ext = string.Equals(args.Format, "text", StringComparison.OrdinalIgnoreCase) ? "txt" : "json";
                args = args with
                {
                    OutputPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "JARVIS Diagnostics",
                        $"jarvis-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}")
                };
            }
            if (!UserProfilePaths.TryResolveUnderProfile(args.OutputPath, out var normalizedPath, out var pathError))
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, pathError!));

            // Ensure output directory exists
            var directory = Path.GetDirectoryName(normalizedPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                try
                {
                    Directory.CreateDirectory(directory);
                }
                catch (Exception ex)
                {
                    return Task.FromResult(CapabilityResult.Failure(
                        CapabilityFailureCause.InsufficientPrivilege,
                        $"Cannot create output directory: {ex.Message}"));
                }
            }

            var redactedEntries = CollectLogEntries(args.StartTime, args.EndTime, args.ModuleFilter, ct);

            // Format and write logs
            var format = args.Format?.ToLowerInvariant() ?? "json";
            string content;

            if (format == "text")
            {
                content = FormatAsText(redactedEntries);
            }
            else if (format == "json")
            {
                content = FormatAsJson(redactedEntries);
            }
            else
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    $"Unsupported format '{args.Format}'. Use 'json' or 'text'."));
            }

            // Write to file
            try
            {
                using var stream = new FileStream(normalizedPath, FileMode.CreateNew, FileAccess.Write);
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.Write(content);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InsufficientPrivilege,
                    $"Access denied writing to {normalizedPath}: {ex.Message}"));
            }
            catch (IOException ex)
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.SourceLocked,
                    $"IO error writing logs: {ex.Message}"));
            }

            sw.Stop();
            Logger.LogInformation("[CAP-DIAG-002] Exported {Count} log entries to {Path}",
                redactedEntries.Count, normalizedPath);

            return Task.FromResult(CapabilityResult.Success(
                new { exportedCount = redactedEntries.Count, filePath = normalizedPath },
                sw.Elapsed));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-DIAG-002] Failed to export diagnostic logs");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                $"Log export error: {ex.Message}", sw.Elapsed));
        }
    }

    private static readonly Regex LogLine = new(
        @"^(?<time>\d{2}:\d{2}:\d{2}\.\d{3}) (?<level>TRC|DBG|INF|WRN|ERR|CRT) (?<module>[\w.]+): (?<message>.*)$",
        RegexOptions.CultureInvariant);
    private static readonly Regex EventTag = new(@"^\[(?<tag>[A-Za-z0-9_-]{1,45})\]", RegexOptions.CultureInvariant);

    private List<LogEntry> CollectLogEntries(DateTimeOffset? start, DateTimeOffset? end,
        string[]? modules, CancellationToken ct)
    {
        var entries = new List<LogEntry>();
        foreach (var path in Directory.EnumerateFiles(_logDirectory, "jarvis-????????.log").Order(StringComparer.Ordinal))
        {
            if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path)[7..], "yyyyMMdd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                new FileInfo(path).LinkTarget is not null)
                continue;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                var match = LogLine.Match(line);
                if (!match.Success || !TimeOnly.TryParseExact(match.Groups["time"].Value, "HH:mm:ss.fff",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    continue;

                var timestamp = new DateTimeOffset(day.ToDateTime(time, DateTimeKind.Local));
                var module = match.Groups["module"].Value;
                if (timestamp < start || timestamp > end ||
                    (modules is { Length: > 0 } && !modules.Any(filter =>
                        string.Equals(module, filter, StringComparison.OrdinalIgnoreCase)
                        || filter.EndsWith("." + module, StringComparison.OrdinalIgnoreCase))))
                    continue;

                // Rendered messages can contain arbitrary transcripts, URLs or credentials.
                // Export only event metadata and JARVIS's leading diagnostic tag.
                var tag = EventTag.Match(match.Groups["message"].Value);
                entries.Add(new LogEntry
                {
                    Timestamp = timestamp,
                    Level = match.Groups["level"].Value,
                    Module = module,
                    Message = tag.Success ? $"[{tag.Groups["tag"].Value}] [details redacted]" : "[details redacted]"
                });
            }
        }
        return entries;
    }

    private string FormatAsJson(List<LogEntry> entries)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        return JsonSerializer.Serialize(new
        {
            exportedAt = DateTimeOffset.UtcNow,
            entryCount = entries.Count,
            entries = entries
        }, options);
    }

    private string FormatAsText(List<LogEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# JARVIS Diagnostic Log Export");
        sb.AppendLine($"# Exported at: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss UTC}");
        sb.AppendLine($"# Entry count: {entries.Count}");
        sb.AppendLine();

        foreach (var entry in entries)
        {
            sb.AppendLine($"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] {entry.Level,-5} {entry.Module}");
            sb.AppendLine($"  {entry.Message}");
            if (entry.Data != null)
            {
                sb.AppendLine($"  Data: {JsonSerializer.Serialize(entry.Data)}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ExportDiagnosticLogs,
        Version          = SemanticVersion.V1,
        DisplayName      = "Export Diagnostic Logs",
        Description      = "Exports diagnostic logs to file for troubleshooting",
        CategoryCode     = "DIAG",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Medium,
        PermissionScope  = "DIAG.Export",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(10),
        MaxTimeout       = TimeSpan.FromSeconds(30),
        SupportsCancellation         = true,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record ExportDiagnosticLogsArgs
{
    /// <summary>Target file path for log export (required).</summary>
    public string? OutputPath { get; init; }

    /// <summary>Start of time range for log filtering (optional).</summary>
    public DateTimeOffset? StartTime { get; init; }

    /// <summary>End of time range for log filtering (optional).</summary>
    public DateTimeOffset? EndTime { get; init; }

    /// <summary>Filter logs by module names (optional).</summary>
    public string[]? ModuleFilter { get; init; }

    /// <summary>Output format: "json" (default) or "text" (optional).</summary>
    public string? Format { get; init; }
}

internal sealed class LogEntry
{
    public required DateTimeOffset Timestamp { get; init; }
    public required string Level { get; init; }
    public required string Module { get; init; }
    public required string Message { get; init; }
    public object? Data { get; init; }
}
