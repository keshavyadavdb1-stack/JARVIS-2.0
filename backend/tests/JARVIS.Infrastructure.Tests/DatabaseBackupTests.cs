using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Infrastructure.Tests;

public sealed class DatabaseBackupTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("jarvis-backup-").FullName;
    private string DbPath => Path.Combine(_folder, "jarvis.db");
    private string Backups => Path.Combine(_folder, "backups");

    [Fact]
    public async Task DamagedDatabase_IsRestoredFromTheBackup_AndKept()
    {
        await OpenAsync(db => Run(db, "CREATE TABLE note(text TEXT); INSERT INTO note VALUES ('keep me')"));
        await OpenAsync(_ => Task.CompletedTask);   // the next start makes the backup
        File.WriteAllText(DbPath, new string('x', 5000));

        using var db = new JarvisDatabase(DbPath, NullLogger<JarvisDatabase>.Instance);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => db.InitializeAsync());
        Assert.True(JarvisDatabase.IsDamaged(error));

        var backup = DatabaseBackups.Latest(DbPath);
        Assert.NotNull(backup);
        db.Close();
        DatabaseBackups.Restore(DbPath, backup);
        Assert.True(await db.InitializeAsync());

        using var read = (await db.GetConnectionAsync()).CreateCommand();
        read.CommandText = "SELECT text FROM note";
        Assert.Equal("keep me", await read.ExecuteScalarAsync());
        Assert.Single(Directory.GetFiles(_folder, "jarvis.db.damaged-*"), f => !f.EndsWith("-wal") && !f.EndsWith("-shm"));
        db.Close();
    }

    [Fact]
    public async Task OnlySevenBackupsAreKept_AndABrokenOneIsNotOffered()
    {
        await OpenAsync(_ => Task.CompletedTask);
        Directory.CreateDirectory(Backups);
        for (var day = 1; day <= 9; day++) File.WriteAllText(Path.Combine(Backups, $"jarvis-2025010{day}.db"), "broken");

        Assert.Null(DatabaseBackups.Latest(DbPath));
        await OpenAsync(_ => Task.CompletedTask);

        Assert.Equal(7, Directory.GetFiles(Backups).Length);
        Assert.Equal($"jarvis-{DateTime.Now:yyyyMMdd}.db", Path.GetFileName(DatabaseBackups.Latest(DbPath)!.Path));
    }

    private async Task OpenAsync(Func<SqliteConnection, Task> action)
    {
        using var db = new JarvisDatabase(DbPath, NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        await action(await db.GetConnectionAsync());
        db.Close();
    }

    private static async Task Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }
}
