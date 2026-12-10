using System.Threading.Channels;
using Android.OS;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Watches <c>Library/</c>, <c>Inbox/</c> and their subfolders with <see cref="FileObserver"/> and passes the events to
/// <see cref="CollectionChangeHints"/>. Watching starts when the collection becomes available (the folders exist) and
/// stops when it goes away. Folder listing and observer registration run on one background worker, never on the main
/// looper. Too many folders for inotify: only the two roots are watched and the whole <c>Library/</c> is rescanned
/// each time the app comes to the foreground.
/// </summary>
internal sealed class CollectionWatcher : IDisposable
{
    /// <summary>
    /// Most folders watched one by one (the default inotify limit is 8 192 watches per user, shared with other apps).
    /// <see cref="FileObserver"/> does not report a failed registration, so crossing this number, at start or as new
    /// folders arrive, is what switches the watcher to the roots.
    /// </summary>
    private const int MaxWatchedFolders = 4096;

    private const FileObserverEvents Mask = FileObserverEvents.CloseWrite | FileObserverEvents.MovedTo
        | FileObserverEvents.MovedFrom | FileObserverEvents.Delete | FileObserverEvents.Create
        | FileObserverEvents.DeleteSelf | FileObserverEvents.MoveSelf;

    // inotify IN_ISDIR: Android passes it in the event mask together with the event bit.
    private const int IsDirectoryFlag = 0x40000000;

    private readonly IStorageAccess _storage;
    private readonly ICollectionStatus _status;
    private readonly CollectionChangeHints _hints;
    private readonly ILogger<CollectionWatcher> _logger;
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, FolderObserver> _observers = new(StringComparer.Ordinal);
    private readonly IPublishFileSystem _files;
    private bool _limited;

    public CollectionWatcher(IStorageAccess storage, ICollectionStatus status, CollectionChangeHints hints, ILogger<CollectionWatcher> logger, IPublishFileSystem files)
    {
        _files = files;
        _storage = storage;
        _status = status;
        _hints = hints;
        _logger = logger;
        _ = Task.Run(RunWorkerAsync);
        _status.StatusChanged += OnStatusChanged;
        _storage.Changed += OnStorageChanged;
        Post(Sync);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _status.StatusChanged -= OnStatusChanged;
        _storage.Changed -= OnStorageChanged;
        Post(StopAll);
        _work.Writer.TryComplete();
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        Post(Sync);
    }

    private void OnStorageChanged(object? sender, EventArgs e)
    {
        Post(() =>
        {
            Sync();
            if (_limited && _observers.Count > 0)
            {
                _hints.RequestFullScan();
            }
        });
    }

    private void Post(Action action)
    {
        _work.Writer.TryWrite(action);
    }

    private async Task RunWorkerAsync()
    {
        await foreach (var action in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Collection watcher step failed.");
            }
        }
    }

    // Worker thread only from here on.
    private void Sync()
    {
        var available = _status.Status == CollectionStatus.Ready && _storage.HasCollectionAccess && _storage.IsMounted;
        if (!available)
        {
            StopAll();
        }
        else if (_observers.Count == 0)
        {
            StartAll();
        }
    }

    private void StartAll()
    {
        var roots = Roots().Where(_files.DirectoryExists).ToList();
        var folders = new List<string>();
        foreach (var root in roots)
        {
            folders.Add(root);
            folders.AddRange(Subfolders(root));
        }

        _limited = folders.Count > MaxWatchedFolders;
        if (_limited)
        {
            _logger.LogWarning("{Code} {Count} folders exceed the watch limit; watching the roots only.", LibraryCodes.WatchLimited, folders.Count);
            folders = roots;
        }

        foreach (var folder in folders)
        {
            Watch(folder);
        }

        _logger.LogDebug("Watching {Count} collection folders.", _observers.Count);

        // Events that happened before the observers were registered: Inbox files are reported as they are,
        // Library changes are covered by the start-up scan that follows the collection becoming available.
        ReportInboxFiles(CollectionPaths.Inbox(_storage.CollectionRoot));
    }

    private void StopAll()
    {
        foreach (var observer in _observers.Values)
        {
            observer.StopWatching();
            observer.Dispose();
        }

        _observers.Clear();
        _limited = false;
    }

    private void Watch(string folder)
    {
        if (_observers.ContainsKey(folder))
        {
            return;
        }

        var observer = new FolderObserver(this, folder);
        observer.StartWatching();
        _observers[folder] = observer;
    }

    private void AddTree(string folder)
    {
        if (_limited || _observers.Count == 0)
        {
            return;
        }

        var tree = new List<string> { folder };
        tree.AddRange(Subfolders(folder));
        if (_observers.Count + tree.Count > MaxWatchedFolders)
        {
            _logger.LogWarning("{Code} New folders exceed the watch limit; watching the roots only.", LibraryCodes.WatchLimited);
            StopAll();
            _limited = true;
            foreach (var root in Roots().Where(_files.DirectoryExists))
            {
                Watch(root);
            }

            _hints.RequestFullScan();
            return;
        }

        foreach (var sub in tree)
        {
            Watch(sub);
        }

        // Files moved in together with the folder raise no events of their own.
        if (CollectionPaths.IsInside(folder, CollectionPaths.Inbox(_storage.CollectionRoot)))
        {
            ReportInboxFiles(folder);
        }
    }

    private void ReportInboxFiles(string folder)
    {
        if (!_files.DirectoryExists(folder))
        {
            return;
        }

        foreach (var sub in Subfolders(folder).Prepend(folder))
        {
            try
            {
                foreach (var file in _files.List(sub).Where(e => !e.IsDirectory).Select(e => e.Path))
                {
                    _hints.OnEvent(file, CollectionEventKind.Written, isDirectory: false);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(exception, "Inbox folder cannot be listed: {Path}", sub);
            }
        }
    }

    private void Forget(string folder)
    {
        foreach (var key in _observers.Keys.Where(k => k == folder || k.StartsWith(folder + "/", StringComparison.Ordinal)).ToList())
        {
            _observers[key].StopWatching();
            _observers[key].Dispose();
            _observers.Remove(key);
        }
    }

    private string[] Roots()
    {
        return [CollectionPaths.Library(_storage.CollectionRoot), CollectionPaths.Inbox(_storage.CollectionRoot)];
    }

    // Observer thread: file hints go straight to the thread-safe hints, folder changes to the worker.
    private void OnEvent(string folder, FileObserverEvents events, string? name)
    {
        try
        {
            if ((events & (FileObserverEvents.DeleteSelf | FileObserverEvents.MoveSelf)) != 0)
            {
                Post(() => Forget(folder));
                return;
            }

            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            var path = Path.Combine(folder, name);
            var isDirectory = ((int)events & IsDirectoryFlag) != 0;
            var kind = Kind(events);
            if (kind is null)
            {
                return;
            }

            if (isDirectory && kind is CollectionEventKind.Created or CollectionEventKind.MovedIn && !name.StartsWith('.'))
            {
                Post(() => AddTree(path));
            }

            _hints.OnEvent(path, kind.Value, isDirectory);
        }
        catch (Exception exception)
        {
            // Observer callbacks run on a system thread: an escaped exception would kill the process.
            _logger.LogError(exception, "Folder event could not be handled: {Folder}/{Name}", folder, name);
        }
    }

    private static CollectionEventKind? Kind(FileObserverEvents events)
    {
        if ((events & FileObserverEvents.CloseWrite) != 0)
        {
            return CollectionEventKind.Written;
        }

        if ((events & FileObserverEvents.MovedTo) != 0)
        {
            return CollectionEventKind.MovedIn;
        }

        if ((events & FileObserverEvents.MovedFrom) != 0)
        {
            return CollectionEventKind.MovedOut;
        }

        if ((events & FileObserverEvents.Delete) != 0)
        {
            return CollectionEventKind.Deleted;
        }

        if ((events & FileObserverEvents.Create) != 0)
        {
            return CollectionEventKind.Created;
        }

        return null;
    }

    private IEnumerable<string> Subfolders(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            IEnumerable<string> children;
            try
            {
                children = _files.List(pending.Pop()).Where(e => e.IsDirectory).Select(e => e.Path).ToList();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (Path.GetFileName(child).StartsWith('.'))
                {
                    continue;
                }

                yield return child;
                pending.Push(child);
            }
        }
    }

    /// <summary>
    /// One observer per folder: an observer over several folders does not say which folder an event came from.
    /// </summary>
    private sealed class FolderObserver : FileObserver
    {
        private readonly CollectionWatcher _owner;
        private readonly string _folder;

        public FolderObserver(CollectionWatcher owner, string folder)
            : base(new Java.IO.File(folder), Mask)
        {
            _owner = owner;
            _folder = folder;
        }

        public override void OnEvent(FileObserverEvents e, string? path)
        {
            _owner.OnEvent(_folder, e, path);
        }
    }
}
