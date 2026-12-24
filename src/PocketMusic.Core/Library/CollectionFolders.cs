using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library;

/// <summary>
/// Creates <c>Music/PocketMusic/Library</c> and <c>Inbox</c> when access is granted; never touches files in them.
/// </summary>
public sealed class CollectionFolders
{
    private readonly IPublishFileSystem _files;
    private readonly IStorageAccess _storage;
    private readonly ILogger<CollectionFolders> _logger;

    public CollectionFolders(IStorageAccess storage, ILogger<CollectionFolders> logger, IPublishFileSystem files)
    {
        _files = CollectionFileSystem.Of(files, storage);
        _storage = storage;
        _logger = logger;
    }

    /// <summary>
    /// Creates the missing folders.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when a folder could not be created (no space or a storage error).
    /// </returns>
    public bool TryEnsure()
    {
        try
        {
            _files.CreateDirectory(CollectionPaths.Library(_storage.CollectionRoot));
            _files.CreateDirectory(CollectionPaths.Inbox(_storage.CollectionRoot));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("{Code} Collection folders could not be created ({Reason}): {Path}", LibraryCodes.FolderFailed, exception.Message, _storage.CollectionRoot);
            return false;
        }
    }
}
