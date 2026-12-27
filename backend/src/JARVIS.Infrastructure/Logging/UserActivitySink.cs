using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;

namespace JARVIS.Infrastructure.Logging;

/// <summary>
/// User Activity sink — human-readable, GUI-visible log.
/// ADR-034: "what did the assistant just do and why".
/// Entries are published as ShellStatus updates and stored for the settings/history view.
/// </summary>
public interface IUserActivitySink
{
    void RecordActivity(UserActivityEntry entry);
    IReadOnlyList<UserActivityEntry> GetRecent(int count = 50);
}

public sealed record UserActivityEntry
{
    public required string Message { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public string? DataSummary { get; init; }
}

public sealed class InMemoryUserActivitySink : IUserActivitySink
{
    private readonly LinkedList<UserActivityEntry> _entries = new();
    private readonly Lock _lock = new();
    private readonly int _maxEntries;
    private readonly IEventBus _eventBus;

    public InMemoryUserActivitySink(IEventBus eventBus, int maxEntries = 500)
    {
        _eventBus = eventBus;
        _maxEntries = maxEntries;
    }

    public void RecordActivity(UserActivityEntry entry)
    {
        lock (_lock)
        {
            _entries.AddFirst(entry);
            if (_entries.Count > _maxEntries)
                _entries.RemoveLast();
        }
    }

    public IReadOnlyList<UserActivityEntry> GetRecent(int count = 50)
    {
        lock (_lock)
        {
            return _entries.Take(count).ToList();
        }
    }
}
