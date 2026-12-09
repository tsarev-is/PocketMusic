using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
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

    private readonly IPublishRequests _publisher;
    private readonly IPublishFileSystem _files;
    private readonly TimeProvider _time;
    private readonly ILogger<InboxStabilityTracker> _logger;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly ITimer _timer;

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
    public InboxStabilityTracker(IPublishRequests publisher, IPublishFileSystem files, TimeProvider time, ILogger<InboxStabilityTracker> logger)
    {
        _publisher = publisher;
        _files = files;
        _time = time;
        _logger = logger;
        _timer = time.CreateTimer(_ => Tick(), null, PollInterval, PollInterval);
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
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var known))
            {
                // New activity on a file that failed: look at it again.
                known.Failed = false;
                return;
            }

            _entries[path] = new Entry(_files.GetStamp(path), _time.GetUtcNow());
        }
    }

    /// <summary>
    /// One look at the waiting files; the timer calls it every <see cref="PollInterval"/>.
    /// </summary>
    public void Tick()
    {
        var ready = new List<(string Path, FileStamp Stamp)>();
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var (path, entry) in _entries.ToArray())
            {
                if (entry.InFlight)
                {
                    continue;
                }

                var stamp = _files.GetStamp(path);
                if (stamp is null)
                {
                    _entries.Remove(path);
                    continue;
                }

                if (stamp != entry.Stamp)
                {
                    entry.Stamp = stamp;
                    entry.StableSince = now;
                    entry.Failed = false;
                    continue;
                }

                if (!entry.Failed && now - entry.StableSince >= QuietPeriod)
                {
                    entry.InFlight = true;
                    ready.Add((path, stamp.Value));
                }
            }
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
                entry.Stamp = _files.GetStamp(path);
                entry.StableSince = _time.GetUtcNow();
            }
            else
            {
                entry.Failed = true;
                _logger.LogWarning("{Code} Inbox file not published: {Path}", result?.ErrorCode ?? PublishCodes.IoError, path);
            }
        }
    }

    private sealed class Entry
    {
        public Entry(FileStamp? stamp, DateTimeOffset stableSince)
        {
            Stamp = stamp;
            StableSince = stableSince;
        }

        public FileStamp? Stamp { get; set; }

        public DateTimeOffset StableSince { get; set; }

        public bool InFlight { get; set; }

        public bool Failed { get; set; }
    }
}
