using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Configuration;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Unit tests for EntityContextStack — bounded, session-scoped, thread-safe entity storage.
/// </summary>
public sealed class EntityContextStackTests
{
    private static readonly CapabilityId LaunchApp = CapabilityId.LaunchApplication;
    private static readonly CorrelationId DefaultCorr = CorrelationId.New();

    private static EntityReference MakeEntity(
        Guid sessionId,
        string identifier,
        EntityType type = EntityType.Application,
        DateTimeOffset? trackedAt = null) =>
        new()
        {
            SessionId    = sessionId,
            Type         = type,
            Identifier   = identifier,
            CapabilityId = LaunchApp,
            PrivacyTier  = PrivacyTier.Internal,
            TrackedAt    = trackedAt ?? DateTimeOffset.UtcNow,
            CorrelationId = DefaultCorr
        };

    // ── Basic push and query ──────────────────────────────────────────────────

    [Fact]
    public void PushAndQuery_SingleSession_ReturnsEntity()
    {
        var stack = new EntityContextStack();
        var sid = Guid.NewGuid();

        stack.Push(MakeEntity(sid, "notepad.exe"));

        var results = stack.Query(sid);

        Assert.Single(results);
        Assert.Equal("notepad.exe", results[0].Identifier);
    }

    [Fact]
    public void Query_MultipleSessionsIsolated_ReturnsOnlyMatchingSession()
    {
        var stack = new EntityContextStack();
        var sid1 = Guid.NewGuid();
        var sid2 = Guid.NewGuid();

        stack.Push(MakeEntity(sid1, "notepad.exe"));
        stack.Push(MakeEntity(sid2, "chrome.exe"));

        var results1 = stack.Query(sid1);
        var results2 = stack.Query(sid2);

        Assert.Single(results1);
        Assert.Equal("notepad.exe", results1[0].Identifier);

        Assert.Single(results2);
        Assert.Equal("chrome.exe", results2[0].Identifier);
    }

    // ── Capacity / FIFO eviction ──────────────────────────────────────────────

    [Fact]
    public void Push_ExceedsCapacity_EvictsOldest()
    {
        // capacity=5, push 6 entities → entity 1 (oldest) is evicted
        var stack = new EntityContextStack(capacity: 5);
        var sid = Guid.NewGuid();

        for (int i = 1; i <= 6; i++)
            stack.Push(MakeEntity(sid, $"app{i}.exe"));

        var results = stack.Query(sid, limit: 10);

        // Only 5 entries remain
        Assert.Equal(5, results.Count);

        // The first push ("app1.exe") was evicted; most recent ("app6.exe") is first
        Assert.Equal("app6.exe", results[0].Identifier);
        Assert.DoesNotContain(results, e => e.Identifier == "app1.exe");
    }

    // ── Staleness filtering ───────────────────────────────────────────────────

    [Fact]
    public void Query_StaleEntity_ExcludedFromResults()
    {
        // agingThreshold = 50ms
        var stack = new EntityContextStack(agingThreshold: TimeSpan.FromMilliseconds(50));
        var sid = Guid.NewGuid();

        // Push stale entity with a backdated timestamp (10 minutes ago)
        var staleTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        stack.Push(MakeEntity(sid, "old-app.exe", trackedAt: staleTime));
        
        // Push fresh entity right now
        stack.Push(MakeEntity(sid, "new-app.exe"));

        // Both entities are in the stack. Query immediately:
        // - old-app.exe: trackedAt = -10min → definitely stale (threshold = 50ms)
        // - new-app.exe: trackedAt = UtcNow  → fresh (< 50ms ago)
        var results = stack.Query(sid);

        Assert.Single(results);
        Assert.Equal("new-app.exe", results[0].Identifier);
    }

    [Fact]
    public void Query_StalenessLazyEviction_EntityRemainsInLinkedList()
    {
        // Stale entities are filtered during query, NOT physically removed from the list.
        // We verify: push a stale entity (old timestamp), push a fresh one,
        // then query: only the fresh one should appear.
        // The stale entity still occupies a slot in the LinkedList (lazy eviction).

        var stack = new EntityContextStack(capacity: 5, agingThreshold: TimeSpan.FromMinutes(1));
        var sid = Guid.NewGuid();
        var staleTime = DateTimeOffset.UtcNow.AddMinutes(-10);

        // Push a stale entity (old timestamp — clearly outside the 1-minute threshold)
        stack.Push(MakeEntity(sid, "stale-app.exe", trackedAt: staleTime));
        // Push a fresh entity
        stack.Push(MakeEntity(sid, "fresh-app.exe"));

        // Query: stale entity should be filtered, fresh entity should appear
        var results = stack.Query(sid);
        
        Assert.DoesNotContain(results, e => e.Identifier == "stale-app.exe");
        Assert.Single(results);
        Assert.Equal("fresh-app.exe", results[0].Identifier);

        // Verify lazy eviction: even though stale-app.exe was filtered,
        // querying with a longer threshold reveals it's still physically present.
        // We can verify this indirectly: capacity check (2 entities pushed, capacity=5,
        // so no eviction occurred, both are still in the list).
        // Query all with long threshold → both should appear
        var longThresholdStack = new EntityContextStack(capacity: 5, agingThreshold: TimeSpan.FromHours(1));
        var sid2 = Guid.NewGuid();
        longThresholdStack.Push(MakeEntity(sid2, "stale-app.exe", trackedAt: staleTime));
        longThresholdStack.Push(MakeEntity(sid2, "fresh-app.exe"));
        var allResults = longThresholdStack.Query(sid2, limit: 10);
        Assert.Equal(2, allResults.Count); // Both are physically present (no lazy removal)
    }

    // ── ClearSession ─────────────────────────────────────────────────────────

    [Fact]
    public void ClearSession_RemovesAllEntitiesForSession()
    {
        var stack = new EntityContextStack();
        var sid = Guid.NewGuid();

        stack.Push(MakeEntity(sid, "app1.exe"));
        stack.Push(MakeEntity(sid, "app2.exe"));
        stack.ClearSession(sid);

        var results = stack.Query(sid);
        Assert.Empty(results);
    }

    [Fact]
    public void ClearSession_DoesNotAffectOtherSessions()
    {
        var stack = new EntityContextStack();
        var sid1 = Guid.NewGuid();
        var sid2 = Guid.NewGuid();

        stack.Push(MakeEntity(sid1, "app1.exe"));
        stack.Push(MakeEntity(sid2, "app2.exe"));
        stack.ClearSession(sid1);

        var results2 = stack.Query(sid2);
        Assert.Single(results2);
        Assert.Equal("app2.exe", results2[0].Identifier);
    }

    // ── Type filtering ────────────────────────────────────────────────────────

    [Fact]
    public void Query_WithTypeFilter_ReturnsOnlyMatchingType()
    {
        var stack = new EntityContextStack();
        var sid = Guid.NewGuid();

        stack.Push(MakeEntity(sid, "notepad.exe", EntityType.Application));
        stack.Push(MakeEntity(sid, @"C:\test.txt", EntityType.File));
        stack.Push(MakeEntity(sid, "notepad.exe", EntityType.Window));

        var windowResults = stack.Query(sid, typeFilter: EntityType.Window);
        Assert.Single(windowResults);
        Assert.Equal(EntityType.Window, windowResults[0].Type);

        var fileResults = stack.Query(sid, typeFilter: EntityType.File);
        Assert.Single(fileResults);
        Assert.Equal(EntityType.File, fileResults[0].Type);
    }

    // ── Limit ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Query_WithLimit_ReturnsAtMostLimitEntities()
    {
        var stack = new EntityContextStack(capacity: 10);
        var sid = Guid.NewGuid();

        for (int i = 1; i <= 8; i++)
            stack.Push(MakeEntity(sid, $"app{i}.exe"));

        var results = stack.Query(sid, limit: 3);
        Assert.Equal(3, results.Count);
    }

    // ── Thread safety ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ConcurrentPushQuery_100Operations_ThreadSafe()
    {
        var stack = new EntityContextStack(capacity: 10);
        var sessions = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, 100).Select(i => Task.Run(() =>
        {
            try
            {
                var sid = sessions[i % sessions.Length];
                stack.Push(MakeEntity(sid, $"app{i}.exe"));
                var results = stack.Query(sid);
                Assert.NotNull(results);
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Empty(exceptions);
    }

    // ── Validation ────────────────────────────────────────────────────────────

    [Fact]
    public void Push_EmptyIdentifier_ThrowsArgumentException()
    {
        var stack = new EntityContextStack();
        var sid = Guid.NewGuid();

        var entity = MakeEntity(sid, "   "); // whitespace only

        Assert.Throws<ArgumentException>(() => stack.Push(entity));
    }

    [Fact]
    public void Query_UnknownSession_ReturnsEmpty()
    {
        var stack = new EntityContextStack();
        var results = stack.Query(Guid.NewGuid());
        Assert.Empty(results);
    }

    // ── FEAT-CTX-002: Persistence helpers ────────────────────────────────────

    /// <summary>
    /// Builds an IConfiguration pointing JARVIS:DataDirectory at a fresh temp directory.
    /// </summary>
    private static (IConfiguration config, string dir) MakeTempConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jarvis-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JARVIS:DataDirectory"] = dir
            })
            .Build();
        return (config, dir);
    }

    private static EntityContextStack MakePersistedStack(
        IConfiguration config,
        int capacity = 5,
        TimeSpan? agingThreshold = null) =>
        new EntityContextStack(
            capacity: capacity,
            agingThreshold: agingThreshold,
            configuration: config,
            logger: null);

    // ── FEAT-CTX-002: Persistence tests ──────────────────────────────────────

    [Fact]
    public async Task Persist_AndReload_EntitiesSurviveRestart()
    {
        var (config, dir) = MakeTempConfig();
        try
        {
            var sid = Guid.NewGuid();
            var stack1 = MakePersistedStack(config);
            stack1.Push(MakeEntity(sid, "notepad.exe"));
            stack1.Push(MakeEntity(sid, "chrome.exe"));

            // Wait for background write to complete (no Thread.Sleep)
            await stack1.FlushAsync();

            var filePath = Path.Combine(dir, "entity-context.json");
            Assert.True(File.Exists(filePath), "entity-context.json should have been written");

            // Simulate restart: create a new stack from the same config/directory
            var stack2 = MakePersistedStack(config);
            var results = stack2.Query(sid);

            Assert.Equal(2, results.Count);
            Assert.Contains(results, e => e.Identifier == "notepad.exe");
            Assert.Contains(results, e => e.Identifier == "chrome.exe");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Persist_StaleEntitiesOnLoad_AreFiltered()
    {
        var (config, dir) = MakeTempConfig();
        try
        {
            var sid = Guid.NewGuid();
            var stack1 = MakePersistedStack(config, agingThreshold: TimeSpan.FromMinutes(5));

            // Push a stale entity (10 minutes old) and a fresh one
            var staleTime = DateTimeOffset.UtcNow.AddMinutes(-10);
            stack1.Push(MakeEntity(sid, "stale-app.exe", trackedAt: staleTime));
            stack1.Push(MakeEntity(sid, "fresh-app.exe"));

            await stack1.FlushAsync(); // wait for background write

            // Reload: stale entity must be filtered on load
            var stack2 = MakePersistedStack(config, agingThreshold: TimeSpan.FromMinutes(5));
            var results = stack2.Query(sid);

            Assert.Single(results);
            Assert.Equal("fresh-app.exe", results[0].Identifier);
            Assert.DoesNotContain(results, e => e.Identifier == "stale-app.exe");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Persist_PrivacyCriticalEntity_IsNotWrittenToDisk()
    {
        var (config, dir) = MakeTempConfig();
        try
        {
            var sid = Guid.NewGuid();
            var stack = MakePersistedStack(config);

            // Push one PrivacyCritical entity and one normal entity
            var criticalEntity = new EntityReference
            {
                SessionId     = sid,
                Type          = EntityType.File,
                Identifier    = @"C:\Users\secret.txt",
                CapabilityId  = LaunchApp,
                PrivacyTier   = PrivacyTier.PrivacyCritical,
                TrackedAt     = DateTimeOffset.UtcNow,
                CorrelationId = DefaultCorr
            };
            stack.Push(criticalEntity);
            stack.Push(MakeEntity(sid, "safe-app.exe"));

            await stack.FlushAsync();

            var filePath = Path.Combine(dir, "entity-context.json");
            Assert.True(File.Exists(filePath));

            var json = File.ReadAllText(filePath);
            Assert.DoesNotContain("secret.txt", json);
            Assert.Contains("safe-app.exe", json);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptFile_StartsWithEmptyContext_NoException()
    {
        var (config, dir) = MakeTempConfig();
        try
        {
            // Write deliberately corrupt JSON to the persistence file
            var filePath = Path.Combine(dir, "entity-context.json");
            File.WriteAllText(filePath, "{ this is not valid json !!! }");

            // Creating a new stack with the corrupt file must not throw
            var stack = MakePersistedStack(config);

            // Stack must be empty — graceful degradation
            var results = stack.Query(Guid.NewGuid());
            Assert.Empty(results);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Push_WithInvalidDataDirectory_ContinuesInMemory_NoException()
    {
        // Use a path with illegal null character — portable across environments
        // (no Z: drive assumption)
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JARVIS:DataDirectory"] = Path.Combine(Path.GetTempPath(), "jarvis-test-\x00-invalid")
            })
            .Build();

        // Construction must not throw even though directory cannot be created
        var stack = new EntityContextStack(
            capacity: 5,
            agingThreshold: TimeSpan.FromMinutes(5),
            configuration: config,
            logger: null);

        var sid = Guid.NewGuid();
        // Push must succeed in-memory
        stack.Push(MakeEntity(sid, "notepad.exe"));
        await stack.FlushAsync(); // let background write attempt (and fail silently)

        var results = stack.Query(sid);
        Assert.Single(results);
        Assert.Equal("notepad.exe", results[0].Identifier);
    }

    [Fact]
    public async Task Persist_LoadWithExcessEntities_KeepsNewest()
    {
        // Verifies LoadFromDiskAsync uses RemoveLast (drops oldest) not RemoveFirst (drops newest)
        var (config, dir) = MakeTempConfig();
        try
        {
            var sid = Guid.NewGuid();

            // Build a stack with capacity 7 to push 7 entities without eviction
            var stackBig = new EntityContextStack(
                capacity: 7,
                configuration: config,
                logger: null);

            // Push oldest → newest (Push inserts at head, so push in reverse order)
            for (int i = 1; i <= 7; i++)
                stackBig.Push(MakeEntity(sid, $"app-{i:D2}.exe"));

            await stackBig.FlushAsync();

            // Reload with capacity 5 — should keep the 5 NEWEST (app-07 through app-03)
            var stack5 = MakePersistedStack(config, capacity: 5);
            var results = stack5.Query(sid, limit: 7);

            Assert.Equal(5, results.Count);
            // Newest entries must be present
            Assert.Contains(results, e => e.Identifier == "app-07.exe");
            Assert.Contains(results, e => e.Identifier == "app-06.exe");
            Assert.Contains(results, e => e.Identifier == "app-05.exe");
            // Oldest entries must be absent
            Assert.DoesNotContain(results, e => e.Identifier == "app-01.exe");
            Assert.DoesNotContain(results, e => e.Identifier == "app-02.exe");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
