using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Thread-safe, bounded, session-scoped stack of entity references with optional disk persistence.
/// Mimics WorkingMemory.cs pattern (LinkedList + Lock).
///
/// Design decisions:
/// - LinkedList for O(1) push/pop and efficient FIFO eviction
/// - Lock (not ReaderWriterLockSlim) for simplicity and consistency with WorkingMemory
/// - Lazy staleness filtering (filter during query, not proactive removal)
/// - Capacity per session: 5 entities (configurable via constructor)
/// - FEAT-CTX-002: optional persistence to entity-context.json under JARVIS:DataDirectory
///   * PrivacyCritical entities are NEVER written to disk (ADR-022)
///   * Stale entities are filtered on load
///   * Write failures are swallowed and logged — in-memory state is always authoritative
/// </summary>
internal sealed class EntityContextStack
{
    private readonly Dictionary<Guid, LinkedList<EntityReference>> _sessionStacks = new();
    private readonly Lock _lock = new();
    private readonly int _capacity;
    private readonly TimeSpan _agingThreshold;
    private readonly string? _persistencePath;
    private readonly ILogger<EntityContextStack>? _logger;

    // Tracks the last fire-and-forget save so tests can await it via FlushAsync()
    private Task _lastSaveTask = Task.CompletedTask;

    // Serializes concurrent background saves so a later snapshot never gets overwritten by an earlier one.
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    // ── JSON options (no indentation for compact file) ───────────────────────
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = false
    };

    /// <summary>
    /// Full constructor used by DI (FEAT-CTX-002).
    /// <paramref name="configuration"/> and <paramref name="logger"/> are optional so
    /// tests that pass only capacity + agingThreshold continue to compile without change.
    /// </summary>
    public EntityContextStack(
        int capacity = 5,
        TimeSpan? agingThreshold = null,
        IConfiguration? configuration = null,
        ILogger<EntityContextStack>? logger = null)
    {
        _capacity       = capacity;
        _agingThreshold = agingThreshold ?? TimeSpan.FromMinutes(5);
        _logger         = logger;

        var dataDir = configuration?["JARVIS:DataDirectory"];
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            dataDir = Environment.ExpandEnvironmentVariables(dataDir);
            _persistencePath = Path.Combine(dataDir, "entity-context.json");
        }
        else
        {
            _logger?.LogDebug(
                "[EntityContextStack] No JARVIS:DataDirectory configured — operating in-memory only.");
        }

        // Load persisted state at startup. Constructor cannot be async;
        // .GetAwaiter().GetResult() is acceptable here (singleton, one-time init).
        if (_persistencePath is not null)
            LoadFromDiskAsync().GetAwaiter().GetResult();
    }

    // ── Public API ───────────────────────────────────────────────────────────

    public void Push(EntityReference entity)
    {
        if (string.IsNullOrWhiteSpace(entity.Identifier))
            throw new ArgumentException("Entity Identifier cannot be empty", nameof(entity));

        lock (_lock)
        {
            if (!_sessionStacks.TryGetValue(entity.SessionId, out var stack))
            {
                stack = new LinkedList<EntityReference>();
                _sessionStacks[entity.SessionId] = stack;
            }

            stack.AddFirst(entity);

            while (stack.Count > _capacity)
                stack.RemoveLast();
        }

        // Fire-and-forget async write; failures are logged and swallowed (ADR-007)
        if (_persistencePath is not null)
            _lastSaveTask = Task.WhenAll(_lastSaveTask, Task.Run(SaveToDiskAsync));
    }

    /// <summary>
    /// Awaits every pending write to disk; an earlier one can finish last. Used by tests to avoid Thread.Sleep.
    /// </summary>
    internal Task FlushAsync() => _lastSaveTask;

    public IReadOnlyList<EntityReference> Query(
        Guid sessionId,
        EntityType? typeFilter = null,
        int limit = 5)
    {
        lock (_lock)
        {
            if (!_sessionStacks.TryGetValue(sessionId, out var stack))
                return Array.Empty<EntityReference>();

            var now = DateTimeOffset.UtcNow;

            return stack
                .Where(e => !IsStale(e, now))
                .Where(e => typeFilter is null || e.Type == typeFilter)
                .Take(limit)
                .ToList();
        }
    }

    /// <summary>Entries for the session including aged-out ones, so callers can distinguish expiry.</summary>
    public IReadOnlyList<EntityReference> QueryIncludingStale(
        Guid sessionId,
        EntityType? typeFilter = null,
        int limit = 5)
    {
        lock (_lock)
        {
            if (!_sessionStacks.TryGetValue(sessionId, out var stack))
                return Array.Empty<EntityReference>();

            return stack
                .Where(e => typeFilter is null || e.Type == typeFilter)
                .Take(limit)
                .ToList();
        }
    }

    public void ClearSession(Guid sessionId)
    {
        lock (_lock)
        {
            _sessionStacks.Remove(sessionId);
        }
    }

    /// <summary>Removes a tracked reference after a completed rename or cancellation.</summary>
    public void Remove(Guid sessionId, EntityType type, string identifier)
    {
        bool removed = false;
        lock (_lock)
        {
            if (_sessionStacks.TryGetValue(sessionId, out var stack))
            {
                for (var node = stack.First; node is not null;)
                {
                    var next = node.Next;
                    if (node.Value.Type == type &&
                        string.Equals(node.Value.Identifier, identifier, StringComparison.OrdinalIgnoreCase))
                    {
                        stack.Remove(node);
                        removed = true;
                    }
                    node = next;
                }
            }
        }

        if (removed && _persistencePath is not null)
            _lastSaveTask = Task.WhenAll(_lastSaveTask, Task.Run(SaveToDiskAsync));
    }

    // ── Persistence ──────────────────────────────────────────────────────────

    /// <summary>
    /// Serialize all non-PrivacyCritical entities to disk atomically.
    /// Errors are swallowed; in-memory state is always the source of truth.
    /// _saveLock serializes concurrent background writes so the newest snapshot always wins.
    /// The snapshot is taken INSIDE the semaphore to capture the latest in-memory state.
    /// </summary>
    private async Task SaveToDiskAsync()
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Snapshot inside the semaphore so the most recent state wins over any earlier task.
            List<EntityPersistenceDto> toSave;
            lock (_lock)
            {
                toSave = _sessionStacks.Values
                    .SelectMany(s => s)
                    .Where(e => e.PrivacyTier != PrivacyTier.PrivacyCritical)
                    .Select(EntityPersistenceDto.FromEntityReference)
                    .ToList();
            }

            try
            {
                var dir = Path.GetDirectoryName(_persistencePath)!;
                Directory.CreateDirectory(dir);

                var json = JsonSerializer.Serialize(toSave, _jsonOptions);

                // Atomic write: unique temp file → rename, prevents partial-read corruption.
                // Unique suffix avoids filename collisions if two tasks somehow overlap.
                var tmp = _persistencePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
                File.Move(tmp, _persistencePath!, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex,
                    "[EntityContextStack] Failed to persist entity context to {Path}; " +
                    "continuing in-memory.", _persistencePath);
            }
        }
        finally
        {
            _saveLock.Release();
        }
    }

    /// <summary>
    /// Deserialize entities from disk, filter stale + PrivacyCritical, respect capacity.
    /// Errors are swallowed; stack remains empty on failure (graceful degradation).
    /// </summary>
    private async Task LoadFromDiskAsync()
    {
        if (!File.Exists(_persistencePath))
            return;

        try
        {
            var json = await File.ReadAllTextAsync(_persistencePath!).ConfigureAwait(false);
            var dtos = JsonSerializer.Deserialize<List<EntityPersistenceDto>>(json, _jsonOptions);

            if (dtos is null)
                return;

            var now = DateTimeOffset.UtcNow;

            var valid = dtos
                .Where(d => d.PrivacyTier != PrivacyTier.PrivacyCritical)
                .Where(d => now - d.TrackedAt <= _agingThreshold)
                .Select(d => d.ToEntityReference())
                .ToList();

            lock (_lock)
            {
                foreach (var entity in valid)
                {
                    if (!_sessionStacks.TryGetValue(entity.SessionId, out var stack))
                    {
                        stack = new LinkedList<EntityReference>();
                        _sessionStacks[entity.SessionId] = stack;
                    }

                    // File was saved newest-first; AddLast rebuilds the same order.
                    stack.AddLast(entity);

                    // Truncate to capacity — remove oldest (tail) to match Push eviction policy
                    while (stack.Count > _capacity)
                        stack.RemoveLast();
                }
            }

            _logger?.LogDebug(
                "[EntityContextStack] Loaded {Count} entities from persisted context.", valid.Count);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex,
                "[EntityContextStack] Could not load persisted entity context from {Path}; " +
                "starting with empty context.", _persistencePath);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private bool IsStale(EntityReference entity, DateTimeOffset now) =>
        now - entity.TrackedAt > _agingThreshold;

    // ── Persistence DTO ──────────────────────────────────────────────────────

    /// <summary>
    /// Flat DTO used for JSON serialization. Maps CapabilityId.Value (string) and
    /// CorrelationId.Value (Guid) to plain serializable fields so System.Text.Json
    /// does not need a custom converter for those readonly record structs.
    /// </summary>
    private sealed class EntityPersistenceDto
    {
        public Guid SessionId        { get; init; }
        public EntityType Type       { get; init; }
        public string Identifier     { get; init; } = string.Empty;
        public string CapabilityId   { get; init; } = string.Empty;   // CapabilityId.Value
        public PrivacyTier PrivacyTier { get; init; }
        public DateTimeOffset TrackedAt { get; init; }
        public Guid CorrelationId    { get; init; }                    // CorrelationId.Value

        public static EntityPersistenceDto FromEntityReference(EntityReference e) =>
            new()
            {
                SessionId     = e.SessionId,
                Type          = e.Type,
                Identifier    = e.Identifier,
                CapabilityId  = e.CapabilityId.Value,
                PrivacyTier   = e.PrivacyTier,
                TrackedAt     = e.TrackedAt,
                CorrelationId = e.CorrelationId.Value
            };

        public EntityReference ToEntityReference() =>
            new()
            {
                SessionId     = SessionId,
                Type          = Type,
                Identifier    = Identifier,
                CapabilityId  = new JARVIS.Contracts.Capabilities.CapabilityId(CapabilityId),
                PrivacyTier   = PrivacyTier,
                TrackedAt     = TrackedAt,
                CorrelationId = new JARVIS.Contracts.Common.CorrelationId(CorrelationId)
            };
    }
}
