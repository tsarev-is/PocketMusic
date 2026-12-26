using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// A batch action of the report.
/// </summary>
public enum HealthBatchKind
{
    /// <summary>
    /// «Найти обложки».
    /// </summary>
    Covers,

    /// <summary>
    /// «Найти тексты».
    /// </summary>
    Lyrics,
}

/// <summary>
/// How far a batch is.
/// </summary>
/// <param name="Kind">
/// The batch.
/// </param>
/// <param name="Done">
/// Items looked at.
/// </param>
/// <param name="Total">
/// Items of the batch.
/// </param>
/// <param name="Found">
/// Items that got a cover or lyrics.
/// </param>
/// <param name="WaitingNetwork">
/// «Ждёт сети»: the batch goes on by itself when the phone is online.
/// </param>
public sealed record HealthBatchProgress(HealthBatchKind Kind, int Done, int Total, int Found, bool WaitingNetwork)
{
    /// <summary>
    /// Items that got nothing («2 не найдено»).
    /// </summary>
    public int NotFound => Done - Found;

    /// <summary>
    /// Whether every item was looked at.
    /// </summary>
    public bool Finished => Done >= Total;
}

/// <summary>
/// «Найти обложки» and «Найти тексты»: started only by the owner's press, run in the background with
/// visible progress, and go on after the process was unloaded from the items not looked at yet (they are kept in <c>health_batch_item</c>).
/// They change only covers and lyrics, never the tags of a track. The covers follow the one cover policy.
/// </summary>
public sealed class HealthBatch : IDisposable
{
    internal const int PageSize = 100;

    private readonly LibraryDbWriter _writer;
    private readonly CoverPolicy? _covers;
    private readonly ILyricsFinder? _lyrics;
    private readonly INetworkStatus _network;
    private readonly HealthSignals _signals;
    private readonly TimeProvider _time;
    private readonly ILogger<HealthBatch> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<HealthBatchKind, Task> _running = [];
    private readonly HashSet<HealthBatchKind> _working = [];
    private readonly HashSet<HealthBatchKind> _again = [];
    private readonly CancellationTokenSource _closing = new();

    /// <summary>
    /// Creates the batches.
    /// </summary>
    /// <param name="writer">
    /// The library database writer.
    /// </param>
    /// <param name="covers">
    /// The cover policy.
    /// </param>
    /// <param name="lyrics">
    /// The lyrics finder.
    /// </param>
    /// <param name="network">
    /// The network.
    /// </param>
    /// <param name="signals">
    /// Tells the report about each step.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public HealthBatch(LibraryDbWriter writer, CoverPolicy? covers, ILyricsFinder? lyrics, INetworkStatus network, HealthSignals signals,
        TimeProvider time, ILogger<HealthBatch> logger)
    {
        _writer = writer;
        _covers = covers;
        _lyrics = lyrics;
        _network = network;
        _signals = signals;
        _time = time;
        _logger = logger;
        _network.Changed += OnNetworkChanged;
    }

    /// <summary>
    /// Raised when a batch has looked at every item (on any thread): «Найдено 10 обложек · 2 не найдено».
    /// </summary>
    public event Action<HealthBatchProgress>? Finished;

    /// <summary>
    /// Whether «Найти обложки» can search: Cover Art Archive or «Обложки из источников» is on.
    /// </summary>
    public bool CoversEnabled => _covers?.Enabled == true;

    /// <summary>
    /// Whether «Найти тексты» can search.
    /// </summary>
    public bool LyricsEnabled => _lyrics?.IsEnabled == true;

    /// <summary>
    /// Starts a batch over the given albums or tracks; an item already in a batch is looked at once.
    /// </summary>
    /// <param name="kind">
    /// The batch.
    /// </param>
    /// <param name="subjects">
    /// Albums for <see cref="HealthBatchKind.Covers"/>, tracks for <see cref="HealthBatchKind.Lyrics"/>.
    /// </param>
    /// <returns>
    /// A task that completes when the batch is saved (it runs on in the background).
    /// </returns>
    public async Task StartAsync(HealthBatchKind kind, IReadOnlyList<long> subjects)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await _writer.ExecuteAsync(c =>
        {
            // A batch that finished earlier leaves the counts, so that they start again; the outcome of each of its items stays («Сервис
            // недоступен» of an album that is not asked again).
            if (c.Scalar<long>("SELECT count(*) FROM health_batch_item WHERE kind = @k AND state = 'pending'", ("@k", Name(kind))) == 0)
            {
                c.Execute("UPDATE health_batch_item SET in_batch = 0 WHERE kind = @k", ("@k", Name(kind)));
            }

            foreach (var subject in subjects.Distinct())
            {
                c.Execute(
                    """
                    INSERT INTO health_batch_item (kind, subject_id, state, updated_at, in_batch) VALUES (@k, @s, 'pending', @now, 1)
                    ON CONFLICT (kind, subject_id) DO UPDATE SET state = 'pending', updated_at = excluded.updated_at, in_batch = 1
                    """,
                    ("@k", Name(kind)), ("@s", subject), ("@now", now));
            }
        }).ConfigureAwait(false);
        _signals.Raise();
        Kick(kind);
    }

    /// <summary>
    /// Goes on with the batches a previous process left (at the start of the app).
    /// </summary>
    public void Resume()
    {
        Kick(HealthBatchKind.Covers);
        Kick(HealthBatchKind.Lyrics);
    }

    /// <summary>
    /// Reads the progress of a batch.
    /// </summary>
    /// <param name="kind">
    /// The batch.
    /// </param>
    /// <returns>
    /// The progress, or <see langword="null"/> when no batch of that kind is kept.
    /// </returns>
    public Task<HealthBatchProgress?> ProgressAsync(HealthBatchKind kind) => _writer.Database.ReadAsync(c =>
    {
        var row = c.Query(
            """
            SELECT count(*), count(CASE WHEN state <> 'pending' THEN 1 END), count(CASE WHEN state = 'found' THEN 1 END)
            FROM health_batch_item WHERE kind = @k AND in_batch = 1
            """, r => (Total: r.GetInt32(0), Done: r.GetInt32(1), Found: r.GetInt32(2)), ("@k", Name(kind))).Single();
        return row.Total == 0 ? null
            : new HealthBatchProgress(kind, row.Done, row.Total, row.Found, row.Done < row.Total && !_network.IsConnected);
    });

    /// <summary>
    /// Waits for the running batches (tests).
    /// </summary>
    /// <returns>
    /// A task that completes when nothing runs.
    /// </returns>
    public Task WhenIdleAsync()
    {
        lock (_lock)
        {
            return Task.WhenAll(_running.Values);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _network.Changed -= OnNetworkChanged;
        _closing.Cancel();
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (_network.IsConnected)
        {
            Resume();
        }
        else
        {
            _signals.Raise();
        }
    }

    /// <summary>
    /// Called after the worker found nothing more to do and before it decides to stop (tests that put work in exactly there).
    /// </summary>
    internal Func<HealthBatchKind, Task>? BeforeStop { get; set; }

    private void Kick(HealthBatchKind kind)
    {
        lock (_lock)
        {
            // A worker that runs takes the request: it looks at the queue once more before it stops.
            _again.Add(kind);
            if (_working.Contains(kind))
            {
                return;
            }

            _working.Add(kind);
            _running[kind] = Task.Run(() => WorkAsync(kind));
        }
    }

    private async Task WorkAsync(HealthBatchKind kind)
    {
        var stopped = false;
        try
        {
            while (true)
            {
                lock (_lock)
                {
                    _again.Remove(kind);
                }

                await RunAsync(kind).ConfigureAwait(false);
                if (BeforeStop is { } hook)
                {
                    await hook(kind).ConfigureAwait(false);
                }

                // The stop and a new request are decided under one lock: a request that came during the run is never left waiting.
                lock (_lock)
                {
                    if (!_again.Contains(kind))
                    {
                        _working.Remove(kind);
                        stopped = true;
                        return;
                    }
                }
            }
        }
        finally
        {
            if (!stopped)
            {
                lock (_lock)
                {
                    _working.Remove(kind);
                }
            }
        }
    }

    private async Task RunAsync(HealthBatchKind kind)
    {
        var worked = false;
        var page = new Queue<long>();
        var after = long.MinValue;
        try
        {
            while (true)
            {
                if (page.Count == 0)
                {
                    page = new Queue<long>(await _writer.Database.ReadAsync(c => Pending(c, kind, after)).ConfigureAwait(false));
                }

                if (!page.TryDequeue(out var subject))
                {
                    // Also without a network: the last item may have been saved just before it went. Items added behind the cursor asked for
                    // another run (Kick).
                    break;
                }

                after = subject;

                if (!_network.IsConnected)
                {
                    _signals.Raise();
                    return;
                }

                var state = await LookAsync(kind, subject).ConfigureAwait(false);
                if (state is null || _closing.IsCancellationRequested)
                {
                    // Offline, switched off, or cut off by the end of the app: the item stays pending for the next run.
                    _signals.Raise();
                    return;
                }

                await _writer.ExecuteAsync(c => c.Execute(
                    "UPDATE health_batch_item SET state = @s, updated_at = @now WHERE kind = @k AND subject_id = @id",
                    ("@s", state), ("@now", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("@k", Name(kind)), ("@id", subject))).ConfigureAwait(false);
                worked = true;
                _signals.Raise();
            }

            // A look that found nothing to do (the network came back, the app started) does not tell the last batch again.
            if (worked && await ProgressAsync(kind).ConfigureAwait(false) is { Finished: true } progress)
            {
                Finished?.Invoke(progress);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && _closing.IsCancellationRequested)
        {
            // The app is being closed: the batch goes on at the next start.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "A batch of the library health report stopped; it goes on at the next start.");
        }
    }

    /// <summary>
    /// The next pending items of a batch, behind the last one looked at: the finished ones before it are not read again for each item.
    /// </summary>
    internal static IReadOnlyList<long> Pending(SqliteConnection c, HealthBatchKind kind, long after) => c.Query(
        "SELECT subject_id FROM health_batch_item WHERE kind = @k AND subject_id > @after AND state = 'pending' ORDER BY subject_id LIMIT @n",
        r => r.GetInt64(0), ("@k", Name(kind)), ("@after", after), ("@n", PageSize));

    // One item that fails in a way nobody expected must not hold the rest: it would be the first again at every start.
    private async Task<string?> LookAsync(HealthBatchKind kind, long subject)
    {
        try
        {
            return kind == HealthBatchKind.Covers ? await CoverAsync(subject).ConfigureAwait(false) : await LyricsAsync(subject).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !_closing.IsCancellationRequested)
        {
            _logger.LogWarning(exception, $"Item {subject} of the {Name(kind)} batch failed.");
            return _network.IsConnected ? "failed" : null;
        }
    }

    private async Task<string?> CoverAsync(long release)
    {
        if (_covers is null || !_covers.Enabled)
        {
            return null;
        }

        (bool, bool) sources;
        CoverRefreshResult result;
        do
        {
            // A source switched off during its request broke the search off: the album is asked about again with the one that is left.
            sources = _covers.EnabledSources;
            result = await _covers.RefreshOneAsync(release, OutboundIntent.TrackDetails, _closing.Token).ConfigureAwait(false);
        }
        while (result == CoverRefreshResult.Disabled && _covers.Enabled && sources != _covers.EnabledSources);

        if (result == CoverRefreshResult.Unavailable)
        {
            return _network.IsConnected ? "failed" : null;
        }

        if (result == CoverRefreshResult.Disabled && !_covers.Enabled)
        {
            // Both switched off during the search: nobody answered about the album.
            return null;
        }

        // An album that left the library meanwhile has no cover to tell about.
        var missing = await _writer.Database.ReadAsync(c => c.Scalar<long?>(
            $"SELECT CASE WHEN {CoverAlbum.NeedsCover} THEN 1 ELSE 0 END FROM release r LEFT JOIN cover_origin o ON o.release_id = r.id WHERE r.id = @r",
            ("@r", release))).ConfigureAwait(false);
        return missing == 0 ? "found" : "not_found";
    }

    private async Task<string?> LyricsAsync(long track)
    {
        if (_lyrics is null || !_lyrics.IsEnabled)
        {
            return null;
        }

        return await _lyrics.FindAsync(track, _closing.Token).ConfigureAwait(false) switch
        {
            LyricsFindResult.Found or LyricsFindResult.Instrumental => "found",
            LyricsFindResult.NotFound => "not_found",
            // A drop of the network while LRCLIB was asked is not an answer of the service: the track stays pending.
            LyricsFindResult.Unavailable => _network.IsConnected ? "failed" : null,
            _ => null,
        };
    }

    private static string Name(HealthBatchKind kind) => kind == HealthBatchKind.Covers ? "covers" : "lyrics";
}
