using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Migrations;

/// <summary>
/// How a start-up migration ended.
/// </summary>
public enum MigrationStatus
{
    /// <summary>
    /// The database is at the newest schema (it was migrated, created, or already current).
    /// </summary>
    Ready,

    /// <summary>
    /// The database was made by a newer version of the app and is left untouched.
    /// </summary>
    NewerSchema,

    /// <summary>
    /// There is no room for the copy made before the migration; nothing was changed.
    /// </summary>
    NoSpace,

    /// <summary>
    /// A migration failed and the database was put back from the copy.
    /// </summary>
    Failed,
}

/// <summary>
/// Outcome of <see cref="SafeMigrator.MigrateAsync"/>.
/// </summary>
/// <param name="Status">
/// How it ended.
/// </param>
/// <param name="DatabaseVersion">
/// <c>user_version</c> of the database before the migration.
/// </param>
/// <param name="AppVersion">
/// Newest schema version this app knows.
/// </param>
/// <param name="BytesToFree">
/// With <see cref="MigrationStatus.NoSpace"/>: how much space the owner has to free.
/// </param>
/// <param name="Error">
/// With <see cref="MigrationStatus.Failed"/>: the message of the failure.
/// </param>
/// <param name="CopyPath">
/// The copy made before the migration, when one was made.
/// </param>
public sealed record MigrationResult(
    MigrationStatus Status,
    int DatabaseVersion,
    int AppVersion,
    long BytesToFree = 0,
    string? Error = null,
    string? CopyPath = null)
{
    /// <summary>
    /// Whether the app may open the database.
    /// </summary>
    public bool IsReady => Status == MigrationStatus.Ready;
}

/// <summary>
/// Wraps the forward-only <see cref="IMigrationRunner"/>: a copy of the database before the migration, a rollback from that
/// copy when a migration fails, the refusal of a database of a newer schema, and the free-space check.
/// </summary>
public sealed class SafeMigrator
{
    /// <summary>
    /// Free space needed on top of the database size times <see cref="SpaceFactor"/>.
    /// </summary>
    public const long SpaceReserve = 20L * 1024 * 1024;

    /// <summary>
    /// Factor of the database size that must be free for the copy.
    /// </summary>
    public const double SpaceFactor = 1.2;

    private const string CopyPrefix = "library.pre-v";

    private readonly string _databasePath;
    private readonly IMigrationRunner _runner;
    private readonly IPublishFileSystem _files;
    private readonly ILogger<SafeMigrator> _logger;

    /// <summary>
    /// Creates the migrator for the database file.
    /// </summary>
    /// <param name="database">
    /// The library database (its file is migrated).
    /// </param>
    /// <param name="runner">
    /// The forward-only migration runner.
    /// </param>
    /// <param name="files">
    /// Free space of the volume.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public SafeMigrator(LibraryDatabase database, IMigrationRunner runner, IPublishFileSystem files, ILogger<SafeMigrator> logger)
    {
        _databasePath = database.Path;
        _runner = runner;
        _files = files;
        _logger = logger;
    }

    /// <summary>
    /// Brings the database to the newest schema, or leaves it as it was.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops before the next migration; the database is then put back.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    public async Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default)
    {
        var latest = _runner.LatestVersion;
        if (!File.Exists(_databasePath))
        {
            return new MigrationResult(MigrationStatus.Ready, 0, latest);
        }

        if (!RecoverInterruptedUpgrade())
        {
            return new MigrationResult(MigrationStatus.Failed, 0, latest, Error: "The database of an interrupted update could not be put back.");
        }

        int version;
        bool empty;
        IReadOnlyList<Migration> pending;
        try
        {
            using var probe = Open(SqliteOpenMode.ReadOnly);
            version = MigrationRunner.GetVersion(probe);
            empty = probe.Scalar<long>("SELECT COUNT(*) FROM sqlite_master") == 0;
            pending = _runner.GetPending(probe);
        }
        catch (SqliteException exception)
        {
            _logger.LogError(exception, "The library database could not be read.");
            return new MigrationResult(MigrationStatus.Failed, 0, latest, Error: exception.Message);
        }

        if (version > latest)
        {
            _logger.LogWarning("The library database has schema {Version}, newer than {Known}: it is left untouched.", version, latest);
            return new MigrationResult(MigrationStatus.NewerSchema, version, latest);
        }

        if ((version == latest && pending.Count == 0) || empty)
        {
            return new MigrationResult(MigrationStatus.Ready, version, latest);
        }

        var needed = (long)(SizeOnDisk() * SpaceFactor) + SpaceReserve;
        var free = _files.GetFreeSpace(_databasePath);
        if (free < needed)
        {
            return new MigrationResult(MigrationStatus.NoSpace, version, latest, BytesToFree: needed - free);
        }

        var copy = CopyPathFor(latest);
        try
        {
            MakeCopy(copy);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 13)
        {
            // SQLITE_FULL: the estimate was too low.
            DeleteQuietly(copy);
            return new MigrationResult(MigrationStatus.NoSpace, version, latest, BytesToFree: needed);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            DeleteQuietly(copy);
            _logger.LogError(exception, "The copy before the migration could not be made.");
            return new MigrationResult(MigrationStatus.Failed, version, latest, Error: exception.Message);
        }

        try
        {
            // From here until the update ends the copy is the way back: the marker keeps a restart from replacing it with a
            // copy of a half-updated database.
            WriteMarker(copy, pending);
            using (var connection = Open(SqliteOpenMode.ReadWrite))
            {
                await _runner.ApplyAsync(connection, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Migration of the library database failed; it is put back from the copy.");
            if (!TryRestoreFromCopy(copy))
            {
                return new MigrationResult(MigrationStatus.Failed, version, latest, Error: exception.Message, CopyPath: copy);
            }

            DeleteQuietly(MarkerPath);
            return new MigrationResult(MigrationStatus.Failed, version, latest, Error: exception.Message, CopyPath: copy);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }

        DeleteQuietly(MarkerPath);
        DeleteOtherCopies(copy);
        return new MigrationResult(MigrationStatus.Ready, version, latest, CopyPath: copy);
    }

    private string CopyPathFor(int version)
    {
        return Path.Combine(Path.GetDirectoryName(_databasePath)!, CopyPrefix + version.ToString(CultureInfo.InvariantCulture) + ".db");
    }

    private long SizeOnDisk()
    {
        long size = 0;
        foreach (var suffix in new[] { "", "-wal" })
        {
            var info = new FileInfo(_databasePath + suffix);
            if (info.Exists)
            {
                size += info.Length;
            }
        }

        return size;
    }

    private void MakeCopy(string copy)
    {
        DeleteQuietly(copy);
        using var connection = Open(SqliteOpenMode.ReadWrite);
        connection.Execute("VACUUM INTO @path", ("@path", copy));

        // SQLite leaves the copy to the system: it must be on the disk before the marker names it as the way back.
        using var stream = new FileStream(copy, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Flush(flushToDisk: true);
    }

    private string MarkerPath => _databasePath + ".updating";

    // The first line names the copy, the others the migrations of this update.
    private void WriteMarker(string copy, IEnumerable<Migration> pending)
    {
        using var stream = new FileStream(MarkerPath, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', pending.Select(m => m.Name).Prepend(Path.GetFileName(copy)))));
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// An update that was killed leaves its marker: the database may be half updated, so the copy made before it is put back
    /// first and the update starts again from the original state.
    /// </summary>
    private bool RecoverInterruptedUpgrade()
    {
        if (!File.Exists(MarkerPath))
        {
            return true;
        }

        var marker = File.ReadAllText(MarkerPath).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var copy = Path.Combine(Path.GetDirectoryName(_databasePath)!, marker.FirstOrDefault() ?? "");
        if (!File.Exists(copy) || !string.Equals(Path.GetDirectoryName(copy), Path.GetDirectoryName(_databasePath), StringComparison.Ordinal))
        {
            // Nothing to go back to: the update had not got as far as the copy, or the copy is gone.
            DeleteQuietly(MarkerPath);
            return true;
        }

        switch (IsUpdated(copy, marker[1..]))
        {
            case true:
                // The last migration committed and only the removal of the marker was lost: going back would drop all the changes since.
                DeleteQuietly(MarkerPath);
                return true;
            case null:
                // Nothing is replaced on a guess: the next start looks again.
                return false;
        }

        _logger.LogWarning("An earlier update of the library database did not finish; the database is put back from {Copy}.", copy);
        if (!TryRestoreFromCopy(copy))
        {
            return false;
        }

        DeleteQuietly(MarkerPath);
        return true;
    }

    // Whether the update that made the copy ended. Its own migrations count, not the schema of this app, which may be newer by now
    // and may have given them other numbers; the marker of an earlier version names none, and then its target decides.
    // Null when that cannot be told now.
    private bool? IsUpdated(string copy, string[] migrations)
    {
        var name = Path.GetFileNameWithoutExtension(copy);
        if (!name.StartsWith(CopyPrefix, StringComparison.Ordinal)
            || !int.TryParse(name.AsSpan(CopyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var target))
        {
            _logger.LogError($"The marker of an update names an unknown copy: {name}.");
            return null;
        }

        try
        {
            using var probe = Open(SqliteOpenMode.ReadOnly);
            var pending = _runner.GetPending(probe);
            return migrations.Length > 0
                ? !pending.Any(migration => migrations.Contains(migration.Name))
                : MigrationRunner.GetVersion(probe) >= target && pending.All(migration => migration.Version > target);
        }
        catch (SqliteException exception)
        {
            _logger.LogError(exception, "The database of an interrupted update could not be read.");
            return null;
        }
    }

    /// <summary>
    /// Puts the copy in place of the database so that no moment leaves a half-written file: the copy is written beside the
    /// database, flushed, and renamed over it.
    /// </summary>
    private bool TryRestoreFromCopy(string copy)
    {
        var staged = _databasePath + ".rollback";
        try
        {
            SqliteConnection.ClearAllPools();
            File.Copy(copy, staged, overwrite: true);
            using (var stream = new FileStream(staged, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.Flush(flushToDisk: true);
            }

            DeleteQuietly(_databasePath + "-wal");
            DeleteQuietly(_databasePath + "-shm");
            File.Move(staged, _databasePath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The marker stays: the next start tries again, and the database is never a half-copied file.
            _logger.LogError(exception, "The database could not be put back from the copy.");
            DeleteQuietly(staged);
            return false;
        }
    }

    private void DeleteOtherCopies(string keep)
    {
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(_databasePath)!, CopyPrefix + "*.db"))
        {
            if (!string.Equals(path, keep, StringComparison.Ordinal))
            {
                DeleteQuietly(path);
            }
        }
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = mode,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
