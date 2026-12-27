using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Database;

/// <summary>
/// SQLite database access layer — ADR-024 system of record.
///
/// Single file, WAL mode for concurrent reads.
/// All writes are transactional — no partial-write states.
/// Crash recovery: startup integrity check validates WAL before accepting connections.
///
/// This is the ONLY class that opens the live database (DatabaseBackups only checks its own copies).
/// All other modules access data exclusively through their own Repository classes,
/// which depend on this — enforcing ADR-011 (one store, one owning module).
/// </summary>
public sealed class JarvisDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly string? _filePath;
    private readonly ILogger<JarvisDatabase> _logger;
    private SqliteConnection? _connection;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JarvisDatabase(string databasePath, ILogger<JarvisDatabase> logger)
    {
        _logger = logger;
        // Skip directory creation for in-memory databases (used in tests)
        bool isInMemory = databasePath == ":memory:" || databasePath.StartsWith(":memory:");
        if (!isInMemory)
        {
            _filePath = databasePath;
            var dir = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }
        // A private in-memory database per instance: shared cache made every ":memory:"
        // database in the process the same database, so parallel tests raced on migrations.
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode       = isInMemory ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache      = SqliteCacheMode.Private,
            Pooling    = !isInMemory
        }.ToString();
    }

    /// <summary>
    /// Open the database and apply all pending migrations.
    /// Called once at startup (canonical §8 lifecycle stage 5).
    /// Validates WAL integrity before accepting any connections.
    /// Returns true if database integrity check passed (or was skipped for in-memory).
    /// </summary>
    public async Task<bool> InitializeAsync(CancellationToken ct = default)
    {
        // Opening creates the file, and an empty database is not worth a backup.
        var existed = _filePath is not null && File.Exists(_filePath) && new FileInfo(_filePath).Length > 0;
        _connection = new SqliteConnection(_connectionString);
        await _connection.OpenAsync(ct);

        // WAL mode only for file-based databases; in-memory uses default journal
        bool isInMemory = _connectionString.Contains(":memory:");
        if (!isInMemory)
            await EnableWalModeAsync(ct);

        await ExecuteNonQueryAsync("PRAGMA foreign_keys=ON;", ct);

        // Integrity check before accepting application traffic (skip for in-memory)
        bool integrityPassed = true;
        if (!isInMemory)
        {
            // Hold the same SQLite writer reservation used by migrations while checking FTS tables.
            // Otherwise a concurrent initializer can change their schema during integrity_check.
            using var transaction = _connection.BeginTransaction(deferred: false);
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "PRAGMA integrity_check;";
            var integrityResult = await command.ExecuteScalarAsync(ct) as string;
            transaction.Commit();
            integrityPassed = (integrityResult == "ok");
            
            if (!integrityPassed)
            {
                _logger.LogCritical("SQLite integrity check failed: {Result}. Entering safe mode.", integrityResult);
                throw new DatabaseIntegrityException($"SQLite integrity check failed: {integrityResult}");
            }
        }

        // Before migrations, so that a failed upgrade can be undone too.
        if (existed)
        {
            try { await DatabaseBackups.CreateDailyAsync(_connection, _filePath!, DateTime.Now, ct); }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Today's database backup could not be made.");
            }
        }

        await ApplyMigrationsAsync(ct);
        _logger.LogInformation("JARVIS database initialized successfully.");
        
        return integrityPassed;
    }

    /// <summary>True when the database file itself is broken, as opposed to busy or inaccessible.</summary>
    public static bool IsDamaged(Exception ex) =>
        ex is DatabaseIntegrityException or SqliteException { SqliteErrorCode: 11 or 26 };   // CORRUPT, NOTADB

    /// <summary>Releases the file after a failed <see cref="InitializeAsync"/>, which may then be called again.</summary>
    public void Close()
    {
        if (_connection is null) return;
        SqliteConnection.ClearPool(_connection);   // a pooled connection keeps the file open
        _connection.Dispose();
        _connection = null;
    }

    /// <summary>
    /// Returns the shared connection WITHOUT serialization. The connection is not thread-safe:
    /// prefer <see cref="AcquireAsync"/> (reads and writes) or <see cref="ExecuteWriteAsync{T}"/>.
    /// </summary>
    public async Task<SqliteConnection> GetConnectionAsync(CancellationToken ct = default)
    {
        if (_connection is null)
            throw new InvalidOperationException("Database not initialized. Call InitializeAsync first.");
        return _connection;
    }

    /// <summary>
    /// F32: exclusive use of the shared connection until the lease is disposed. The connection
    /// is shared by every store and is not thread-safe, so reads must hold the same lock as
    /// <see cref="ExecuteWriteAsync{T}"/>; otherwise a read can interleave with another thread's
    /// open transaction. The lock is not reentrant: do not call ExecuteWriteAsync or acquire
    /// another lease while holding one.
    /// </summary>
    public async Task<ConnectionLease> AcquireAsync(CancellationToken ct = default)
    {
        if (_connection is null)
            throw new InvalidOperationException("Database not initialized. Call InitializeAsync first.");
        await _writeLock.WaitAsync(ct);
        return new ConnectionLease(_connection, _writeLock);
    }

    /// <summary>Holds the connection lock; dispose to release it.</summary>
    public sealed class ConnectionLease : IDisposable
    {
        private SemaphoreSlim? _lock;
        internal ConnectionLease(SqliteConnection connection, SemaphoreSlim gate)
        {
            Connection = connection;
            _lock = gate;
        }

        public SqliteConnection Connection { get; }

        public void Dispose() => Interlocked.Exchange(ref _lock, null)?.Release();
    }

    /// <summary>
    /// Execute a write operation inside an exclusive write lock (prevents SQLite SQLITE_BUSY).
    /// All non-idempotent writes must go through this method.
    /// </summary>
    public async Task<T> ExecuteWriteAsync<T>(Func<SqliteConnection, Task<T>> operation,
        CancellationToken ct = default)
    {
        const int maxRetries = 3;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                return await operation(_connection!);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 5 && attempt < maxRetries - 1)
            {
                _logger.LogWarning(ex, "SQLite busy on attempt {Attempt}, retrying...", attempt + 1);
                await Task.Delay(50 * (attempt + 1), ct);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        throw new InvalidOperationException("SQLite write failed after retries");
    }

    public async Task ExecuteWriteAsync(Func<SqliteConnection, Task> operation,
        CancellationToken ct = default)
    {
        const int maxRetries = 3;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                await operation(_connection!);
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 5 && attempt < maxRetries - 1)
            {
                _logger.LogWarning(ex, "SQLite busy on attempt {Attempt}, retrying...", attempt + 1);
                await Task.Delay(50 * (attempt + 1), ct);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        throw new InvalidOperationException("SQLite write failed after retries");
    }

    private async Task ExecuteNonQueryAsync(string sql, CancellationToken ct)
    {
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task EnableWalModeAsync(CancellationToken ct)
    {
        // The first open of a file switches it from the default journal to WAL, which needs
        // exclusive access. A concurrent initializer reaching that switch during the transition
        // gets SQLITE_BUSY immediately — the busy timeout does not cover journal mode changes —
        // so retry briefly until the winning owner has completed the switch.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var cmd = _connection!.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=WAL;";
                await cmd.ExecuteScalarAsync(ct);
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 50)
            {
                await Task.Delay(20, ct);
            }
        }
    }

    private async Task ApplyMigrationsAsync(CancellationToken ct)
    {
        // Create schema_migrations table if it doesn't exist
        await ExecuteNonQueryAsync("""
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version     INTEGER PRIMARY KEY,
                applied_at  TEXT NOT NULL,
                description TEXT NOT NULL
            );
            """, ct);

        var applied = await GetAppliedMigrationsAsync(ct);
        var pending = DatabaseMigrations.All.Where(m => !applied.Contains(m.Version)).OrderBy(m => m.Version);

        foreach (var migration in pending)
        {
            _logger.LogInformation("Applying migration {Version}: {Description}", migration.Version, migration.Description);

            // IMMEDIATE takes the write lock before the transaction reads, so two concurrent
            // initializers cannot both see this migration as pending.
            using var tx = _connection!.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;

                // Another initializer may have applied it while this one waited for the lock.
                cmd.CommandText = "SELECT 1 FROM schema_migrations WHERE version = @v";
                cmd.Parameters.AddWithValue("@v", migration.Version);
                if (await cmd.ExecuteScalarAsync(ct) is not null)
                {
                    await tx.RollbackAsync(ct);
                    continue;
                }

                cmd.CommandText = migration.Sql;
                cmd.Parameters.Clear();
                await cmd.ExecuteNonQueryAsync(ct);

                cmd.CommandText = "INSERT INTO schema_migrations (version, applied_at, description) VALUES (@v, @at, @d)";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@v", migration.Version);
                cmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
                cmd.Parameters.AddWithValue("@d", migration.Description);
                await cmd.ExecuteNonQueryAsync(ct);

                await tx.CommitAsync(ct);
                _logger.LogInformation("Migration {Version} applied.", migration.Version);
            }
            catch
            {
                await tx!.RollbackAsync(ct);
                throw;
            }
        }
    }

    private async Task<HashSet<int>> GetAppliedMigrationsAsync(CancellationToken ct)
    {
        var result = new HashSet<int>();
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = "SELECT version FROM schema_migrations";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetInt32(0));
        return result;
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _writeLock.Dispose();
    }
}

public sealed class DatabaseIntegrityException(string message) : Exception(message);

