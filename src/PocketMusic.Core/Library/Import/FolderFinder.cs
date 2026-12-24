using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// An audio file found outside the collection.
/// </summary>
/// <param name="Path">
/// Absolute path.
/// </param>
/// <param name="Size">
/// Size in bytes.
/// </param>
public sealed record FoundFile(string Path, long Size);

/// <summary>
/// A folder of the shared storage with audio files: a folder two levels below the root (<c>Download/Music</c>,
/// <c>Telegram/Telegram Audio</c>) with everything under it, or a folder of the top level with its own files.
/// </summary>
/// <param name="Path">
/// Absolute path of the folder.
/// </param>
/// <param name="Name">
/// Path relative to the storage root, shown to the owner.
/// </param>
/// <param name="Files">
/// The audio files that belong to the folder.
/// </param>
public sealed record FoundFolder(string Path, string Name, IReadOnlyList<FoundFile> Files)
{
    /// <summary>
    /// Number of files.
    /// </summary>
    public int FileCount => Files.Count;

    /// <summary>
    /// Total size of the files.
    /// </summary>
    public long TotalBytes => Files.Sum(f => f.Size);

    /// <summary>
    /// Size of the largest file.
    /// </summary>
    public long LargestBytes => Files.Count == 0 ? 0 : Files.Max(f => f.Size);
}

/// <summary>
/// Looks through the shared storage for audio files outside <c>Music/PocketMusic</c>: skips <c>Android/</c>, hidden folders and
/// links, groups the files by their folder two levels below the root, and reports every group as soon as its walk ends.
/// </summary>
public sealed class FolderFinder
{
    private static readonly string[] Extensions = [".mp3", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".webm"];

    private readonly IPhoneMusic? _phone;
    private readonly IStorageAccess _storage;
    private readonly ILogger<FolderFinder> _logger;
    private readonly LibraryDatabase? _library;
    private Dictionary<long, HashSet<string>> _known = [];

    public bool UsesBatchDelete => _phone is not null;
    public bool NeedsReadPermission => _phone is not null && !_storage.HasAudioPermission;

    public Task<bool> RequestReadAsync() => _phone?.RequestReadAsync() ?? Task.FromResult(true);

    /// <summary>
    /// Creates the finder.
    /// </summary>
    /// <param name="storage">
    /// Where the collection folder is; the storage root is two levels above it.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="library">
    /// The library database: a file whose bytes are already published is not offered again, so a second search after a copy finds
    /// only what is new.
    /// </param>
    public FolderFinder(IStorageAccess storage, ILogger<FolderFinder> logger, LibraryDatabase? library = null, IPhoneMusic? phone = null)
    {
        _phone = phone;
        _storage = storage;
        _logger = logger;
        _library = library;
    }

    /// <summary>
    /// The root of the shared storage: <c>Music/PocketMusic</c> lies two levels below it.
    /// </summary>
    public string Root => Path.GetDirectoryName(Path.GetDirectoryName(_storage.CollectionRoot.TrimEnd(Path.DirectorySeparatorChar)))
        ?? _storage.CollectionRoot;

    /// <summary>
    /// Whether the file name has the extension of an audio file the library may take.
    /// </summary>
    /// <param name="path">
    /// A file name or path.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for <c>mp3 m4a aac flac ogg opus webm</c>.
    /// </returns>
    public static bool HasAudioExtension(string path)
    {
        return Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Searches on a background thread of lowered priority; every folder is reported when its walk ends.
    /// </summary>
    /// <param name="onFound">
    /// Called for every folder with audio files, on the search thread.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the search.
    /// </param>
    /// <returns>
    /// A task that completes when the whole storage was walked, or is canceled.
    /// </returns>
    public Task FindAsync(Action<FoundFolder> onFound, CancellationToken cancellationToken)
    {
        return Task.Factory.StartNew(
            () =>
            {
                try
                {
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                }
                catch (Exception exception) when (exception is ThreadStateException or PlatformNotSupportedException)
                {
                    _logger.LogDebug(exception, "The priority of the search thread could not be lowered.");
                }

                Find(onFound, cancellationToken);
            },
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Walks the storage on the calling thread.
    /// </summary>
    /// <param name="onFound">
    /// Called for every folder with audio files.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the walk.
    /// </param>
    public void Find(Action<FoundFolder> onFound, CancellationToken cancellationToken)
    {
        var root = Root.TrimEnd(Path.DirectorySeparatorChar);
        var collection = _storage.CollectionRoot.TrimEnd(Path.DirectorySeparatorChar);
        _known = LoadPublished();
        if (_phone is not null)
        {
            var found = _phone.Query(cancellationToken)
                .Where(f => !Path.GetRelativePath(root, f.Path).StartsWith("Android/", StringComparison.OrdinalIgnoreCase)
                    && !CollectionPaths.IsInside(f.Path, collection) && f.Size > 0 && HasAudioExtension(f.Path)
                    && !f.Path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                    && !Path.GetRelativePath(root, f.Path).Split(Path.DirectorySeparatorChar).Any(n => n.StartsWith('.'))
                    && !IsPublished(f.Path, f.Size));
            foreach (var group in found.GroupBy(f => Path.GetDirectoryName(f.Path)!).OrderBy(g => g.Key, StringComparer.Ordinal))
                onFound(new FoundFolder(group.Key, Path.GetRelativePath(root, group.Key), group.OrderBy(f => f.Path, StringComparer.Ordinal).ToList()));
            return;
        }

        foreach (var top in Subdirectories(root, collection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(Path.GetFileName(top), "Android", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Files lying directly in a top level folder belong to that folder.
            var own = new List<FoundFile>();
            AddOwnFiles(top, own, cancellationToken);
            foreach (var second in Subdirectories(top, collection))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var files = new List<FoundFile>();
                Walk(second, collection, files, cancellationToken);
                Report(root, second, files, onFound);
            }

            Report(root, top, own, onFound);
        }
    }

    /// <summary>
    /// Reads one folder the owner has chosen, with everything below it.
    /// </summary>
    /// <param name="folder">
    /// Absolute path of the folder.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the reading.
    /// </param>
    /// <returns>
    /// The music in it that is not in the collection yet.
    /// </returns>
    public FoundFolder Read(string folder, CancellationToken cancellationToken = default)
    {
        var collection = _storage.CollectionRoot.TrimEnd(Path.DirectorySeparatorChar);
        var files = new List<FoundFile>();
        if (!CollectionPaths.IsInside(folder, collection))
        {
            _known = LoadPublished();
            Walk(folder, collection, files, cancellationToken);
        }

        return new(folder, Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)), files);
    }

    private void Walk(string folder, string collection, List<FoundFile> files, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AddOwnFiles(folder, files, cancellationToken);
        foreach (var child in Subdirectories(folder, collection))
        {
            Walk(child, collection, files, cancellationToken);
        }
    }

    private void AddOwnFiles(string folder, List<FoundFile> files, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.StartsWith('.') || !HasAudioExtension(name))
                {
                    continue;
                }

                var info = new FileInfo(path);
                if (info.Exists && info.Length > 0 && !IsPublished(path, info.Length))
                {
                    files.Add(new FoundFile(path, info.Length));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "{Path} could not be listed.", folder);
        }
    }

    /// <summary>
    /// The sizes and hashes of the published files: a found file can be the same bytes only when a published file has its size.
    /// </summary>
    private Dictionary<long, HashSet<string>> LoadPublished()
    {
        var known = new Dictionary<long, HashSet<string>>();
        if (_library is null)
        {
            return known;
        }

        try
        {
            var rows = _library.ReadAsync(c => c.Query(
                "SELECT size, sha256 FROM file WHERE publish_state = 'published' AND sha256 IS NOT NULL",
                r => (Size: r.GetInt64(0), Hash: r.GetString(1)))).GetAwaiter().GetResult();
            foreach (var (size, hash) in rows)
            {
                if (!known.TryGetValue(size, out var set))
                {
                    known[size] = set = new HashSet<string>(StringComparer.Ordinal);
                }

                set.Add(hash);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The published files could not be listed; the search offers everything it finds.");
        }

        return known;
    }

    private bool IsPublished(string path, long size)
    {
        if (!_known.TryGetValue(size, out var hashes))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024);
            return hashes.Contains(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private List<string> Subdirectories(string folder, string collection)
    {
        var result = new List<string>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
            {
                if (!Path.GetFileName(directory).StartsWith('.') && !CollectionPaths.IsInside(directory, collection) && !IsLink(directory))
                {
                    result.Add(directory);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "{Path} could not be listed.", folder);
        }

        return result;
    }

    private static bool IsLink(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void Report(string root, string folder, List<FoundFile> files, Action<FoundFolder> onFound)
    {
        if (files.Count > 0)
        {
            onFound(new FoundFolder(folder, Path.GetRelativePath(root, folder), files));
        }
    }
}
