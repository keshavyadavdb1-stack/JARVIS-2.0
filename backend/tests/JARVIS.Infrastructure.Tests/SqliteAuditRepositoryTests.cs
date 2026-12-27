using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Infrastructure.Tests;

public sealed class SqliteAuditRepositoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("jarvis-audit-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static JarvisDatabase CreateDatabase() =>
        new($":memory:jarvis-audit-tests-{Guid.NewGuid():N}", NullLogger<JarvisDatabase>.Instance);

    private static AuditEntry Entry() => new()
    {
        EventCode = "QA-AUTH-DENIED",
        CorrelationId = CorrelationId.New(),
        ActorModuleIdentity = "JARVIS.Test",
        Timestamp = DateTimeOffset.UtcNow,
        IsSecurityRelevant = true
    };

    [Fact]
    public async Task FlushWaitsForInFlightWriteAndKeepsOriginalDeduplicatedEntry()
    {
        using var db = CreateDatabase();
        await db.InitializeAsync();
        var journal = Path.Combine(_folder, "intake.jsonl");
        using var audit = new SqliteAuditRepository(db, journal, NullLogger<SqliteAuditRepository>.Instance);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdingLock = db.ExecuteWriteAsync(async _ =>
        {
            acquired.SetResult();
            await release.Task;
        });

        await acquired.Task;
        var id = Guid.NewGuid();
        audit.WriteWithDedup(Entry(), id);
        audit.WriteWithDedup(Entry() with { EventCode = "REPLACEMENT" }, id);
        Assert.Contains(id.ToString(), File.ReadAllText(journal));
        for (var i = 0; i < 10_001; i++) audit.Write(Entry() with { EventCode = "BURST" });
        var flush = audit.FlushAsync();
        try
        {
            await Task.Delay(100);
            Assert.False(flush.IsCompleted);
        }
        finally
        {
            release.SetResult();
            await holdingLock;
        }
        await flush;

        using var command = (await db.GetConnectionAsync()).CreateCommand();
        command.CommandText = "SELECT event_code, is_security_relevant FROM audit_log WHERE event_id = @id";
        command.Parameters.AddWithValue("@id", id.ToString());
        using var rows = await command.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal("QA-AUTH-DENIED", rows.GetString(0));
        Assert.Equal(1, rows.GetInt32(1));
        Assert.False(await rows.ReadAsync());
        await rows.DisposeAsync();
        command.CommandText = "SELECT count(*) FROM audit_log";
        Assert.Equal(10_002L, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task UnwritableSqliteUsesJournal()
    {
        var path = Path.Combine(_folder, "recovery.jsonl");
        try
        {
            using var db = CreateDatabase();
            await db.InitializeAsync();
            using var command = (await db.GetConnectionAsync()).CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_audit BEFORE INSERT ON audit_log
                BEGIN SELECT RAISE(ABORT, 'test write failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
            using var audit = new SqliteAuditRepository(db, path, NullLogger<SqliteAuditRepository>.Instance);
            var id = Guid.NewGuid();
            audit.WriteWithDedup(Entry(), id);
            await audit.FlushAsync();
            using var record = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path)));
            Assert.Equal(id, record.RootElement.GetProperty("eventId").GetGuid());
            Assert.True(record.RootElement.GetProperty("entry").GetProperty("IsSecurityRelevant").GetBoolean());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UnwritableJournalRejectsIntake()
    {
        using var db = CreateDatabase();
        var blocked = Directory.CreateDirectory(Path.Combine(_folder, "blocked")).FullName;
        using var audit = new SqliteAuditRepository(db, blocked, NullLogger<SqliteAuditRepository>.Instance);
        Assert.Throws<IOException>(() => audit.Write(Entry()));
    }

    [Fact]
    public async Task RecoveryKeepsFirstEventAcrossRestartAndSeparatesInterruptedLine()
    {
        var path = Path.Combine(_folder, "recovery.jsonl");
        var original = Guid.NewGuid();
        var next = Guid.NewGuid();
        using var unavailable = CreateDatabase();
        var logger = NullLogger<SqliteAuditRepository>.Instance;
        using (var audit = new SqliteAuditRepository(unavailable, path, logger))
        {
            audit.WriteWithDedup(Entry(), original);
            audit.WriteWithDedup(Entry() with { EventCode = "DUPLICATE" }, original);
            await audit.FlushAsync();
        }

        await File.AppendAllTextAsync(path, "{\"eventId\":");
        using (var audit = new SqliteAuditRepository(unavailable, path, logger))
        {
            audit.WriteWithDedup(Entry(), original);
            audit.WriteWithDedup(Entry(), next);
            await audit.FlushAsync();
        }

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(3, lines.Length);
        Assert.Equal("{\"eventId\":", lines[1]);
        using var first = JsonDocument.Parse(lines[0]);
        using var last = JsonDocument.Parse(lines[2]);
        Assert.Equal(original, first.RootElement.GetProperty("eventId").GetGuid());
        Assert.Equal(next, last.RootElement.GetProperty("eventId").GetGuid());

        using var available = CreateDatabase();
        await available.InitializeAsync();
        using var reopened = new SqliteAuditRepository(available, path, logger);
        reopened.WriteWithDedup(Entry() with { EventCode = "DUPLICATE" }, original);
        await reopened.FlushAsync();
        using var command = (await available.GetConnectionAsync()).CreateCommand();
        command.CommandText = "SELECT event_id, event_code FROM audit_log ORDER BY id";
        using var rows = await command.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal(original.ToString(), rows.GetString(0));
        Assert.Equal("QA-AUTH-DENIED", rows.GetString(1));
        Assert.True(await rows.ReadAsync());
        Assert.Equal(next.ToString(), rows.GetString(0));
        Assert.False(await rows.ReadAsync());
    }
}
