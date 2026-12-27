using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;

namespace JARVIS.ResultIntelligence.Context;

public enum SnapshotKind
{
    MeasurementSet,
    ComputedAnswer,
    AssistantResponse
}

/// <summary>
/// Bounded, in-memory, session-scoped snapshot of an earlier grounded result or answer.
/// Never persisted to disk or permanent memory. Cloud-excluded and privacy-critical payloads
/// are stored as metadata only (no field values, no file text).
/// </summary>
public sealed record ResultSnapshot
{
    public required Guid SessionId { get; init; }
    public required string SnapshotId { get; init; }
    public required DateTimeOffset CapturedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required SnapshotKind Kind { get; init; }
    public IReadOnlyList<GroundedResult> Results { get; init; } = [];
    public IReadOnlyList<ComputedFact> Facts { get; init; } = [];
    public string? AssistantText { get; init; }
    public PrivacyTier Sensitivity { get; init; }
    public IReadOnlyList<CapabilityId> CapabilityIds { get; init; } = [];
    public long EstimatedBytes { get; init; }
}

public sealed class RecentResultStore
{
    private sealed record SessionBucket(Queue<ResultSnapshot> Snapshots, DateTimeOffset LastAccess);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, SessionBucket> _sessions = new();
    private readonly ResultReasoningOptions _options;
    private readonly TimeProvider _time;
    private long _estimatedBytes;

    public RecentResultStore(ResultReasoningOptions options, TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    public int SessionCount { get { lock (_gate) return _sessions.Count; } }
    public int SnapshotCount { get { lock (_gate) return _sessions.Values.Sum(s => s.Snapshots.Count); } }
    public long EstimatedBytes { get { lock (_gate) return _estimatedBytes; } }

    public ResultSnapshot CreateSnapshot(
        Guid sessionId,
        IReadOnlyList<GroundedResult> results,
        IReadOnlyList<ComputedFact> facts,
        string? assistantText,
        DateTimeOffset now,
        SnapshotKind kind = SnapshotKind.MeasurementSet)
    {
        var sanitizedResults = results.Select(SanitizeForSnapshot).ToList();
        var sanitizedFacts = facts.Where(f => IsFactSnapshotSafe(f, results)).Select(SanitizeFact).ToList();
        var text = assistantText is { Length: > 0 }
            ? (assistantText.Length > _options.MaxTextLength * 4 ? assistantText[..(_options.MaxTextLength * 4)] : assistantText)
            : null;
        var sensitivity = sanitizedResults.Count > 0 ? sanitizedResults.Max(r => r.Sensitivity) : PrivacyTier.Internal;
        var snapshot = new ResultSnapshot
        {
            SessionId = sessionId,
            SnapshotId = Guid.NewGuid().ToString("N"),
            CapturedAt = now,
            ExpiresAt = now + _options.SnapshotTtl,
            Kind = kind,
            Results = sanitizedResults,
            Facts = sanitizedFacts,
            AssistantText = text,
            Sensitivity = sensitivity,
            CapabilityIds = sanitizedResults.Select(r => r.CapabilityId).Distinct().ToList(),
        };
        return snapshot with { EstimatedBytes = EstimateBytes(snapshot) };
    }

    public void Store(ResultSnapshot snapshot, DateTimeOffset? now = null)
    {
        var at = now ?? _time.GetUtcNow();
        if (snapshot.SessionId == Guid.Empty || snapshot.Results.Count == 0 && snapshot.Facts.Count == 0 && snapshot.AssistantText is null)
            return;
        lock (_gate)
        {
            EvictExpiredLocked(at);
            if (!_sessions.TryGetValue(snapshot.SessionId, out var bucket))
            {
                if (_sessions.Count >= _options.MaxSnapshotSessions)
                    EvictOldestSessionLocked();
                bucket = new SessionBucket(new Queue<ResultSnapshot>(), at);
                _sessions[snapshot.SessionId] = bucket;
            }
            bucket.Snapshots.Enqueue(snapshot);
            _estimatedBytes += snapshot.EstimatedBytes;
            while (bucket.Snapshots.Count > _options.MaxSnapshotsPerSession)
            {
                var removed = bucket.Snapshots.Dequeue();
                _estimatedBytes -= removed.EstimatedBytes;
            }
            _sessions[snapshot.SessionId] = bucket with { LastAccess = at };
        }
    }

    public bool TryGetLatest(Guid sessionId, DateTimeOffset? now, out ResultSnapshot snapshot)
    {
        var at = now ?? _time.GetUtcNow();
        snapshot = default!;
        if (sessionId == Guid.Empty) return false;
        lock (_gate)
        {
            EvictExpiredLocked(at);
            if (!_sessions.TryGetValue(sessionId, out var bucket) || bucket.Snapshots.Count == 0) return false;
            snapshot = bucket.Snapshots.Last();
            _sessions[sessionId] = bucket with { LastAccess = at };
            return true;
        }
    }

    public int RemoveSession(Guid sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var bucket)) return 0;
            foreach (var s in bucket.Snapshots) _estimatedBytes -= s.EstimatedBytes;
            var count = bucket.Snapshots.Count;
            _sessions.Remove(sessionId);
            return count;
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            _sessions.Clear();
            _estimatedBytes = 0;
        }
    }

    private void EvictExpiredLocked(DateTimeOffset now)
    {
        foreach (var id in _sessions.Keys.ToList())
        {
            var bucket = _sessions[id];
            while (bucket.Snapshots.Count > 0 && bucket.Snapshots.Peek().ExpiresAt <= now)
            {
                var removed = bucket.Snapshots.Dequeue();
                _estimatedBytes -= removed.EstimatedBytes;
            }
            if (bucket.Snapshots.Count == 0) _sessions.Remove(id);
        }
    }

    private void EvictOldestSessionLocked()
    {
        if (_sessions.Count == 0) return;
        var oldest = _sessions.OrderBy(kv => kv.Value.LastAccess).First().Key;
        foreach (var s in _sessions[oldest].Snapshots) _estimatedBytes -= s.EstimatedBytes;
        _sessions.Remove(oldest);
    }

    private static GroundedResult SanitizeForSnapshot(GroundedResult result)
    {
        // Cloud-excluded and privacy-critical results keep only metadata; payload is never stored.
        if (result.Sensitivity > PrivacyTier.Sensitive)
        {
            return result with
            {
                Fields = [],
                MissingInformation = [],
                PayloadCollected = false,
                ExclusionReason = "payload excluded from session snapshot by privacy policy",
            };
        }
        var fields = result.Fields
            .Where(f => f.AllowSnapshot)
            .Select(SanitizeField)
            .ToList();
        return result with { Fields = fields };
    }

    private static GroundedFieldValue SanitizeField(GroundedFieldValue field) => field.Kind switch
    {
        GroundedFieldKind.List when field.Rows is not null => field with
        {
            Rows = field.Rows.Select(r => r with { Fields = r.Fields.Where(kv => kv.Value.AllowSnapshot).ToDictionary(kv => kv.Key, kv => SanitizeField(kv.Value)) }).ToList()
        },
        GroundedFieldKind.Object when field.ObjectFields is not null => field with
        {
            ObjectFields = field.ObjectFields.Where(f => f.AllowSnapshot).Select(SanitizeField).ToList()
        },
        _ => field
    };

    private static bool IsFactSnapshotSafe(ComputedFact fact, IReadOnlyList<GroundedResult> results)
    {
        foreach (var capability in fact.SourceCapabilities)
        {
            var source = results.FirstOrDefault(r => string.Equals(r.CapabilityId.Value, capability, StringComparison.OrdinalIgnoreCase));
            if (source is not null && source.Sensitivity > PrivacyTier.Sensitive) return false;
        }
        return true;
    }

    private static ComputedFact SanitizeFact(ComputedFact fact) => fact with { Entries = fact.Entries?.Take(16).ToList() };

    private static long EstimateBytes(ResultSnapshot snapshot)
    {
        long bytes = 512;
        foreach (var result in snapshot.Results)
        {
            bytes += 256;
            foreach (var field in result.Fields)
                bytes += EstimateField(field);
        }
        foreach (var fact in snapshot.Facts)
            bytes += 256 + (fact.TextValue?.Length ?? 0) * 2;
        bytes += (snapshot.AssistantText?.Length ?? 0) * 2;
        return bytes;
    }

    private static long EstimateField(GroundedFieldValue field)
    {
        long bytes = 128 + (field.Text?.Length ?? 0) * 2;
        if (field.Rows is not null)
            foreach (var row in field.Rows)
            {
                bytes += 96;
                foreach (var child in row.Fields.Values) bytes += EstimateField(child);
            }
        if (field.ObjectFields is not null)
            foreach (var child in field.ObjectFields) bytes += EstimateField(child);
        return bytes;
    }
}
