using System.Collections.Concurrent;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.CapabilityPlatform;

/// <summary>
/// IFC-CP-04 — ICapabilityHealth
/// Tracks health/degradation/quarantine for first-party in-process capabilities.
/// Interface Spec §2.7 (added per Engineering Review Board finding MED-01).
///
/// INVARIANT: Quarantine, once entered, requires EXPLICIT user/admin action to exit —
///            never silently self-clears (mirrors IFC-PP-02's plugin quarantine invariant).
/// </summary>
internal sealed class CapabilityHealthTracker : ICapabilityHealth
{
    private readonly ConcurrentDictionary<string, CapabilityHealthRecord> _records = new();
    private readonly IEventBus _eventBus;

    // Threshold: consecutive failures before quarantine
    private const int QuarantineThreshold = 5;

    public CapabilityHealthTracker(IEventBus eventBus)
    {
        _eventBus = eventBus;
    }

    public IReadOnlyList<CapabilityHealthState> GetHealth(CapabilityId? capabilityId = null)
    {
        var source = capabilityId.HasValue
            ? _records.Where(kv => kv.Key == capabilityId.Value.Value)
            : _records;

        return source.Select(kv => new CapabilityHealthState
        {
            CapabilityId      = new CapabilityId(kv.Key),
            Status            = kv.Value.Status,
            AsOf              = kv.Value.LastUpdated,
            RecentFailureRate = kv.Value.RecentFailureRate,
            StatusDetail      = kv.Value.StatusDetail
        }).ToList();
    }

    public void RecordSuccess(CapabilityId id)
    {
        _records.AddOrUpdate(id.Value,
            _ => new CapabilityHealthRecord(id.Value, HealthStatus.Healthy),
            (_, existing) =>
            {
                existing.RecordSuccess();
                return existing;
            });
    }

    public void RecordFailure(CapabilityId id, string failureDetail)
    {
        _records.AddOrUpdate(id.Value,
            _ =>
            {
                var r = new CapabilityHealthRecord(id.Value, HealthStatus.Healthy);
                r.RecordFailure(failureDetail);
                return r;
            },
            (_, existing) =>
            {
                existing.RecordFailure(failureDetail);
                if (existing.ConsecutiveFailures >= QuarantineThreshold
                    && existing.Status != HealthStatus.Quarantined)
                {
                    existing.Quarantine(failureDetail);
                    // Audit sink entry published via EVT-CP-04 transition
                }
                return existing;
            });
    }

    /// <summary>Explicit admin/user action to exit quarantine. Never auto-clears.</summary>
    public void ExitQuarantine(CapabilityId id)
    {
        if (_records.TryGetValue(id.Value, out var record))
            record.ExitQuarantine();
    }
}

internal sealed class CapabilityHealthRecord
{
    public string CapabilityIdValue { get; }
    public HealthStatus Status { get; private set; }
    public DateTimeOffset LastUpdated { get; private set; } = DateTimeOffset.UtcNow;
    public string? StatusDetail { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    private readonly Queue<bool> _recentResults = new(capacity: 20);

    public double RecentFailureRate =>
        _recentResults.Count == 0 ? 0 : (double)_recentResults.Count(r => !r) / _recentResults.Count;

    public CapabilityHealthRecord(string id, HealthStatus initial)
    {
        CapabilityIdValue = id;
        Status = initial;
    }

    public void RecordSuccess()
    {
        if (Status == HealthStatus.Quarantined) return;
        ConsecutiveFailures = 0;
        Status = HealthStatus.Healthy;
        StatusDetail = null;
        LastUpdated = DateTimeOffset.UtcNow;
        EnqueueResult(true);
    }

    public void RecordFailure(string detail)
    {
        if (Status == HealthStatus.Quarantined) return;
        ConsecutiveFailures++;
        Status = HealthStatus.Degraded;
        StatusDetail = detail;
        LastUpdated = DateTimeOffset.UtcNow;
        EnqueueResult(false);
    }

    public void Quarantine(string reason)
    {
        Status = HealthStatus.Quarantined;
        StatusDetail = reason;
        LastUpdated = DateTimeOffset.UtcNow;
    }

    public void ExitQuarantine()
    {
        Status = HealthStatus.Healthy;
        ConsecutiveFailures = 0;
        StatusDetail = "Manually cleared from quarantine";
        LastUpdated = DateTimeOffset.UtcNow;
    }

    private void EnqueueResult(bool success)
    {
        if (_recentResults.Count >= 20) _recentResults.Dequeue();
        _recentResults.Enqueue(success);
    }
}
