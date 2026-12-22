using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Search.Index;

/// <summary>
/// The state of the search index for readers.
/// </summary>
public interface ISearchIndexStatus
{
    /// <summary>
    /// The latest state.
    /// </summary>
    SearchIndexState Current { get; }

    /// <summary>
    /// Raised on a background thread when <see cref="Current"/> changes.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Starts a rebuild after the index was found damaged; returns at once.
    /// </summary>
    void RequestRecovery();

    /// <summary>
    /// Continues an interrupted build; returns at once.
    /// </summary>
    void RequestResume();
}

/// <summary>
/// Builds the search index after a migration, a restore or a change of the normalisation rules, and rebuilds it when it is damaged.
/// </summary>
/// <remarks>
/// A rebuild writes 500 tracks per transaction and stores its progress, so the writer queue is never blocked for long
/// and a reader can show a partial result while the index is being built.
/// </remarks>
public sealed class SearchIndexMaintainer : ISearchIndexStatus, IDisposable
{
    private const string StateKey = "build_state";
    private const string VersionKey = "index_version";
    private const string ProgressKey = "build_progress";

    private readonly LibraryDbWriter _writer;
    private readonly LibraryDatabase _database;
    private readonly IStorageAccess _storage;
    private readonly IScanProgress? _scan;
    private readonly ILogger<SearchIndexMaintainer> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _rebuilding;
    private volatile bool _incomplete;
    private CancellationTokenSource _quiesce = new();
    private double _progress;

    /// <summary>
    /// Creates the maintainer.
    /// </summary>
    /// <param name="writer">
    /// The library writer.
    /// </param>
    /// <param name="database">
    /// The library database (for reads).
    /// </param>
    /// <param name="storage">
    /// Where the collection is.
    /// </param>
    /// <param name="scan">
    /// Progress of library scans; the first scan counts as building.
    /// </param>
    /// <param name="logger">
    /// The logger.
    /// </param>
    public SearchIndexMaintainer(LibraryDbWriter writer, LibraryDatabase database, IStorageAccess storage, IScanProgress? scan, ILogger<SearchIndexMaintainer> logger)
    {
        _writer = writer;
        _database = database;
        _storage = storage;
        _scan = scan;
        _logger = logger;
        if (scan is not null)
        {
            scan.Changed += OnScanChanged;
            scan.Completed += OnScanCompleted;
        }
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>
    /// Number of tracks written by one rebuild transaction.
    /// </summary>
    public int BatchSize { get; init; } = 500;

    /// <summary>
    /// Raised after each rebuild batch (tests pause or fail the rebuild here).
    /// </summary>
    internal Action? AfterBatch { get; set; }

    /// <inheritdoc />
    public SearchIndexState Current
    {
        get
        {
            if (_rebuilding || _incomplete)
            {
                return new SearchIndexState(true, _progress);
            }

            var scan = _scan?.Current;
            if (scan is { IsFirstScan: true, Phase: not ScanPhase.Idle })
            {
                return new SearchIndexState(true, scan.Value.Discovered > 0 ? (double)scan.Value.Processed / scan.Value.Discovered : -1);
            }

            return SearchIndexState.Ready;
        }
    }

    /// <summary>
    /// Makes sure the index is built for the current rules and the current library folder; builds it otherwise.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops a rebuild between batches.
    /// </param>
    /// <returns>
    /// A task that completes when the index is ready.
    /// </returns>
    public async Task EnsureAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = LibraryRoot();
            var (state, version, stored) = await _database.ReadAsync(
                c => (SearchIndexWriter.Meta(c, StateKey), SearchIndexWriter.Meta(c, VersionKey), SearchIndexWriter.Meta(c, SearchIndexWriter.LibraryRootKey)),
                cancellationToken).ConfigureAwait(false);
            await _writer.ExecuteAsync(SearchIndexWriter.NormalizeHistory, cancellationToken).ConfigureAwait(false);
            if (state == "ready" && version == SearchSchema.IndexVersion.ToString() && stored == root)
            {
                _incomplete = false;
                return;
            }

            await RebuildAsync(root, recreate: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Drops the FTS tables, creates them again and rebuilds them (after <c>SQLITE_CORRUPT</c>).
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the rebuild between batches.
    /// </param>
    /// <returns>
    /// A task that completes when the index is ready again.
    /// </returns>
    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _logger.LogWarning("The search index is damaged and is being rebuilt.");
            await RebuildAsync(LibraryRoot(), recreate: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void RequestRecovery()
    {
        if (_rebuilding)
        {
            return;
        }

        _rebuilding = true;
        _progress = 0;
        Changed?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(async () =>
        {
            try
            {
                await RecoverAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "The search index could not be rebuilt.");
            }
        });
    }

    /// <inheritdoc />
    public void RequestResume()
    {
        if (_rebuilding)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A restore is switching the database: the build starts again after it.
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "The search index could not be built.");
            }
        });
    }

    /// <summary>
    /// Stops a running build and waits until it has ended, so the database file can be replaced.
    /// </summary>
    /// <returns>
    /// A task that completes when no build runs.
    /// </returns>
    public async Task QuiesceAsync()
    {
        var running = _quiesce;

        // Cancel() runs the linked token of the build before it returns; CancelAsync() leaves that to a pool thread, and the build
        // may run on for several batches before it hears of the stop.
        running.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _quiesce = new CancellationTokenSource();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Forgets what was read from the old database and builds the index of the new one (after a restore).
    /// </summary>
    public void ResetAfterRestore()
    {
        SearchSql.ClearCaches();
        _incomplete = true;
        RequestResume();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_scan is not null)
        {
            _scan.Changed -= OnScanChanged;
            _scan.Completed -= OnScanCompleted;
        }

        _gate.Dispose();
    }

    private string LibraryRoot() => CollectionPaths.Library(_storage.CollectionRoot).Replace('\\', '/').TrimEnd('/');

    private void OnScanChanged(object? sender, ScanProgressState state) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnScanCompleted(object? sender, ScanResult result) => Changed?.Invoke(this, EventArgs.Empty);

    private async Task RebuildAsync(string root, bool recreate, CancellationToken outer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, _quiesce.Token);
        var cancellationToken = linked.Token;
        _rebuilding = true;
        _incomplete = true;
        _progress = 0;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            await _writer.ExecuteAsync(c =>
            {
                if (recreate)
                {
                    foreach (var (table, _, _) in SearchSchema.Tables)
                    {
                        c.Execute($"DROP TABLE IF EXISTS {table}");
                    }

                    foreach (var statement in SearchSchema.CreateStatements)
                    {
                        c.Execute(statement);
                    }
                }
                else
                {
                    // An index of an earlier version may lack a table this version has (the lines of lyrics): it is made first.
                    foreach (var ((table, _, _), statement) in SearchSchema.Tables.Zip(SearchSchema.CreateStatements))
                    {
                        if (c.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = @n", ("@n", table)) == 0)
                        {
                            c.Execute(statement);
                        }
                    }

                    SearchIndexWriter.ClearAll(c);
                }

                c.Execute("DELETE FROM search_folder");
                c.Execute("DELETE FROM search_name");
                c.Execute("DELETE FROM search_dirty");
                SearchIndexWriter.SetMeta(c, StateKey, "building");
                SearchIndexWriter.SetMeta(c, SearchIndexWriter.LibraryRootKey, root);
                SearchIndexWriter.SetMeta(c, ProgressKey, "0");
            }, cancellationToken).ConfigureAwait(false);

            var total = Math.Max(1, await _database.ReadAsync(c => c.Scalar<long>("SELECT count(*) FROM track WHERE state <> 'deleted'"), cancellationToken).ConfigureAwait(false));
            long done = 0;
            long last = 0;
            while (true)
            {
                var from = last;
                var batch = await _writer.ExecuteAsync(c =>
                {
                    var ids = c.Query(
                        "SELECT id FROM track WHERE id > @from AND state <> 'deleted' ORDER BY id LIMIT @n",
                        r => r.GetInt64(0), ("@from", from), ("@n", BatchSize));
                    SearchIndexWriter.RefreshTracks(c, ids);
                    SearchIndexWriter.SetMeta(c, ProgressKey, (done + ids.Count).ToString());
                    return ids;
                }, cancellationToken).ConfigureAwait(false);
                if (batch.Count == 0)
                {
                    break;
                }

                last = batch[^1];
                done += batch.Count;
                _progress = Math.Min(0.95, (double)done / total);
                Changed?.Invoke(this, EventArgs.Empty);
                AfterBatch?.Invoke();
            }

            await _writer.ExecuteAsync(c =>
            {
                SearchIndexWriter.RefreshReleases(c, c.Query("SELECT id FROM release", r => r.GetInt64(0)));
                SearchIndexWriter.RefreshArtists(c, c.Query("SELECT id FROM artist", r => r.GetInt64(0)));
                SearchIndexWriter.RefreshPlaylists(c, c.Query("SELECT id FROM playlist", r => r.GetInt64(0)));
            }, cancellationToken).ConfigureAwait(false);

            long lastFile = 0;
            while (true)
            {
                var from = lastFile;
                var files = await _writer.ExecuteAsync(c =>
                {
                    var rows = c.Query("SELECT id, path FROM file WHERE id > @from ORDER BY id LIMIT @n", r => (Id: r.GetInt64(0), Path: r.GetString(1)),
                        ("@from", from), ("@n", BatchSize * 4));
                    SearchIndexWriter.RefreshFolders(c, rows.Select(r => r.Path));
                    return rows;
                }, cancellationToken).ConfigureAwait(false);
                if (files.Count == 0)
                {
                    break;
                }

                lastFile = files[^1].Id;
                AfterBatch?.Invoke();
            }

            var complete = await _writer.ExecuteAsync(c =>
            {
                // A change of the library whose entries could not be written during the build marked the index stale. It stays so, and the
                // next search builds it again; «ready» would leave that change out of the results for good.
                if (SearchIndexWriter.Meta(c, StateKey) != "building")
                {
                    return false;
                }

                // The names are complete only now: readers that cached an earlier (empty or partial) list drop it with the new token.
                SearchIndexWriter.SetMeta(c, "names_token", Guid.NewGuid().ToString("N"));
                SearchIndexWriter.SetMeta(c, VersionKey, SearchSchema.IndexVersion.ToString());
                SearchIndexWriter.SetMeta(c, StateKey, "ready");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            if (complete)
            {
                _incomplete = false;
            }
            else
            {
                _logger.LogWarning("The search index missed a change of the library while it was built and stays marked for a rebuild.");
            }
        }
        finally
        {
            _rebuilding = false;
            _progress = 1;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
