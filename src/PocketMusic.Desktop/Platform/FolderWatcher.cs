using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Follows the changes other programs make in the folder with the music, and whether its disk is connected.
/// </summary>
internal sealed class FolderWatcher : IDisposable
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    private readonly DesktopStorage _storage;
    private readonly ITimer _check;
    private readonly ICollectionStatus _status;
    private readonly CollectionChangeHints _hints;
    private readonly ILogger<FolderWatcher> _logger;
    private readonly Lock _gate = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private string? _watched;
    private bool _disposed;

    /// <summary>
    /// Begins to watch as soon as the library is ready.
    /// </summary>
    /// <param name="storage">
    /// The folder with the music.
    /// </param>
    /// <param name="status">
    /// The state of the library.
    /// </param>
    /// <param name="hints">
    /// Hears the changes.
    /// </param>
    /// <param name="clock">
    /// The clock of the looks at the disk.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public FolderWatcher(DesktopStorage storage, ICollectionStatus status, CollectionChangeHints hints, TimeProvider clock, ILogger<FolderWatcher> logger)
    {
        _storage = storage;
        _status = status;
        _hints = hints;
        _logger = logger;
        _status.StatusChanged += OnChanged;
        _storage.Changed += OnChanged;
        OnChanged(null, EventArgs.Empty);
        // The next look is asked for after the last one: a disk that answers slowly is not asked twice at once.
        _check = clock.CreateTimer(_ => Look(), null, CheckEvery, Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _check.Dispose();
        _status.StatusChanged -= OnChanged;
        _storage.Changed -= OnChanged;
        lock (_gate)
        {
            _disposed = true;
            Stop();
        }
    }

    private void Look()
    {
        try
        {
            _storage.Check();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The disk of the music folder could not be looked at.");
        }

        _check.Change(CheckEvery, Timeout.InfiniteTimeSpan);
    }

    // Watching a large tree on Linux goes through its folders: not on the caller's thread.
    private void OnChanged(object? sender, EventArgs args) => _ = Task.Run(Sync);

    private void Sync()
    {
        lock (_gate)
        {
            // Asked for before the end, begun after it.
            if (_disposed)
                return;
            var wanted = _status.Status == CollectionStatus.Ready && _storage is { HasCollectionAccess: true, IsMounted: true } ? _storage.LibraryRoot : null;
            if (wanted == _watched)
                return;
            Stop();
            _watched = wanted;
            if (wanted is null)
                return;
            foreach (var root in new[] { wanted, CollectionPaths.Inbox(_storage.CollectionRoot) }.Where(Directory.Exists))
                Watch(root);
        }
    }

    private void Watch(string root)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            // A file moved in from another folder only appears, and no word that it was closed ever follows. One that is still being copied
            // goes on to change, and every change puts the scan off.
            watcher.Created += (_, e) => Tell(e.FullPath, Directory.Exists(e.FullPath) ? CollectionEventKind.Created : CollectionEventKind.MovedIn);
            watcher.Changed += (_, e) =>
            {
                if (!Directory.Exists(e.FullPath))
                    Tell(e.FullPath, CollectionEventKind.Written);
            };
            watcher.Deleted += (_, e) => Tell(e.FullPath, CollectionEventKind.Deleted);
            watcher.Renamed += (_, e) =>
            {
                Tell(e.OldFullPath, CollectionEventKind.MovedOut);
                Tell(e.FullPath, CollectionEventKind.MovedIn);
            };
            watcher.Error += (_, e) =>
            {
                _logger.LogWarning($"Changes of the folder were lost ({e.GetException().GetType().Name}); the library is scanned anew.");
                _hints.RequestFullScan();
            };
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            watcher?.Dispose();
            // The limit of watched folders of the system: changes are found by the scan at the next start.
            _logger.LogWarning($"The folder cannot be watched ({exception.GetType().Name}).");
        }
    }

    private void Tell(string path, CollectionEventKind kind)
    {
        try
        {
            _hints.OnEvent(path, kind, Directory.Exists(path));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A change of the folder could not be handled.");
        }
    }

    private void Stop()
    {
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
        _watched = null;
    }
}
