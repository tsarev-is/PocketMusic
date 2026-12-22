using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Inbox;

/// <summary>
/// Takes the files reported from <c>Inbox/</c> into publication only after their size and modification time have not
/// changed for 10 s (Syncthing or the owner may still be writing).
/// </summary>
public sealed class InboxStabilityTracker : IInboxSink, IDisposable
{
    /// <summary>
    /// How often the waiting files are looked at.
    /// </summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a file must stay unchanged.
    /// </summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The longest pause between the attempts at a folder that cannot be received, for example on a full phone.
    /// </summary>
    internal static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(10);

    private readonly ImportService? _import;
    private readonly IPublishRequests _publisher;
    private readonly IPublishFileSystem _files;
    private readonly TimeProvider _time;
    private readonly ILogger<InboxStabilityTracker> _logger;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly ITimer _timer;
    private int _polling;
    private bool _ticking;

    /// <summary>
    /// Creates the tracker and starts its timer.
    /// </summary>
    /// <param name="publisher">
    /// Where a quiet file goes.
    /// </param>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="time">
    /// Clock and timer source.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public InboxStabilityTracker(IPublishRequests publisher, IPublishFileSystem files, TimeProvider time, ILogger<InboxStabilityTracker> logger, ImportService? import = null)
    {
        _import = import;
        _publisher = publisher;
        _files = files;
        _time = time;
        _logger = logger;
        _timer = time.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Number of files that wait for quiet or for publication.
    /// </summary>
    public int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <inheritdoc />
    public void OnInboxFile(string path)
    {
        if (CollectionChangeHints.IsTemporaryName(Path.GetFileName(path))) return;
        Entry entry;
        lock (_lock)
        {
            if (_entries.ContainsKey(path)) return;
            entry = new Entry(_time.GetTimestamp());
            _entries.Add(path, entry);
            if (!_ticking) SetTimer();
        }
        try
        {
            var stamp = _files.GetStamp(path);
            lock (_lock)
            {
                if (_entries.GetValueOrDefault(path) == entry && entry.Stamp is null) entry.Stamp = stamp;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Could not read the initial Inbox stamp for {Path}.", path);
        }
    }

    /// <summary>
    /// One look at the waiting files; the timer calls it every <see cref="PollInterval"/>.
    /// </summary>
    public void Tick()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0) return;
        try { Poll(); }
        finally
        {
            Volatile.Write(ref _polling, 0);
            lock (_lock) SetTimer();
        }
    }

    // The timer ticks only while a file waits for quiet: an empty Inbox must not wake the phone, and a folder that failed has its own pause.
    // Called under the lock.
    private void SetTimer()
    {
        var waiting = _entries.Values.Where(entry => !entry.InFlight).ToArray();
        var pause = waiting.Length == 0 ? Timeout.InfiniteTimeSpan : waiting.Min(RetryIn);
        var ticking = waiting.Length > 0 && pause <= PollInterval;
        if (ticking && _ticking) return;
        _ticking = ticking;
        _timer.Change(ticking ? PollInterval : pause, PollInterval);
    }

    private TimeSpan RetryIn(Entry entry) => entry.Pause - _time.GetElapsedTime(entry.FailedAt);

    private void Poll()
    {
        var ready = new List<(string Path, FileStamp Stamp)>();
        KeyValuePair<string, Entry>[] waiting;
        lock (_lock) waiting = _entries.Where(pair => !pair.Value.InFlight && RetryIn(pair.Value) <= TimeSpan.Zero).ToArray();
        foreach (var (path, entry) in waiting)
        {
            FileStamp? stamp;
            try { stamp = _files.GetStamp(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(exception, "Inbox is temporarily unavailable.");
                continue;
            }
            lock (_lock)
            {
                if (_entries.GetValueOrDefault(path) != entry) continue;
                if (stamp is null)
                {
                    _entries.Remove(path);
                    continue;
                }

                if (stamp != entry.Stamp)
                {
                    entry.Stamp = stamp;
                    entry.StableSince = _time.GetTimestamp();
                    continue;
                }

                if (_time.GetElapsedTime(entry.StableSince) >= QuietPeriod)
                {
                    ready.Add((path, stamp.Value));
                }
            }
        }
        lock (_lock)
        {
            if (_import is not null && ready.Count > 0)
            {
                var readyPaths = ready.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
                var busyFolders = _entries.Where(e => !readyPaths.Contains(e.Key))
                    .Select(e => Path.GetDirectoryName(e.Key)).ToHashSet(StringComparer.Ordinal);
                ready.RemoveAll(e => !FolderFinder.HasAudioExtension(e.Path) && busyFolders.Contains(Path.GetDirectoryName(e.Path)));
            }
            foreach (var (path, _) in ready) _entries[path].InFlight = true;
        }

        if (_import is not null)
        {
            foreach (var folder in ready.GroupBy(e => Path.GetDirectoryName(e.Path)))
                _ = ReceiveFolderAsync(folder.ToList());
            return;
        }
        foreach (var (path, stamp) in ready)
        {
            _ = PublishAsync(path, stamp);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer.Dispose();
    }

    private async Task ReceiveFolderAsync(List<(string Path, FileStamp Stamp)> entries)
    {
        try
        {
            await _import!.ReceiveInboxAsync(entries).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            lock (_lock)
            {
                foreach (var (path, _) in entries)
                {
                    var entry = _entries[path];
                    entry.InFlight = false;
                    var pause = QuietPeriod * Math.Pow(2, Math.Min(entry.Failures++, 10));
                    entry.FailedAt = _time.GetTimestamp();
                    entry.Pause = pause < LongestRetry ? pause : LongestRetry;
                }

                SetTimer();
            }
            _logger.LogWarning(exception, "An Inbox folder could not be staged.");
            return;
        }
        foreach (var (path, stamp) in entries)
        {
            lock (_lock) _entries.Remove(path);
            try
            {
                if (_files.GetStamp(path) is { } current && current != stamp)
                    OnInboxFile(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(e, "Could not recheck staged Inbox file {Path}.", path);
            }
        }
    }

    private async Task PublishAsync(string path, FileStamp quietStamp)
    {
        PublishResult? result = null;
        try
        {
            result = await _publisher.PublishAsync(new PublishRequest(PublishKind.Inbox, path, Staging: false, RemoveSourceAfterPublish: true, ExpectedStamp: quietStamp)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "An Inbox file could not be published: {Path}", path);
        }

        lock (_lock)
        {
            if (!_entries.TryGetValue(path, out var entry))
            {
                return;
            }

            entry.InFlight = false;
            if (result is { IsSuccess: true })
            {
                _entries.Remove(path);
            }
            else if (result is { Outcome: PublishOutcome.SourceChanged })
            {
                // Changed while it was copied: wait for 10 s of quiet again.
                entry.Stamp = quietStamp;
                entry.StableSince = _time.GetTimestamp();
                SetTimer();
            }
            else
            {
                _entries.Remove(path);
                _logger.LogWarning("{Code} Inbox file not published: {Path}", result?.ErrorCode ?? PublishCodes.IoError, path);
            }
        }
    }

    // The moments are timestamps, not times of day: the owner or the network can set the clock at any time.
    private sealed class Entry(long now)
    {
        public FileStamp? Stamp { get; set; }

        public long StableSince { get; set; } = now;

        public long FailedAt { get; set; } = now;

        public TimeSpan Pause { get; set; }

        public int Failures { get; set; }

        public bool InFlight { get; set; }
    }
}
