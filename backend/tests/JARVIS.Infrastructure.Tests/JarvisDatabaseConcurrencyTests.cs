using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Infrastructure.Tests;

/// <summary>
/// F32: the shared connection is not thread-safe, so reads through <see cref="JarvisDatabase.AcquireAsync"/>
/// must be serialized with transactional writes through <see cref="JarvisDatabase.ExecuteWriteAsync"/>.
/// </summary>
public sealed class JarvisDatabaseConcurrencyTests : IDisposable
{
    // A private file database: ":memory:" databases use SQLite's shared cache, so every
    // in-memory JarvisDatabase in this test process is the SAME database, and keeping one
    // open leaks rows into other test classes running in parallel.
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"jarvis-concurrency-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            try { File.Delete(file); } catch { /* best effort */ }
    }

    [Fact]
    public async Task LeasedReads_InterleavedWithTransactionalWrites_NeverFail()
    {
        using var db = new JarvisDatabase(_path, NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        await db.ExecuteWriteAsync(async conn =>
        {
            using var create = conn.CreateCommand();
            create.CommandText = "CREATE TABLE IF NOT EXISTS concurrency_probe (id INTEGER PRIMARY KEY, value TEXT)";
            await create.ExecuteNonQueryAsync();
        });

        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                await db.ExecuteWriteAsync(async conn =>
                {
                    using var tx = conn.BeginTransaction();
                    using var insert = conn.CreateCommand();
                    insert.Transaction = tx;
                    insert.CommandText = "INSERT INTO concurrency_probe (value) VALUES (@v)";
                    insert.Parameters.AddWithValue("@v", $"{w}-{i}");
                    await insert.ExecuteNonQueryAsync();
                    await Task.Yield(); // keep the transaction open across a thread hop
                    tx.Commit();
                });
            }
        }));

        var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                using var lease = await db.AcquireAsync();
                using var select = lease.Connection.CreateCommand();
                select.CommandText = "SELECT COUNT(*) FROM concurrency_probe";
                using var reader = await select.ExecuteReaderAsync();
                while (await reader.ReadAsync()) { }
            }
        }));

        var all = Task.WhenAll(writers.Concat(readers));
        await all.WaitAsync(TimeSpan.FromSeconds(60));

        using var check = await db.AcquireAsync();
        using var count = check.Connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM concurrency_probe";
        Assert.Equal(200L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Lease_ReleasesLock_OnDispose_AndDoubleDisposeIsHarmless()
    {
        using var db = new JarvisDatabase(_path, NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();

        var lease = await db.AcquireAsync();
        var second = db.AcquireAsync();
        Assert.False(second.IsCompleted); // exclusive while the first lease is held

        lease.Dispose();
        lease.Dispose();
        using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(30));

        // A double dispose must not have over-released the semaphore.
        var third = db.AcquireAsync();
        Assert.False(third.IsCompleted);
        acquired.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
    }

    // Batch 8A: every ":memory:" JarvisDatabase must be its own database, and initializing
    // several of them at once must not race on the shared migration table.
    [Fact]
    public async Task Initialize_ConcurrentInMemoryDatabases_AreIsolated()
    {
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owners = Enumerable.Range(0, 8)
            .Select(_ => new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance))
            .ToArray();
        try
        {
            var running = owners.Select(async o =>
            {
                await start.Task;
                Assert.True(await o.InitializeAsync());
            }).ToArray();
            start.SetResult(true);

            await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(60));

            foreach (var owner in owners)
            {
                using var lease = await owner.AcquireAsync();
                using var cmd = lease.Connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM schema_migrations";
                Assert.Equal((long)DatabaseMigrations.All.Count, (long)(await cmd.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
        }
    }

    // Batch 8A: simultaneous startup on the same file must apply each migration exactly once
    // and leave a consistent schema, without duplicate migration rows.
    [Fact]
    public async Task Initialize_ConcurrentOwnersOnSameFile_AppliesEachMigrationOnce()
    {
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owners = Enumerable.Range(0, 8)
            .Select(_ => new JarvisDatabase(_path, NullLogger<JarvisDatabase>.Instance))
            .ToArray();
        try
        {
            var running = owners.Select(async o =>
            {
                await start.Task;
                Assert.True(await o.InitializeAsync());
            }).ToArray();
            start.SetResult(true);

            await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(60));

            using var check = new JarvisDatabase(_path, NullLogger<JarvisDatabase>.Instance);
            await check.InitializeAsync();
            using (var lease = await check.AcquireAsync())
            {
                using var count = lease.Connection.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM schema_migrations";
                Assert.Equal((long)DatabaseMigrations.All.Count, (long)(await count.ExecuteScalarAsync())!);

                using var integrity = lease.Connection.CreateCommand();
                integrity.CommandText = "PRAGMA integrity_check";
                Assert.Equal("ok", (string)(await integrity.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
        }
    }

    // Regression: the first open of a fresh file switches it from the default journal to WAL,
    // which needs exclusive access. Concurrent owners that reach that switch during the
    // transition get SQLITE_BUSY immediately (the busy timeout does not cover it), so
    // initialization must retry the switch.
    [Fact]
    public async Task Initialize_FreshFilesUnderRepeatedConcurrentStartup_AlwaysSucceed()
    {
        for (var round = 0; round < 10; round++)
        {
            var path = Path.Combine(Path.GetTempPath(), $"jarvis-concurrency-{Guid.NewGuid():N}.db");
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var owners = Enumerable.Range(0, 8)
                .Select(_ => new JarvisDatabase(path, NullLogger<JarvisDatabase>.Instance))
                .ToArray();
            try
            {
                var running = owners.Select(async o =>
                {
                    await start.Task;
                    Assert.True(await o.InitializeAsync());
                }).ToArray();
                start.SetResult(true);

                await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(60));

                using var check = new JarvisDatabase(path, NullLogger<JarvisDatabase>.Instance);
                await check.InitializeAsync();
                using var lease = await check.AcquireAsync();
                using var count = lease.Connection.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM schema_migrations";
                Assert.Equal((long)DatabaseMigrations.All.Count, (long)(await count.ExecuteScalarAsync())!);
            }
            finally
            {
                foreach (var owner in owners) owner.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                    try { File.Delete(file); } catch { /* best effort */ }
            }
        }
    }
}
