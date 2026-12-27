using JARVIS.Contracts.Events;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Short-term working memory — a bounded ring buffer scoped to the current process lifetime.
/// Stores the last N turns (default 20) for immediate context access.
///
/// The buffer starts empty each time the process starts. Durable records are queried separately.
///
/// Thread-safe: multiple turns can push simultaneously from different sessions.
/// </summary>
public sealed class WorkingMemory : IDisposable, ISessionFactTopics
{
    private readonly LinkedList<WorkingMemoryEntry> _entries = new();
    private readonly Lock _lock = new();
    private readonly int _capacity;

    private readonly IDisposable? _sessionClosed;

    public WorkingMemory(int capacity = 20, IEventBus? events = null)
    {
        _capacity = capacity;
        _sessionClosed = events?.Subscribe<SessionClosed>(closed =>
        {
            ClearSession(closed.SessionId);
            return Task.CompletedTask;
        });
    }

    public void Dispose() => _sessionClosed?.Dispose();

    public void Push(WorkingMemoryEntry entry)
    {
        lock (_lock)
        {
            if (entry.IsSessionNote && _entries.Any(existing => existing.IsSessionNote &&
                existing.SessionId == entry.SessionId && existing.Sensitivity == entry.Sensitivity &&
                existing.Content == entry.Content))
                return;
            _entries.AddFirst(entry);
            while (_entries.Count > _capacity)
                _entries.RemoveLast();
        }
    }

    public IReadOnlyList<WorkingMemoryEntry> GetRecent(int count = 10,
        Guid? sessionId = null,
        PrivacyTier maxSensitivity = PrivacyTier.Sensitive)
    {
        lock (_lock)
        {
            return _entries
                .Where(e => (sessionId is null || e.SessionId == sessionId)
                         && (!e.IsSessionNote || sessionId == e.SessionId)
                         && (e.ExpiresAt is null || e.ExpiresAt > DateTimeOffset.UtcNow)
                         && Enum.IsDefined(e.Sensitivity) && Enum.IsDefined(maxSensitivity)
                         && e.Sensitivity <= maxSensitivity)
                .Take(count)
                .ToList();
        }
    }

    public bool ContainsTopic(Guid sessionId, string topic) =>
        GetRecent(int.MaxValue, sessionId, PrivacyTier.PrivacyCritical)
            .Any(note => note.IsSessionNote && MatchesTopic(note.Content, topic));

    internal static bool MatchesTopic(string fact, string topic)
    {
        var subject = System.Text.RegularExpressions.Regex.Match(fact,
            @"^(?:my\s+)?(?<subject>[^.!?\r\n]+?)\s+is\s+\S",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return subject.Success && NormalizeTopic(subject.Groups["subject"].Value) == NormalizeTopic(topic);
    }

    private static string NormalizeTopic(string topic) =>
        System.Text.RegularExpressions.Regex.Replace(topic.Trim().ToLowerInvariant(), @"\s+", " ")
            .Replace("colour", "color").Replace("favourite", "favorite");

    /// <returns>True when an entry with this id was held and is now gone.</returns>
    public bool Remove(Guid recordId)
    {
        lock (_lock)
        {
            var entry = _entries.FirstOrDefault(item => item.RecordId == recordId);
            return entry is not null && _entries.Remove(entry);
        }
    }

    /// <summary>Rewrites a held entry (a session note lives only here) keeping its identity.</summary>
    public bool TryReplaceContent(Guid recordId, string content)
    {
        lock (_lock)
        {
            for (var node = _entries.First; node is not null; node = node.Next)
            {
                if (node.Value.RecordId != recordId) continue;
                node.Value = node.Value with { Content = content };
                return true;
            }
            return false;
        }
    }

    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }

    public void ClearSession(Guid sessionId)
    {
        lock (_lock)
        {
            var toRemove = _entries.Where(e => e.SessionId == sessionId).ToList();
            foreach (var e in toRemove) _entries.Remove(e);
        }
    }
}

public sealed record WorkingMemoryEntry
{
    public required Guid            RecordId    { get; init; }
    public required Guid            SessionId   { get; init; }
    public bool IsSessionNote { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public required string          Role        { get; init; }  // "user" | "assistant" | "system"
    public required string          Content     { get; init; }
    public required PrivacyTier     Sensitivity { get; init; }
    public required DateTimeOffset  CreatedAt   { get; init; }
    public required CorrelationId   CorrelationId { get; init; }
}

