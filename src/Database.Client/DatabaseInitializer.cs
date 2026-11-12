using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Database.Client;

/// <summary> Serializes application startup migrations and lets SQLite recover its journals. </summary>
public static class DatabaseInitializer
{
    /// <summary> Applies migrations while holding a crash-released lock beside the database. </summary>
    /// <param name="context">The application's file-backed SQLite database.</param>
    /// <param name="cancellationToken">Cancels startup or waiting for another startup migration.</param>
    /// <returns>A task that completes when migration finishes.</returns>
    /// <exception cref="InvalidOperationException">An existing EF migration lock could not be recovered with exclusive SQLite access.</exception>
    public static async Task InitializeAsync(DatabaseContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        #pragma warning disable IDISP001 // The context owns the connection.
        var connection = context.Database.GetDbConnection();
        #pragma warning restore IDISP001
        var dataSource = connection.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:")
        {
            throw new ArgumentException("Startup recovery requires a file-backed SQLite database.", nameof(context));
        }

        var databasePath = Path.GetFullPath(dataSource);
        var startupLock = await AcquireStartupLockAsync(databasePath + ".startup.lock", cancellationToken).ConfigureAwait(false);
        await using var startupLockScope = startupLock.ConfigureAwait(false);

        // EF enables WAL when it creates a database. Opening a missing database here would bypass that step.
        if (File.Exists(databasePath))
        {
            await RecoverMigrationLockAsync(databasePath, connection.ConnectionString, cancellationToken).ConfigureAwait(false);
        }

        await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary> Checks for an EF migration lock and removes it when SQLite grants exclusive WAL access. </summary>
    /// <param name="databasePath">The path to the existing database.</param>
    /// <param name="connectionString">The original database connection settings.</param>
    /// <param name="cancellationToken">Cancels recovery.</param>
    private static async Task RecoverMigrationLockAsync(string databasePath, string connectionString, CancellationToken cancellationToken)
    {
        var recoverySettings = new SqliteConnectionStringBuilder(connectionString)
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };
        var connection = new SqliteConnection(recoverySettings.ToString());
        await using var connectionScope = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var inspection = connection.CreateCommand();
        await using (inspection.ConfigureAwait(false))
        {
            inspection.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsLock';";
            if (await inspection.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                return;
            }

            inspection.CommandText = "SELECT 1 FROM __EFMigrationsLock WHERE Id = 1;";
            if (await inspection.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                return;
            }
        }

        // With pooling disabled, reopening starts a new SQLite session before enabling exclusive locking.
        await connection.CloseAsync().ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = connection.CreateCommand();
        await using var commandScope = command.ConfigureAwait(false);
        command.CommandTimeout = 1;

        // Setting exclusive locking before the first database access makes SQLite lock the database file even in WAL mode.
        command.CommandText = "PRAGMA locking_mode=EXCLUSIVE;";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "exclusive")
        {
            throw new InvalidOperationException("SQLite did not enable exclusive locking for migration recovery.");
        }

        try
        {
            command.CommandText = "BEGIN EXCLUSIVE;";
            _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            command.CommandText = "PRAGMA journal_mode;";
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "wal")
            {
                // An idle connection in rollback-journal mode can still own the EF lock without holding a file lock.
                throw new InvalidOperationException("An EF migration lock in a database without WAL requires offline recovery.");
            }

            command.CommandText = "DELETE FROM __EFMigrationsLock WHERE Id = 1; COMMIT;";
            _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            throw new InvalidOperationException(
                "SQLite could not get exclusive access to recover the EF migration lock. Close other BuildLauncher instances and database tools, then retry.",
                ex);
        }
    }

    /// <summary> Waits for exclusive startup ownership without treating a leftover lock filename as an active lock. </summary>
    /// <param name="path">The database-specific startup lock file.</param>
    /// <param name="cancellationToken">Cancels waiting for another process.</param>
    /// <returns>The open handle that owns the startup lock.</returns>
    private static async Task<FileStream> AcquireStartupLockAsync(string path, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                try
                {
                    // Keep the filename after disposal: unlinking it could let two processes lock different files.
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException ex) when (IsStartupLockContention(ex))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), wait.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Another process is initializing the database. Close the other BuildLauncher instance and retry. Startup lock: {path}");
        }
    }

    /// <summary> Identifies the sharing errors reported by the supported platforms for a held startup file. </summary>
    /// <param name="error">The error opening the startup lock file.</param>
    /// <returns>Whether another handle is preventing access.</returns>
    private static bool IsStartupLockContention(IOException error)
    {
        const int windowsSharingViolation = unchecked((int)0x80070020);
        const int windowsLockViolation = unchecked((int)0x80070021);
        const int linuxWouldBlock = 11;

        return OperatingSystem.IsWindows()
            ? error.HResult is windowsSharingViolation or windowsLockViolation
            : OperatingSystem.IsLinux() && error.HResult == linuxWouldBlock;
    }
}
