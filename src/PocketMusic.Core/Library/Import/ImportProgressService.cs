using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// One line of the «Импорт» sheet.
/// </summary>
/// <param name="ItemId">
/// The item.
/// </param>
/// <param name="Name">
/// Name of the file.
/// </param>
/// <param name="State">
/// Where the file is.
/// </param>
/// <param name="Reason">
/// Why the file is not imported, or the warning of an imported one.
/// </param>
/// <param name="Detail">
/// Text that goes with the reason.
/// </param>
/// <param name="TrackId">
/// The track of an imported file.
/// </param>
/// <param name="HasStaging">
/// Whether the app still holds a copy of the file; without it there is nothing to try again.
/// </param>
public sealed record ImportRow(long ItemId, string Name, ImportItemState State, string? Reason, string? Detail, long? TrackId, bool HasStaging = true)
{
    /// <summary>
    /// Whether this archive contains only unsupported audio.
    /// </summary>
    public bool ArchiveFormatHint { get; init; }

    /// <summary>
    /// Whether the line can be tried again («Повторить»): the file failed for lack of space and its copy is still here. A file
    /// that could not even be received has to be sent again.
    /// </summary>
    public bool CanRetry => State == ImportItemState.Failed && Reason == ImportReasons.NoSpace && HasStaging;
}

/// <summary>
/// What the strip, the sheet and the «Дайте доступ» screen show.
/// </summary>
/// <param name="IsActive">
/// Whether any file is still on its way.
/// </param>
/// <param name="Processed">
/// Files of the running batches that reached an end.
/// </param>
/// <param name="Total">
/// Files of the running batches.
/// </param>
/// <param name="UnseenErrors">
/// Failed files the owner has not looked at yet.
/// </param>
/// <param name="Waiting">
/// Files that wait for «Доступ ко всем файлам».
/// </param>
/// <param name="Rows">
/// The lines of the sheet.
/// </param>
public sealed record ImportSnapshot(bool IsActive, int Processed, int Total, int UnseenErrors, int Waiting, IReadOnlyList<ImportRow> Rows)
{
    /// <summary>
    /// Nothing to show.
    /// </summary>
    public static ImportSnapshot Empty { get; } = new(false, 0, 0, 0, 0, []);
}

/// <summary>
/// Counters and rows of the imports for the interface. A change of the import tables is turned into a snapshot at most four
/// times a second.
/// </summary>
public sealed class ImportProgressService : IDisposable
{
    /// <summary>
    /// The least time between two snapshots.
    /// </summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(250);

    private readonly ImportStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<ImportProgressService> _logger;
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private DateTimeOffset _lastPublished = DateTimeOffset.MinValue;
    private bool _scheduled;
    private long _reads, _published;
    private bool _disposed;

    /// <summary>
    /// Creates the service and starts listening to the import tables.
    /// </summary>
    /// <param name="store">
    /// The import tables.
    /// </param>
    /// <param name="time">
    /// Clock for the throttle.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public ImportProgressService(ImportStore store, TimeProvider time, ILogger<ImportProgressService> logger)
    {
        _store = store;
        _time = time;
        _logger = logger;
        _store.Changed += OnStoreChanged;
    }

    /// <summary>
    /// Raised (on any thread) with a new snapshot, at most four times a second.
    /// </summary>
    public event EventHandler<ImportSnapshot>? Changed;

    /// <summary>
    /// The last snapshot.
    /// </summary>
    public ImportSnapshot Current { get; private set; } = ImportSnapshot.Empty;

    /// <summary>
    /// Files that wait for «Доступ ко всем файлам»; the «Дайте доступ» screen says how many.
    /// </summary>
    public int WaitingCount => Current.Waiting;

    /// <summary>
    /// Builds a snapshot now, without the throttle, and raises <see cref="Changed"/>.
    /// </summary>
    /// <returns>
    /// The snapshot.
    /// </returns>
    public async Task<ImportSnapshot> RefreshAsync()
    {
        // The interval counts from the start of the read: a change that arrives while it runs waits a full interval.
        long read;
        lock (_gate)
        {
            _lastPublished = _time.GetUtcNow();
            read = ++_reads;
        }

        var items = await _store.GetAllItemsAsync().ConfigureAwait(false);
        var batches = await _store.GetBatchesAsync().ConfigureAwait(false);
        var snapshot = Build(items, batches);

        // Reads overlap (a store change refreshes in the background): a read that started earlier and ends later is older and
        // must not replace a newer snapshot.
        lock (_gate)
        {
            if (read < _published)
            {
                return Current;
            }

            // Raised under the lock as well, so the listeners get the snapshots in the order of the reads; they only post them on.
            _published = read;
            Current = snapshot;
            Changed?.Invoke(this, snapshot);
        }

        return snapshot;
    }

    /// <summary>
    /// The owner has opened the sheet: the failures are seen, the strip stops calling them out.
    /// </summary>
    /// <returns>
    /// A task that completes after the snapshot was refreshed.
    /// </returns>
    public async Task MarkErrorsSeenAsync()
    {
        await _store.MarkErrorsSeenAsync().ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }

        _store.Changed -= OnStoreChanged;
    }

    /// <summary>
    /// Builds a snapshot from the rows of the tables.
    /// </summary>
    /// <param name="items">
    /// All items.
    /// </param>
    /// <param name="batches">
    /// All batches.
    /// </param>
    /// <returns>
    /// The snapshot.
    /// </returns>
    public static ImportSnapshot Build(IReadOnlyList<ImportItem> items, IReadOnlyList<ImportBatch> batches)
    {
        var running = batches.Where(b => items.Any(i => i.BatchId == b.Id && !i.IsTerminal)).ToList();
        var shares = batches.Where(b => b.Origin == ImportOrigin.Share).Select(b => b.Id).ToHashSet();
        var children = items.ToLookup(i => i.ParentId);
        var rows = new List<ImportRow>();
        foreach (var item in items)
        {
            // A cover or an archive that is dealt with is no row of its own, unless its original stayed behind.
            var originalKept = item.Reason == ImportReasons.SourceNotRemoved;
            if (item.Kind == ImportKind.Image && item.State == ImportItemState.Done && !originalKept)
                continue;
            if (item.Kind == ImportKind.Zip && item.State == ImportItemState.Done && !originalKept)
            {
                if (shares.Contains(item.BatchId) && NeedsArchiveFormatHint(children[item.Id]))
                    rows.Add(new(item.Id, item.DisplayName, ImportItemState.Skipped, ImportReasons.UnsupportedFormat, null, null)
                    {
                        ArchiveFormatHint = true,
                    });
                continue;
            }
            rows.Add(new(item.Id, item.DisplayName, item.State, item.Reason, item.Detail, item.TrackId, item.StagingPath is not null));
        }
        return new ImportSnapshot(
            running.Count > 0,
            // A file the owner chose that was skipped (an unsupported format) is dealt with too: it is counted in the total.
            running.Sum(b => b.Published + b.Failed) + items.Count(i => i.State == ImportItemState.Skipped && i.ParentId is null && running.Any(b => b.Id == i.BatchId)),
            running.Sum(b => b.Total),
            batches.Sum(b => Math.Max(0, b.Failed - b.ErrorsSeen)),
            items.Count(i => i.State == ImportItemState.WaitingAccess),
            rows);
    }

    private static bool NeedsArchiveFormatHint(IEnumerable<ImportItem> items)
    {
        var relevant = items.Where(i => i.Kind != ImportKind.Image && i.Reason != ImportReasons.NotAudio).ToList();
        return relevant.Count > 0 && relevant.All(i => i.State == ImportItemState.Skipped && i.Reason == ImportReasons.UnsupportedFormat);
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || _scheduled)
            {
                return;
            }

            _scheduled = true;
            var due = _lastPublished + MinimumInterval - _time.GetUtcNow();
            if (due <= TimeSpan.Zero)
            {
                _ = Task.Run(PublishAsync);
            }
            else
            {
                _timer = _time.CreateTimer(_ => _ = PublishAsync(), null, due, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private async Task PublishAsync()
    {
        lock (_gate)
        {
            _scheduled = false;
            _timer?.Dispose();
            _timer = null;
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The import progress could not be read.");
        }
    }
}
