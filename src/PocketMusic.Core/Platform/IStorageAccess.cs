using PocketMusic.Core.Library;

namespace PocketMusic.Core.Platform;

/// <summary>
/// Access to the shared storage that holds the collection folder <c>Music/PocketMusic</c>.
/// </summary>
public interface IStorageAccess
{
    /// <summary>
    /// Whether the persisted collection grant includes both reading and writing.
    /// </summary>
    bool HasCollectionAccess { get; }

    /// <summary>
    /// Whether an existing database must wait for its folder grant before startup may modify it.
    /// </summary>
    bool AwaitingUpgradeGrant => false;

    /// <summary>
    /// Whether the last picker result was a different folder.
    /// </summary>
    bool WrongFolderSelected => false;

    /// <summary>
    /// Whether a folder was chosen but its disk is not connected now.
    /// </summary>
    bool FolderIsAway => false;

    /// <summary>
    /// Whether phone-wide audio discovery is permitted.
    /// </summary>
    bool HasAudioPermission => false;

    /// <summary>
    /// Whether the shared storage is mounted and readable.
    /// </summary>
    bool IsMounted { get; }

    /// <summary>
    /// Absolute path of <c>Music/PocketMusic</c>; the folder may not exist yet.
    /// </summary>
    string CollectionRoot { get; }

    /// <summary>
    /// Absolute path of the folder with the music files: <c>Library/</c> of the collection, unless the host keeps them in a
    /// folder of the owner's choice.
    /// </summary>
    string LibraryRoot => CollectionPaths.Library(CollectionRoot);

    /// <summary>
    /// Opens the system screen where the owner grants access to the collection folder.
    /// </summary>
    void RequestAccess();

    /// <summary>
    /// Raised when the app returns from the system screen opened by <see cref="RequestAccess"/>, and whenever
    /// <see cref="HasCollectionAccess"/> or <see cref="IsMounted"/> changes.
    /// </summary>
    event EventHandler? Changed;
}
