using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library;

/// <summary>
/// A file-system event reported by the folder observer.
/// </summary>
public enum CollectionEventKind
{
    /// <summary>
    /// A file was closed after writing.
    /// </summary>
    Written,

    /// <summary>
    /// A file or folder was moved in or renamed to this name.
    /// </summary>
    MovedIn,

    /// <summary>
    /// A file or folder was moved away or renamed from this name.
    /// </summary>
    MovedOut,

    /// <summary>
    /// A file or folder was deleted.
    /// </summary>
    Deleted,

    /// <summary>
    /// A file or folder was created (a file may still be being written).
    /// </summary>
    Created,
}

/// <summary>
/// Turns folder observer events into scans: each <c>Library/</c> folder is scanned after <see cref="Quiet"/> of silence
/// in that folder, so a busy folder never delays another; a folder with a file still being written (created, not yet
/// closed) waits for it, up to <see cref="MaxOpenWait"/>. New files in <c>Inbox/</c> go to <see cref="IInboxSink"/>.
/// Events are only hints: what they miss, the next start-up scan finds.
/// </summary>
public sealed class CollectionChangeHints : IDisposable
{
    /// <summary>
    /// Silence in a folder after its last event before the folder is scanned.
    /// </summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Longest wait for a created file to be closed; after it the file no longer holds its folder back.
    /// </summary>
    public static readonly TimeSpan MaxOpenWait = TimeSpan.FromMinutes(5);

    private readonly IStorageAccess _storage;
    private readonly ILibraryScanner _scanner;
    private readonly IInboxSink _inbox;
    private readonly TimeProvider _time;
    private readonly ILogger<CollectionChangeHints> _logger;
    private readonly ITimer _timer;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _deadlines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _open = new(StringComparer.Ordinal);

    public CollectionChangeHints(IStorageAccess storage, ILibraryScanner scanner, IInboxSink inbox, TimeProvider time, ILogger<CollectionChangeHints> logger)
    {
        _storage = storage;
        _scanner = scanner;
        _inbox = inbox;
        _time = time;
        _logger = logger;
        _timer = time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Handles one event.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file or folder.
    /// </param>
    /// <param name="kind">
    /// What happened.
    /// </param>
    /// <param name="isDirectory">
    /// Whether the path is a folder.
    /// </param>
    public void OnEvent(string path, CollectionEventKind kind, bool isDirectory)
    {
        var name = Path.GetFileName(path);
        if (IsTemporaryName(name))
        {
            return;
        }

        var inbox = CollectionPaths.Inbox(_storage.CollectionRoot);
        if (CollectionPaths.IsInside(path, inbox))
        {
            if (!isDirectory && kind is CollectionEventKind.Written or CollectionEventKind.MovedIn)
            {
                _inbox.OnInboxFile(path);
            }

            return;
        }

        var library = CollectionPaths.Library(_storage.CollectionRoot);
        if (!CollectionPaths.IsInside(path, library) || HasHiddenComponent(path, library))
        {
            return;
        }

        var now = _time.GetUtcNow();
        var folder = isDirectory && kind is CollectionEventKind.Created or CollectionEventKind.MovedIn
            ? path
            : Path.GetDirectoryName(path) ?? library;
        lock (_lock)
        {
            if (!isDirectory)
            {
                if (kind == CollectionEventKind.Created)
                {
                    // The file is still being written; its CLOSE_WRITE (or the rename of a temporary file) follows.
                    _open[path] = now;
                }
                else
                {
                    _open.Remove(path);
                }
            }

            _deadlines[folder] = now + Quiet;
            ScheduleLocked(now);
        }
    }

    /// <summary>
    /// Asks for a scan of the whole <c>Library/</c> (the observer lost track, for example after an inotify limit).
    /// </summary>
    public void RequestFullScan()
    {
        _ = _scanner.RequestScanAsync(ScanScope.Full);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer.Dispose();
    }

    internal static bool IsTemporaryName(string name) => name.StartsWith('.') || (name.StartsWith("~syncthing~", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal));

    private static bool HasHiddenComponent(string path, string library)
    {
        var relative = Path.GetRelativePath(library, path);
        return relative.Split(Path.DirectorySeparatorChar).Any(part => part.StartsWith('.') && part != "." && part != "..");
    }

    private void Flush()
    {
        List<string> due;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var stale in _open.Where(o => now - o.Value >= MaxOpenWait).Select(o => o.Key).ToList())
            {
                _open.Remove(stale);
            }

            var busy = _open.Keys.Select(p => Path.GetDirectoryName(p) ?? string.Empty).ToHashSet(StringComparer.Ordinal);
            due = _deadlines.Where(d => d.Value <= now && !busy.Contains(d.Key)).Select(d => d.Key).ToList();
            foreach (var folder in due)
            {
                _deadlines.Remove(folder);
            }

            ScheduleLocked(now);
        }

        if (due.Count == 0)
        {
            return;
        }

        _logger.LogDebug("Change hints: scanning {Count} folders.", due.Count);
        _ = _scanner.RequestScanAsync(ScanScope.ForFolders(due));
    }

    private void ScheduleLocked(DateTimeOffset now)
    {
        if (_deadlines.Count == 0)
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        var busy = _open.Keys.Select(p => Path.GetDirectoryName(p) ?? string.Empty).ToHashSet(StringComparer.Ordinal);
        var next = _deadlines
            .Select(d => busy.Contains(d.Key) ? Max(d.Value, OpenExpiry(d.Key)) : d.Value)
            .Min();
        var delay = next - now;
        _timer.Change(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private DateTimeOffset OpenExpiry(string folder)
    {
        return _open.Where(o => string.Equals(Path.GetDirectoryName(o.Key), folder, StringComparison.Ordinal)).Min(o => o.Value) + MaxOpenWait;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b)
    {
        return a > b ? a : b;
    }
}
