namespace PocketMusic.Core.Platform;

/// <summary>
/// Debug hook that kills the process at a named step of the publication protocol; the release build does nothing.
/// </summary>
public interface ICrashPoint
{
    /// <summary>
    /// Called when the protocol reaches a step; the implementation may kill the process.
    /// </summary>
    /// <param name="step">
    /// <see cref="CrashSteps"/> value.
    /// </param>
    void Reach(string step);
}

/// <summary>
/// Names of the steps where <see cref="ICrashPoint"/> is called.
/// </summary>
public static class CrashSteps
{
    /// <summary>
    /// While <c>.part</c> is being written.
    /// </summary>
    public const string Copying = "copying";

    /// <summary>
    /// After the journal says <c>copied</c>.
    /// </summary>
    public const string Copied = "copied";

    /// <summary>
    /// After the file got its final name and the journal says <c>renamed</c>.
    /// </summary>
    public const string Renamed = "renamed";

    /// <summary>
    /// After the transaction that says <c>published</c>, before staging and the source are removed.
    /// </summary>
    public const string Published = "published";

    /// <summary>
    /// Backup: files are changing places, so the library cannot be copied yet.
    /// </summary>
    public const string BackupUnsettled = "backup.unsettled";

    /// <summary>
    /// Backup: the consistent copy of the library is taken, the parts are not derived from it yet.
    /// </summary>
    public const string BackupSnapshotTaken = "backup.snapshot";

    /// <summary>
    /// Backup: both parts are written under hidden temporary names and checked, none has its final name yet.
    /// </summary>
    public const string BackupTemporary = "backup.tmp";

    /// <summary>
    /// Backup: the private part has its final name, the open part has not.
    /// </summary>
    public const string BackupPrivateRenamed = "backup.private";

    /// <summary>
    /// Backup: both parts have their final names, old snapshots are not removed yet.
    /// </summary>
    public const string BackupOpenRenamed = "backup.open";

    /// <summary>
    /// Restore: <c>restore.state</c> says <c>switching</c>, no file has moved yet.
    /// </summary>
    public const string RestoreStateWritten = "restore.state";

    /// <summary>
    /// Restore: <c>library.db</c> is moved to <c>library.before-restore.db</c>, the restored database is not in place yet.
    /// </summary>
    public const string RestoreOldMoved = "restore.old";

    /// <summary>
    /// Restore: the restored database is <c>library.db</c>, the key is not stored yet.
    /// </summary>
    public const string RestoreNewMoved = "restore.new";

    /// <summary>
    /// Restore: the restored key is stored, <c>restore.state</c> is not removed yet.
    /// </summary>
    public const string RestoreKeyAdopted = "restore.key";
}

/// <summary>
/// The default <see cref="ICrashPoint"/>: never crashes.
/// </summary>
public sealed class NoCrashPoint : ICrashPoint
{
    /// <inheritdoc />
    public void Reach(string step)
    {
    }
}
