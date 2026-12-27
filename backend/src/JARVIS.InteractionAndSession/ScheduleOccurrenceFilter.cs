using JARVIS.Contracts.Events;

namespace JARVIS.InteractionAndSession;

/// <summary>Per-consumer duplicate detection for the most recent scheduled occurrences.</summary>
public sealed class ScheduleOccurrenceFilter
{
    private const int RetainedOccurrences = 4096;
    private readonly Lock _gate = new();
    private readonly HashSet<(Guid ScheduleId, DateTimeOffset Due)> _seen = [];
    private readonly Queue<(Guid ScheduleId, DateTimeOffset Due)> _order = new();

    public bool TryAccept(ScheduleTriggered occurrence)
    {
        var key = (occurrence.ScheduleId, occurrence.ScheduledTime);
        lock (_gate)
        {
            if (!_seen.Add(key)) return false;
            _order.Enqueue(key);
            if (_order.Count > RetainedOccurrences) _seen.Remove(_order.Dequeue());
            return true;
        }
    }
}
