using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Analytics;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;

namespace JARVIS.Infrastructure.Tests;

/// <summary>
/// RISK-002 fix validation — DashboardAnalyticsService concurrency and correctness tests.
///
/// Each test creates its own in-memory SQLite database via JarvisDatabase (":memory:")
/// and applies the analytics schema manually so tests are self-contained.
///
/// The concurrency tests do not claim to reproduce the original bug deterministically —
/// SQLite async operations execute synchronously, so races may not manifest on every run.
/// They do verify that concurrent callers complete without exception and that all
/// expected rows are persisted, which validates the fix is correct and data-safe.
/// </summary>
public sealed class DashboardAnalyticsServiceTests : IAsyncLifetime
{
    private JarvisDatabase _db = null!;
    private DashboardAnalyticsService _sut = null!;

    public async Task InitializeAsync()
    {
        _db  = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        // Apply the analytics schema subset required by these tests.
        // The full schema is in DatabaseMigrations but migrations run on InitializeAsync
        // only for the versioned tables. We apply analytics tables directly here.
        await ApplyAnalyticsSchemaAsync();

        _sut = new DashboardAnalyticsService(_db, NullLogger<DashboardAnalyticsService>.Instance);
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        return Task.CompletedTask;
    }

    // ── Correctness: single write then read ───────────────────────────────────

    [Fact]
    public async Task RecordCommandExecution_SingleRecord_PersistedCorrectly()
    {
        var record = MakeRecord("CAP-SYS-001", "success");

        await _sut.RecordCommandExecutionAsync(record);

        var history = await _sut.GetCommandHistoryAsync(
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));

        Assert.Single(history);
        Assert.Equal("CAP-SYS-001", history[0].CapabilityId);
        Assert.Equal("success", history[0].Status);
    }

    [Fact]
    public async Task RecordSystemHealthSnapshot_SingleRecord_PersistedCorrectly()
    {
        var snapshot = new SystemHealthSnapshot
        {
            SnapshotAt         = DateTime.UtcNow,
            CpuUsagePercent    = 42.5,
            MemoryUsagePercent = 60.0,
            DiskUsagePercent   = 55.0,
            BatteryPercent     = null,
            ActiveProcesses    = 120,
            NetworkConnected   = true
        };

        await _sut.RecordSystemHealthSnapshotAsync(snapshot);

        var timeline = await _sut.GetSystemHealthTimelineAsync(
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));

        Assert.Single(timeline);
        Assert.Equal(42.5,  timeline[0].CpuUsagePercent!.Value, precision: 2);
        Assert.True(timeline[0].NetworkConnected);
    }

    [Fact]
    public async Task HealthTimeline_FindsUtcSnapshots_WhenAskedInAnotherTimeZoneOffset()
    {
        await _sut.RecordSystemHealthSnapshotAsync(new() { SnapshotAt = DateTime.UtcNow, CpuUsagePercent = 7, ActiveProcesses = 1 });

        // The dashboard asks in local time.
        Assert.Single(await _sut.GetSystemHealthTimelineAsync(DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1)));
        Assert.Empty(await _sut.GetSystemHealthTimelineAsync(DateTime.Now.AddHours(-2), DateTime.Now.AddHours(-1)));
    }

    [Theory]
    [InlineData(37.5, 37.5)]
    [InlineData(0.0, 0.0)]
    [InlineData(-1.0, null)]
    public async Task HealthSnapshot_StoresTheCpuReading_AndNothingWhenThereIsNone(double reading, double? stored)
    {
        using var monitor = new SystemHealthMonitor(_sut, NullLogger<SystemHealthMonitor>.Instance) { ReadCpuUsage = () => reading };

        await monitor.CaptureSystemHealthSnapshotAsync(CancellationToken.None);

        var timeline = await _sut.GetSystemHealthTimelineAsync(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(stored, Assert.Single(timeline).CpuUsagePercent);
    }

    [Fact]
    public async Task HealthMonitor_TakesTheFirstSampleAtOnce_AndStopsPromptly()
    {
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var samples = 0;
        using var monitor = new SystemHealthMonitor(_sut, NullLogger<SystemHealthMonitor>.Instance)
        {
            ReadCpuUsage = () => { Interlocked.Increment(ref samples); sampled.TrySetResult(); return 5; }
        };

        await monitor.StartAsync(CancellationToken.None);
        await sampled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await monitor.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, samples);
        Assert.True(monitor.ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task RecentHistory_UsesLocalDayBoundsForUtcRecords()
    {
        var localMidnight = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Local);
        var before = localMidnight.AddMinutes(-1);
        var after = localMidnight.AddMinutes(1);
        var record = MakeRecord("CAP-SYS-001", "success");
        await _sut.RecordCommandExecutionAsync(record with { CommandText = "before", ExecutedAt = before.ToUniversalTime() });
        await _sut.RecordCommandExecutionAsync(record with { CommandText = "after", ExecutedAt = after.ToUniversalTime() });

        var history = await _sut.GetCommandHistoryAsync(localMidnight, localMidnight.AddDays(1));
        Assert.Equal("after", Assert.Single(history).CommandText);
        var boundary = await _sut.GetCommandHistoryAsync(before, before);
        Assert.Equal("before", Assert.Single(boundary).CommandText);
    }

    [Fact]
    public async Task GetCommandHistory_ReturnsEmpty_WhenNoRecords()
    {
        var history = await _sut.GetCommandHistoryAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        Assert.Empty(history);
    }

    [Fact]
    public async Task GetCapabilityUsageStats_ReturnsStats_AfterRecording()
    {
        await _sut.RecordCommandExecutionAsync(MakeRecord("CAP-WIN-001", "success"));
        await _sut.RecordCommandExecutionAsync(MakeRecord("CAP-WIN-001", "success"));
        await _sut.RecordCommandExecutionAsync(MakeRecord("CAP-WIN-001", "failure"));

        var stats = await _sut.GetCapabilityUsageStatsAsync(topN: 10);

        Assert.Single(stats);
        var s = stats[0];
        Assert.Equal("CAP-WIN-001", s.CapabilityId);
        Assert.Equal(3, s.TotalInvocations);
        Assert.Equal(2, s.SuccessfulInvocations);
        Assert.Equal(1, s.FailedInvocations);
    }

    // ── Correctness: exception handling ───────────────────────────────────────

    [Fact]
    public async Task GetCommandHistory_ReturnsEmpty_WhenTableMissing()
    {
        // Use a fresh db with no analytics schema applied
        using var bareDb = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await bareDb.InitializeAsync();
        var sut = new DashboardAnalyticsService(bareDb, NullLogger<DashboardAnalyticsService>.Instance);

        // Should not throw — exception is caught and logged internally
        var result = await sut.GetCommandHistoryAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        Assert.Empty(result);
    }

    [Fact]
    public async Task RecordCommandExecution_DoesNotThrow_WhenTableMissing()
    {
        using var bareDb = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await bareDb.InitializeAsync();
        var sut = new DashboardAnalyticsService(bareDb, NullLogger<DashboardAnalyticsService>.Instance);

        var record = MakeRecord("CAP-SYS-001", "success");
        // Should not throw — exception is caught and logged
        var ex = await Record.ExceptionAsync(() => sut.RecordCommandExecutionAsync(record));
        Assert.Null(ex);
    }

    // ── Concurrency: multiple writers must not corrupt data ───────────────────

    [Fact]
    public async Task RecordCommandExecution_ConcurrentWrites_AllRowsPersisted()
    {
        // Fire 20 concurrent RecordCommandExecutionAsync calls.
        // With the fix, all calls serialise through ExecuteWriteAsync.
        // All 20 rows must appear in command_history.
        const int count = 20;

        var tasks = Enumerable.Range(0, count)
            .Select(i => _sut.RecordCommandExecutionAsync(MakeRecord($"CAP-{i:D3}", "success")))
            .ToList();

        await Task.WhenAll(tasks);

        var history = await _sut.GetCommandHistoryAsync(
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1), limit: count + 10);

        Assert.Equal(count, history.Count);
    }

    [Fact]
    public async Task RecordCommandAndHealthSnapshot_Concurrent_AllRowsPersisted()
    {
        // Simulates TurnOrchestrator + SystemHealthMonitor writing concurrently —
        // the exact scenario identified in RISK-002.
        const int commandCount = 10;

        var commandTasks = Enumerable.Range(0, commandCount)
            .Select(i => _sut.RecordCommandExecutionAsync(MakeRecord($"CAP-C-{i:D3}", "success")))
            .ToList();

        var snapshotTask = _sut.RecordSystemHealthSnapshotAsync(new SystemHealthSnapshot
        {
            SnapshotAt       = DateTime.UtcNow,
            ActiveProcesses  = 50,
            NetworkConnected = true
        });

        await Task.WhenAll(commandTasks.Append(snapshotTask));

        var history = await _sut.GetCommandHistoryAsync(
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1), limit: commandCount + 10);
        var timeline = await _sut.GetSystemHealthTimelineAsync(
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(commandCount, history.Count);
        Assert.Single(timeline);
    }

    [Fact]
    public async Task ReadAndWriteConcurrent_NeitherThrows()
    {
        // Seed a record first
        await _sut.RecordCommandExecutionAsync(MakeRecord("CAP-SEED", "success"));

        // Concurrent read (GetCommandHistory) and writes (RecordCommandExecution)
        var writes = Enumerable.Range(0, 10)
            .Select(i => _sut.RecordCommandExecutionAsync(MakeRecord($"CAP-RW-{i}", "success")));
        var reads = Enumerable.Range(0, 5)
            .Select(_ => _sut.GetCommandHistoryAsync(
                DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1)));

        await Task.WhenAll(writes.Concat(reads.Cast<Task>()));

        // Final row count: 1 seed + 10 concurrent writes = 11
        var all = await _sut.GetCommandHistoryAsync(
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1), limit: 50);
        Assert.Equal(11, all.Count);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static CommandExecutionRecord MakeRecord(string capabilityId, string status) =>
        new()
        {
            CommandText    = $"test command for {capabilityId}",
            CapabilityId   = capabilityId,
            Status         = status,
            ExecutedAt     = DateTime.UtcNow,
            UserSessionId  = Guid.NewGuid().ToString()
        };

    private async Task ApplyAnalyticsSchemaAsync()
    {
        // Apply only the tables needed by DashboardAnalyticsService.
        // These tables are normally created by DatabaseMigrations V016 and V017.
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS command_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    command_text TEXT,
                    capability_id TEXT,
                    status TEXT,
                    executed_at TEXT NOT NULL,
                    execution_time_ms INTEGER,
                    user_session_id TEXT,
                    error_message TEXT
                );

                CREATE TABLE IF NOT EXISTS capability_usage_stats (
                    capability_id TEXT PRIMARY KEY,
                    display_name TEXT,
                    total_invocations INTEGER NOT NULL DEFAULT 0,
                    successful_invocations INTEGER NOT NULL DEFAULT 0,
                    failed_invocations INTEGER NOT NULL DEFAULT 0,
                    denied_invocations INTEGER NOT NULL DEFAULT 0,
                    avg_execution_time_ms REAL NOT NULL DEFAULT 0,
                    last_used_at TEXT,
                    first_used_at TEXT
                );

                CREATE TABLE IF NOT EXISTS daily_activity_summary (
                    date TEXT PRIMARY KEY,
                    total_commands INTEGER NOT NULL DEFAULT 0,
                    successful_commands INTEGER NOT NULL DEFAULT 0,
                    unique_capabilities_used INTEGER NOT NULL DEFAULT 0,
                    avg_response_time_ms REAL NOT NULL DEFAULT 0,
                    peak_hour INTEGER,
                    most_used_capability TEXT
                );

                CREATE TABLE IF NOT EXISTS system_health_snapshots (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    snapshot_at TEXT NOT NULL,
                    cpu_usage_percent REAL,
                    memory_usage_percent REAL,
                    disk_usage_percent REAL,
                    battery_percent INTEGER,
                    active_processes INTEGER,
                    network_connected INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS plugin_performance (
                    plugin_id TEXT PRIMARY KEY,
                    plugin_name TEXT,
                    total_calls INTEGER NOT NULL DEFAULT 0,
                    avg_response_time_ms REAL NOT NULL DEFAULT 0,
                    error_count INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT,
                    last_called_at TEXT,
                    enabled INTEGER NOT NULL DEFAULT 1
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        });
    }
}