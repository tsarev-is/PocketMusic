namespace PocketMusic.Core.Platform;

/// <summary>
/// The app's private folders: the database, the data that must survive cache cleaning, and working files.
/// </summary>
public interface IAppDirectories
{
    /// <summary>
    /// Folder of <c>library.db</c> and its copies (on Android <c>filesDir/db</c>).
    /// </summary>
    string DatabaseDirectory { get; }

    /// <summary>
    /// Folder the system neither clears nor backs up (on Android <c>noBackupFilesDir</c>).
    /// </summary>
    string NoBackupDirectory { get; }

    /// <summary>
    /// Folder of the staging copies, one subfolder per publication job.
    /// </summary>
    string StagingDirectory { get; }

    /// <summary>
    /// Folder of the backup key files.
    /// </summary>
    string KeysDirectory { get; }

    /// <summary>
    /// Folder of temporary files of a snapshot or a restore.
    /// </summary>
    string WorkDirectory { get; }

    /// <summary>
    /// Temporary files which the system may evict.
    /// </summary>
    string CacheDirectory => WorkDirectory;
}

/// <summary>
/// <see cref="IAppDirectories"/> derived from two roots; the Android implementation and the tests use it.
/// </summary>
public sealed class AppDirectories : IAppDirectories
{
    /// <summary>
    /// Creates the folders' layout.
    /// </summary>
    /// <param name="filesDirectory">
    /// Absolute path of the app's files folder.
    /// </param>
    /// <param name="noBackupDirectory">
    /// Absolute path of the folder that is neither cleared nor backed up.
    /// </param>
    /// <param name="cacheDirectory">
    /// Optional system cache folder.
    /// </param>
    public AppDirectories(string filesDirectory, string noBackupDirectory, string? cacheDirectory = null)
    {
        DatabaseDirectory = Path.Combine(filesDirectory, "db");
        NoBackupDirectory = noBackupDirectory;
        StagingDirectory = Path.Combine(noBackupDirectory, "staging");
        KeysDirectory = Path.Combine(noBackupDirectory, "keys");
        WorkDirectory = Path.Combine(noBackupDirectory, "work");
        CacheDirectory = cacheDirectory ?? WorkDirectory;
    }

    /// <inheritdoc />
    public string DatabaseDirectory { get; }

    /// <inheritdoc />
    public string NoBackupDirectory { get; }

    /// <inheritdoc />
    public string StagingDirectory { get; }

    /// <inheritdoc />
    public string KeysDirectory { get; }

    /// <inheritdoc />
    public string WorkDirectory { get; }

    /// <summary>
    /// Temporary files which the system may evict.
    /// </summary>
    public string CacheDirectory { get; }
}
