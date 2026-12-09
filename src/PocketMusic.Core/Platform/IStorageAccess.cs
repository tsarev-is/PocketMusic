namespace PocketMusic.Core.Platform;

/// <summary>
/// Access to the shared storage that holds the collection folder <c>Music/PocketMusic</c>.
/// </summary>
public interface IStorageAccess
{
    /// <summary>
    /// Whether the app holds the "All files access" permission.
    /// </summary>
    bool HasAllFilesAccess { get; }

    /// <summary>
    /// Whether the shared storage is mounted and readable.
    /// </summary>
    bool IsMounted { get; }

    /// <summary>
    /// Absolute path of <c>Music/PocketMusic</c>; the folder may not exist yet.
    /// </summary>
    string CollectionRoot { get; }

    /// <summary>
    /// Opens the system screen where the owner grants "All files access" to the app.
    /// </summary>
    void RequestAccess();

    /// <summary>
    /// Raised when the app returns from the system screen opened by <see cref="RequestAccess"/>, and whenever
    /// <see cref="HasAllFilesAccess"/> or <see cref="IsMounted"/> changes.
    /// </summary>
    event EventHandler? Changed;
}
