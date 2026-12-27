using System.Text.Json;
using System.Threading.Channels;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Database;

/// <summary>Durable audit intake with ordered, event-ID-deduplicated SQLite replay.</summary>
public sealed class SqliteAuditRepository : IAuditSink, IDisposable
{
    private sealed record JournalEntry(Guid EventId, AuditEntry Entry);
    private readonly JarvisDatabase _db;
    private readonly string _recoveryPath;
    private readonly ILogger<SqliteAuditRepository> _logger;
    private readonly Lock _gate = new();
    private readonly OrderedDictionary<Guid, AuditEntry> _pending = new();
    private readonly Channel<TaskCompletionSource?> _queue = Channel.CreateUnbounded<TaskCompletionSource?>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly FileStream _ownership;
    private readonly Task _writer;
    private bool _retainDamagedJournal;
    private bool _disposed;
    private bool _wakeQueued;
    private int _commitsSinceCompaction;

    public SqliteAuditRepository(JarvisDatabase db, string recoveryPath, ILogger<SqliteAuditRepository> logger)
    {
        _db = db;
        _recoveryPath = recoveryPath;
        _logger = logger;
        // Two hosts sharing a data directory must not compact the same journal.
        _ownership = new FileStream(recoveryPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        try
        {
            LoadJournal();
            _writer = Task.Run(WriteLoopAsync);
        }
        catch
        {
            _ownership.Dispose();
            throw;
        }
    }

    public void Write(AuditEntry entry) => WriteWithDedup(entry, Guid.NewGuid());

    public void WriteWithDedup(AuditEntry entry, Guid eventId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pending.ContainsKey(eventId)) return;
            try
            {
                AppendDurably(new JournalEntry(eventId, entry));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogCritical(ex, "Could not durably accept audit entry {EventCode}/{EventId}", entry.EventCode, eventId);
                throw new IOException("The audit journal could not accept this entry.", ex);
            }

            _pending.Add(eventId, entry);
            if (!_wakeQueued)
                _wakeQueued = _queue.Writer.TryWrite(null);
        }
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _queue.Writer.TryWrite(barrier) ? barrier.Task : _writer;
        await pending.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await ReplayPendingAsync();
            await foreach (var barrier in _queue.Reader.ReadAllAsync())
            {
                if (barrier is null)
                {
                    lock (_gate) _wakeQueued = false;
                }
                await ReplayPendingAsync();
                if (barrier is not null)
                {
                    CompactIfNeeded(force: true);
                    barrier.SetResult();
                }
            }
            CompactIfNeeded(force: true);
        }
        finally
        {
            _ownership.Dispose();
        }
    }

    private async Task ReplayPendingAsync()
    {
        KeyValuePair<Guid, AuditEntry>[] batch;
        lock (_gate) batch = _pending.ToArray();
        foreach (var (eventId, audit) in batch)
        {
            try
            {
                await _db.ExecuteWriteAsync(async conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO audit_log
                            (event_id, event_code, correlation_id, actor_module,
                             capability_id, outcome, detail, is_security_relevant, recorded_at)
                        VALUES
                            (@eid, @code, @corr, @actor, @cap, @outcome, @detail, @sec, @at)
                        ON CONFLICT(event_id) DO NOTHING
                        """;
                    cmd.Parameters.AddWithValue("@eid", eventId.ToString());
                    cmd.Parameters.AddWithValue("@code", audit.EventCode);
                    cmd.Parameters.AddWithValue("@corr", audit.CorrelationId.ToString());
                    cmd.Parameters.AddWithValue("@actor", audit.ActorModuleIdentity);
                    cmd.Parameters.AddWithValue("@cap", (object?)audit.CapabilityId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@outcome", (object?)audit.Outcome ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@detail", (object?)audit.Detail ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@sec", audit.IsSecurityRelevant ? 1 : 0);
                    cmd.Parameters.AddWithValue("@at", audit.Timestamp.ToString("O"));
                    await cmd.ExecuteNonQueryAsync();
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Audit event {EventId} stays in the durable journal pending SQLite replay", eventId);
                break;
            }

            lock (_gate)
            {
                _pending.Remove(eventId);
                _commitsSinceCompaction++;
            }
        }
        CompactIfNeeded(force: false);
    }

    private void LoadJournal()
    {
        if (!File.Exists(_recoveryPath)) return;
        var lineNumber = 0;
        foreach (var line in File.ReadLines(_recoveryPath))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("eventId", out var id) &&
                    id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var eventId) &&
                    document.RootElement.TryGetProperty("entry", out var entry) &&
                    entry.Deserialize<AuditEntry>() is { EventCode.Length: > 0, ActorModuleIdentity.Length: > 0 } audit)
                {
                    _pending.TryAdd(eventId, audit);
                    continue;
                }
            }
            catch (JsonException) { }
            _retainDamagedJournal = true;
            _logger.LogCritical("Invalid audit record on journal line {Line}. Original journal retained.", lineNumber);
        }
    }

    private void AppendDurably(JournalEntry entry)
    {
        using var stream = new FileStream(_recoveryPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }
        using var writer = new StreamWriter(stream);
        WriteRecord(writer, entry);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private static void WriteRecord(StreamWriter writer, JournalEntry entry)
    {
        // Keep the existing recovery format, including AuditEntry property casing.
        writer.WriteLine(JsonSerializer.Serialize(new { eventId = entry.EventId, entry = entry.Entry }));
    }

    private void CompactIfNeeded(bool force)
    {
        lock (_gate)
        {
            if (_retainDamagedJournal || _commitsSinceCompaction == 0 ||
                (!force && _commitsSinceCompaction < 256)) return;

            var tempPath = _recoveryPath + ".compacting";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream))
                {
                    foreach (var (eventId, entry) in _pending) WriteRecord(writer, new JournalEntry(eventId, entry));
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }
                File.Move(tempPath, _recoveryPath, overwrite: true);
                _commitsSinceCompaction = 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Audit journal compaction failed. Original records were retained.");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _queue.Writer.TryComplete();
        }
        if (!_writer.Wait(TimeSpan.FromSeconds(5)))
            _logger.LogWarning("SQLite audit replay did not finish before shutdown. Pending entries remain in the journal.");
    }
}
