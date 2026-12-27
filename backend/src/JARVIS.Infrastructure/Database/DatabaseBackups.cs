using Microsoft.Data.Sqlite;

namespace JARVIS.Infrastructure.Database;

public sealed record DatabaseBackup(string Path, DateTime TakenAt);

/// <summary>
/// One copy of the database per day it is used, in <c>backups</c> next to it. Private values in
/// it stay encrypted, as in the original. Deleted memories remain in older copies until those
/// are replaced.
/// </summary>
public static class DatabaseBackups
{
    internal const int Keep = 7;

    /// <summary>Copies the open database, at most once a day. Must run outside a transaction.</summary>
    internal static async Task CreateDailyAsync(SqliteConnection connection, string databasePath, DateTime now, CancellationToken ct)
    {
        var folder = Folder(databasePath);
        var target = Path.Combine(folder, $"jarvis-{now:yyyyMMdd}.db");
        if (File.Exists(target)) return;

        Directory.CreateDirectory(folder);
        var unfinished = target + ".tmp";
        File.Delete(unfinished);
        using (var copy = connection.CreateCommand())
        {
            copy.CommandText = "VACUUM INTO $target";
            copy.Parameters.AddWithValue("$target", unfinished);
            await copy.ExecuteNonQueryAsync(ct);
        }
        File.Move(unfinished, target);

        foreach (var old in All(databasePath).Skip(Keep))
            File.Delete(old.Path);
    }

    /// <summary>The newest backup that opens without errors, or null.</summary>
    public static DatabaseBackup? Latest(string databasePath) => All(databasePath).FirstOrDefault(IsSound);

    /// <summary>Puts a backup in place of the database, which is kept under another name.</summary>
    public static void Restore(string databasePath, DatabaseBackup backup)
    {
        var damaged = $"{databasePath}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}";
        // The log files belong to the damaged database and would be replayed into the backup.
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(databasePath + suffix)) File.Move(databasePath + suffix, damaged + suffix);
        File.Copy(backup.Path, databasePath);
    }

    private static string Folder(string databasePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "backups");

    private static IEnumerable<DatabaseBackup> All(string databasePath)
    {
        var folder = Folder(databasePath);
        return Directory.Exists(folder)
            ? Directory.GetFiles(folder, "jarvis-????????.db").OrderDescending(StringComparer.Ordinal)
                .Select(path => new DatabaseBackup(path, File.GetLastWriteTime(path)))
            : [];
    }

    private static bool IsSound(DatabaseBackup backup)
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backup.Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            connection.Open();
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA integrity_check;";
            return check.ExecuteScalar() as string == "ok";
        }
        catch (SqliteException)
        {
            return false;
        }
    }
}
