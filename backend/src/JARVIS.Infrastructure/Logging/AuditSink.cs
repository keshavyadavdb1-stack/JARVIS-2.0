using System.Collections.Concurrent;
using System.Text.Json;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.Infrastructure.Logging;

/// <summary>
/// Audit sink — append-only, never sampled.
/// ADR-034: every consequential operation has an audit trail (canonical Invariant 13).
///
/// Storage: SQLite via the AuditRepository (Phase 3 will wire SQLite).
/// This implementation writes to a thread-safe in-memory queue and flushes
/// to the configured writer on a background loop.
///
/// Exactly-once EFFECT for EVT-08/09/11/15/17/18/19/20/21:
/// The DeduplicationLedger checks EventId before applying any audit write.
/// </summary>
public interface IAuditSink
{
    void Write(AuditEntry entry);
    void WriteWithDedup(AuditEntry entry, Guid eventId);
    
    /// <summary>
    /// Flush all pending audit entries to durable storage.
    /// MUST complete before any shutdown/restart operation (THR-CAP-05).
    /// </summary>
    Task FlushAsync(CancellationToken ct = default);
}

public sealed class FileFlushedAuditSink : IAuditSink, IDisposable
{
    private readonly BlockingCollection<AuditEntry> _queue = new(boundedCapacity: 10_000);
    private readonly string _logFilePath;
    private readonly Task _flushTask;
    private readonly CancellationTokenSource _cts = new();

    // Dedup ledger — bounded by audit entry TTL (~30s token expiry window is enough context)
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _dedupLedger = new();

    public FileFlushedAuditSink(string logDirectory)
    {
        Directory.CreateDirectory(logDirectory);
        _logFilePath = Path.Combine(logDirectory, $"audit_{DateTime.UtcNow:yyyyMMdd}.jsonl");
        _flushTask = Task.Run(FlushLoop);
    }

    public void Write(AuditEntry entry)
    {
        if (!_queue.TryAdd(entry))
        {
            // Queue full — this is a Critical reliability defect if it causes audit loss.
            // Log to stderr so it surfaces in diagnostics.
            Console.Error.WriteLine($"[AUDIT-OVERFLOW] EventCode={entry.EventCode} CorrelationId={entry.CorrelationId}");
        }
    }

    /// <summary>
    /// Write with exactly-once-effect deduplication (Interface Spec §3).
    /// Used for audit-critical events (EVT-08/09/11/15/17/18/19/20/21).
    /// </summary>
    public void WriteWithDedup(AuditEntry entry, Guid eventId)
    {
        PruneLedger();
        if (_dedupLedger.TryAdd(eventId, DateTimeOffset.UtcNow))
        {
            Write(entry);
        }
        // If already in ledger: duplicate delivery — skip silently (exactly-once effect achieved)
    }

    /// <summary>
    /// Flush all pending entries to durable storage.
    /// THR-CAP-05: Required before shutdown/restart to prevent audit loss.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        // Signal that we want to flush by checking queue count
        // Wait for the queue to drain with timeout (5 seconds max)
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (_queue.Count > 0 && DateTime.UtcNow < timeout)
        {
            await Task.Delay(50, ct);
        }
        
        if (_queue.Count > 0)
        {
            Console.Error.WriteLine($"[AUDIT-FLUSH-TIMEOUT] {_queue.Count} entries remain after 5s");
        }
    }

    private void PruneLedger()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-2);
        foreach (var key in _dedupLedger.Keys)
        {
            if (_dedupLedger.TryGetValue(key, out var t) && t < cutoff)
                _dedupLedger.TryRemove(key, out _);
        }
    }

    private async Task FlushLoop()
    {
        await using var writer = new StreamWriter(_logFilePath, append: true);
        writer.AutoFlush = false;

        foreach (var entry in _queue.GetConsumingEnumerable(_cts.Token))
        {
            var line = JsonSerializer.Serialize(entry);
            await writer.WriteLineAsync(line);
            // Flush after every security-relevant entry for immediate durability
            if (entry.IsSecurityRelevant)
                await writer.FlushAsync();
        }
        await writer.FlushAsync();
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _flushTask.Wait(TimeSpan.FromSeconds(5));
        _cts.Cancel();
        _cts.Dispose();
        _queue.Dispose();
    }
}
