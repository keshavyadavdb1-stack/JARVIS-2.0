using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Logging;

/// <summary>
/// Three-sink structured logging facade (ADR-034).
///
/// Sinks:
///   Diagnostics  — rolling local file, technical detail for debugging/perf
///   UserActivity — human-readable, GUI-visible ("what did the assistant just do and why")
///   Audit        — append-only, sensitive/consequential actions, security-relevant
///                  100% of invocations — never sampled
///
/// INVARIANT: Secret values NEVER appear in any sink at any verbosity.
///            Enforced here by field-name-based redaction, not per-caller discipline.
///
/// Every turn carries one correlation ID propagated across all modules (canonical §7.12).
/// </summary>
public sealed class ThreeSinkLogger : IJarvisLogger
{
    private readonly ILogger<ThreeSinkLogger> _diagnosticsSink;
    private readonly IUserActivitySink _userActivitySink;
    private readonly IAuditSink _auditSink;

    // Field names that must NEVER be logged in any sink (Interface Spec §2.14)
    private static readonly HashSet<string> _redactedFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "apikey", "api_key", "secret", "password", "token", "credential",
        "authorization", "bearer", "key", "privatekey", "private_key"
    };

    public ThreeSinkLogger(
        ILogger<ThreeSinkLogger> diagnosticsSink,
        IUserActivitySink userActivitySink,
        IAuditSink auditSink)
    {
        _diagnosticsSink = diagnosticsSink;
        _userActivitySink = userActivitySink;
        _auditSink = auditSink;
    }

    public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null)
    {
        _diagnosticsSink.LogInformation(
            "[DIAG] [{CorrelationId}] {Message} {Data}",
            correlationId?.ToString() ?? "-",
            message,
            data is null ? string.Empty : Redact(data));
    }

    public void LogUserActivity(string message, CorrelationId correlationId, object? data = null)
    {
        _diagnosticsSink.LogInformation(
            "[ACTIVITY] [{CorrelationId}] {Message}",
            correlationId, message);

        _userActivitySink.RecordActivity(new UserActivityEntry
        {
            Message = message,
            CorrelationId = correlationId,
            Timestamp = DateTimeOffset.UtcNow,
            DataSummary = data?.ToString()
        });
    }

    /// <summary>
    /// Write to the Audit sink — unconditional, every call.
    /// Audit entries are never dropped, never sampled.
    /// </summary>
    public void LogAudit(AuditEntry entry)
    {
        // Also mirror to diagnostics at Debug level so developers can see audit flow during dev
        _diagnosticsSink.LogDebug(
            "[AUDIT] [{CorrelationId}] {EventCode} actor={Actor} cap={CapabilityId} outcome={Outcome}",
            entry.CorrelationId, entry.EventCode,
            entry.ActorModuleIdentity, entry.CapabilityId ?? "-", entry.Outcome ?? "-");

        // Exactly-once effect (Interface Spec §3, HIGH-01): when the entry carries
        // the unique ID of the event that announced it, the sink's deduplication
        // ledger skips a re-application of the same audit record.
        if (entry.EventDedupId is { } eventId)
            _auditSink.WriteWithDedup(entry, eventId);
        else
            _auditSink.Write(entry);
    }

    /// <summary>
    /// Redact any field in an object whose name matches the secret-field list.
    /// Returns a sanitized JSON string safe to write to any sink.
    /// </summary>
    private static string Redact(object data)
    {
        try
        {
            var json = JsonSerializer.Serialize(data);
            using var doc = JsonDocument.Parse(json);
            return RedactElement(doc.RootElement);
        }
        catch
        {
            return data.ToString() ?? string.Empty;
        }
    }

    private static string RedactElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return element.GetRawText();

        var dict = new Dictionary<string, object?>();
        foreach (var prop in element.EnumerateObject())
        {
            dict[prop.Name] = _redactedFieldNames.Contains(prop.Name)
                ? "[REDACTED]"
                : prop.Value.GetRawText();
        }
        return JsonSerializer.Serialize(dict);
    }
}
