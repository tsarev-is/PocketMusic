using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Restore;

/// <summary>
/// Replaces <c>library.db</c> with the restored database so that a kill at any moment leaves exactly one whole database and
/// the key state that goes with it: the phone's own state (unfinished publications) is copied into the restored database,
/// <c>restore.state</c> says <c>switching</c>, the old database is renamed to <c>library.before-restore.db</c> (kept until
/// the next good snapshot), the new one is renamed to <c>library.db</c>, the restored data key is stored beside a copy of the
/// earlier key state, and only then the state file is removed. That removal is the single commit point: until it, a failure
/// or a restart puts the old database and the old keys back.
/// </summary>
public sealed class RestoreSwitcher
{
    /// <summary>
    /// Name of the state file in the database folder.
    /// </summary>
    public const string StateFileName = "restore.state";

    /// <summary>
    /// Name under which the replaced database is kept.
    /// </summary>
    public const string BeforeRestoreName = "library.before-restore.db";

    private readonly LibraryDbWriter _writer;
    private readonly IAppDirectories _directories;
    private readonly BackupKeys _keys;
    private readonly IReadOnlyList<IRestoreParticipant> _participants;
    private readonly ICrashPoint _crash;
    private readonly ILogger<RestoreSwitcher> _logger;

    /// <summary>
    /// Creates the switcher.
    /// </summary>
    /// <param name="writer">
    /// The database writer, detached while the file is replaced.
    /// </param>
    /// <param name="directories">
    /// App folders.
    /// </param>
    /// <param name="keys">
    /// Keys of the private part: the restored data key becomes this phone's key after the switch.
    /// </param>
    /// <param name="participants">
    /// Parts of the app that stop using the database during the switch.
    /// </param>
    /// <param name="crash">
    /// Crash points of the tests.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public RestoreSwitcher(
        LibraryDbWriter writer,
        IAppDirectories directories,
        BackupKeys keys,
        IEnumerable<IRestoreParticipant> participants,
        ICrashPoint crash,
        ILogger<RestoreSwitcher> logger)
    {
        _writer = writer;
        _directories = directories;
        _keys = keys;
        _participants = participants.ToList();
        _crash = crash;
        _logger = logger;
    }

    /// <summary>
    /// Selects the database that rollback would keep, without performing the switch.
    /// </summary>
    internal static string CommittedDatabasePath(string database)
    {
        var folder = Path.GetDirectoryName(database)!;
        var before = Path.Combine(folder, BeforeRestoreName);
        if (File.Exists(Path.Combine(folder, StateFileName)) && File.Exists(before) &&
            (!File.Exists(database) || !File.Exists(Path.Combine(folder, RestoreBuilder.RestoreDatabaseName))))
            return before;
        return database;
    }

    /// <summary>
    /// Whether a switch was neither finished nor undone: which database is the library is decided by the rollback only.
    /// </summary>
    internal static bool IsUnfinished(IAppDirectories directories) => File.Exists(Path.Combine(directories.DatabaseDirectory, StateFileName));

    /// <summary>
    /// Whether an unfinished switch left the library under its other name and nothing in its place.
    /// </summary>
    internal static bool IsLibraryAway(string database) => !File.Exists(database) && CommittedDatabasePath(database) != database;

    /// <summary>
    /// Whether the file is a library and not an empty database that somebody opened in its place; null when that cannot be told now.
    /// </summary>
    internal static bool? HasLibrary(string database)
    {
        if (!File.Exists(database))
        {
            return false;
        }

        try
        {
            using var probe = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            probe.Open();
            return probe.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'track'") > 0;
        }
        catch (SqliteException exception)
        {
            // SQLITE_NOTADB is an answer, everything else is not.
            return exception.SqliteErrorCode == 26 ? false : null;
        }
    }

    private string DatabasePath => _writer.Database.Path;

    private string StatePath => Path.Combine(_directories.DatabaseDirectory, StateFileName);

    private string RestorePath => Path.Combine(_directories.DatabaseDirectory, RestoreBuilder.RestoreDatabaseName);

    private string BeforeRestorePath => Path.Combine(_directories.DatabaseDirectory, BeforeRestoreName);

    /// <summary>
    /// Makes the built database the library: participants let go, the file is replaced while the writer is detached, the data
    /// key of a restored private part becomes this phone's key, participants start again.
    /// </summary>
    /// <param name="build">
    /// A successful <see cref="RestoreBuilder"/> result.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the restored database is now <c>library.db</c>; <see langword="false"/> when the switch
    /// failed and the old database is back.
    /// </returns>
    public Task<bool> SwitchAsync(RestoreBuildResult build) => RunAsync(() => Replace(build));

    /// <summary>
    /// Finishes a rollback that an earlier start or restore could not end. Nothing may be built or switched before that: the
    /// files of the two restores would be taken for each other.
    /// </summary>
    /// <returns>
    /// Whether no unfinished switch is left.
    /// </returns>
    public async Task<bool> FinishRollbackAsync()
    {
        return !IsUnfinished(_directories) || await RunAsync(() =>
        {
            if (!RollBack())
            {
                throw new IOException("An earlier restore is still not undone.");
            }
        }).ConfigureAwait(false);
    }

    private async Task<bool> RunAsync(Action replace)
    {
        var switched = false;
        var notified = new List<IRestoreParticipant>();
        try
        {
            foreach (var participant in _participants)
            {
                notified.Add(participant);
                await participant.BeforeSwitchAsync().ConfigureAwait(false);
            }

            await _writer.RunDetachedAsync(() =>
            {
                replace();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            switched = true;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Replace has put the old database and keys back itself; a refused detach changed nothing.
            _logger.LogError(exception, "The restored database could not be put in place.");
            return false;
        }
        finally
        {
            foreach (var participant in Enumerable.Reverse(notified))
            {
                try
                {
                    await participant.AfterSwitchAsync(switched).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogWarning(exception, "A part of the app could not resume after the restore.");
                }
            }
        }
    }

    /// <summary>
    /// Undoes a switch that a kill interrupted (the state file is still there) and removes a build that was never switched; runs at
    /// start, before the database is opened. A restore commits only when the state file is removed, so the old database and the
    /// old keys come back in every case before that.
    /// </summary>
    /// <returns>
    /// What was found.
    /// </returns>
    public RecoveryOutcome RecoverAtStartup()
    {
        if (File.Exists(StatePath))
        {
            return RollBack() ? RecoveryOutcome.SwitchUndone : RecoveryOutcome.RollbackUnfinished;
        }

        // A kill between the removal of the state file and the cleanup leaves only the copy of the earlier keys.
        _keys.CommitAdopt();
        if (File.Exists(RestorePath))
        {
            PartBuilderCleanup(RestorePath);
            return RecoveryOutcome.UnfinishedBuildRemoved;
        }

        return RecoveryOutcome.Nothing;
    }

    private void Replace(RestoreBuildResult build)
    {
        var database = DatabasePath;
        try
        {
            // The old database is quiet now (publications are paused, the log is merged): this is the moment its phone state is
            // copied, so no job that finished a second ago is lost.
            RestoreBuilder.CarryOverPhoneState(RestorePath, database);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Nothing is switched yet, so there is nothing to put back: an older replaced database must not be taken for this one's.
            PartBuilderCleanup(RestorePath);
            throw;
        }

        try
        {
            File.WriteAllText(StatePath, "switching");
            _crash.Reach(CrashSteps.RestoreStateWritten);
            Backup.PartBuilder.DeleteDatabaseFiles(BeforeRestorePath);
            File.Move(database, BeforeRestorePath);
            Backup.PartBuilder.DeleteDatabaseFiles(database);
            _crash.Reach(CrashSteps.RestoreOldMoved);
            File.Move(RestorePath, database);
            _crash.Reach(CrashSteps.RestoreNewMoved);
            AdoptKey(build);
            _crash.Reach(CrashSteps.RestoreKeyAdopted);
            File.Delete(StatePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogError(exception, "The switch to the restored database failed; the old database comes back.");
            RollBack();
            throw;
        }

        _keys.CommitAdopt();
    }

    /// <summary>
    /// Puts the old database and the old keys back, whichever step the switch had reached, and removes the state file.
    /// </summary>
    /// <returns>
    /// Whether that ended; if not, the state file stays and the next start or restore goes on.
    /// </returns>
    private bool RollBack()
    {
        try
        {
            var database = DatabasePath;
            if (File.Exists(RestorePath))
            {
                // The restored database was not moved in yet: the old one is the live one, or sits under its other name.
                if (File.Exists(BeforeRestorePath) && !(HasLibrary(database) ?? throw new IOException("The database could not be read.")))
                {
                    Backup.PartBuilder.DeleteDatabaseFiles(database);
                    File.Move(BeforeRestorePath, database);
                }
            }
            else if (File.Exists(BeforeRestorePath))
            {
                // The restored database is in place already: it goes, the old one returns.
                Backup.PartBuilder.DeleteDatabaseFiles(database);
                File.Move(BeforeRestorePath, database);
            }

            // The build goes last: with the state file still there its absence means that it was moved in, and a restart would
            // put the database replaced by an earlier restore over the live one.
            _keys.RollbackAdopt();
            File.Delete(StatePath);
            PartBuilderCleanup(RestorePath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "The old database could not be put back; the next start recovers it.");
            return false;
        }
    }

    private void AdoptKey(RestoreBuildResult build)
    {
        if (build.DataKey is not { } key || build.Wrap is not { } wrap)
        {
            return;
        }

        try
        {
            _keys.BeginAdopt(key, wrap);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or IOException or UnauthorizedAccessException))
        {
            // Whatever the phone's key store throws, the switch is refused as a whole.
            throw new IOException("The restored data key could not be stored.", exception);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    private static void PartBuilderCleanup(string path)
    {
        Backup.PartBuilder.DeleteDatabaseFiles(path);
    }
}

/// <summary>
/// What <see cref="RestoreSwitcher.RecoverAtStartup"/> found.
/// </summary>
public enum RecoveryOutcome
{
    /// <summary>
    /// No restore was in progress.
    /// </summary>
    Nothing,

    /// <summary>
    /// A restore built a database but was killed before the switch: the leftover is removed.
    /// </summary>
    UnfinishedBuildRemoved,

    /// <summary>
    /// The switch was started and killed before it committed: the old database and the old keys are back.
    /// </summary>
    SwitchUndone,

    /// <summary>
    /// The same, but the old database or the old keys could not be put back yet.
    /// </summary>
    RollbackUnfinished,
}
