using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Which optional parts of an export are written.
/// </summary>
/// <param name="Hearts">
/// Loved tracks that are in the collection become hearts.
/// </param>
/// <param name="Wishlist">
/// Missing tracks go to «Желаемое».
/// </param>
public sealed record ImportSwitches(bool Hearts, bool Wishlist)
{
    /// <summary>
    /// Both switches on, which is how the preview opens.
    /// </summary>
    public static ImportSwitches Default { get; } = new(true, true);
}

/// <summary>
/// What applying an export did.
/// </summary>
/// <param name="Id">
/// The import row. Zero when nothing was started.
/// </param>
/// <param name="Already">
/// The file was already imported, so nothing was written.
/// </param>
/// <param name="Interrupted">
/// The write was rolled back and the import is marked interrupted.
/// </param>
public sealed record ApplyResult(long Id, bool Already, bool Interrupted, int Playlists = 0, int Hearts = 0, int Listens = 0, int Wishlist = 0, int Unmatched = 0);

/// <summary>
/// One import the owner can see again, or delete.
/// </summary>
/// <param name="Id">
/// The row.
/// </param>
/// <param name="Source">
/// The stored source (<c>spotify</c>, <c>youtube_music</c>, …).
/// </param>
/// <param name="CreatedAt">
/// When it was started, Unix milliseconds.
/// </param>
/// <param name="PlaylistCount">
/// Playlists written.
/// </param>
/// <param name="ListenCount">
/// Listens written.
/// </param>
/// <param name="State">
/// <c>applied</c>, <c>interrupted</c> or <c>dismissed</c>.
/// </param>
public sealed record PastImport(long Id, string Source, long CreatedAt, int PlaylistCount, int ListenCount, int LovedCount, int WishlistCount, string State)
{
    /// <summary>
    /// The words TalkBack reads. A record's generated text is not a name.
    /// </summary>
    /// <returns>
    /// The origin, the day and the counts that were written.
    /// </returns>
    public override string ToString() => Source + " " + CreatedAt + " " + PlaylistCount + " " + ListenCount + " " + LovedCount + " " + WishlistCount;
}

/// <summary>
/// A parsed export matched to the collection. Answers on the pairs change the preview and what apply writes.
/// </summary>
public sealed class ImportPlan
{
    /// <summary>
    /// Creates a plan.
    /// </summary>
    /// <param name="export">
    /// The parsed file.
    /// </param>
    /// <param name="pairs">
    /// The distinct pairs.
    /// </param>
    /// <param name="fileAlreadyImported">
    /// An applied import already has this file's hash.
    /// </param>
    /// <param name="alreadyListens">
    /// Found listens whose second is already stored.
    /// </param>
    public ImportPlan(ParsedExport export, IReadOnlyList<PlannedPair> pairs, bool fileAlreadyImported, int alreadyListens, int alreadyPlaylists = 0)
    {
        Export = export;
        Pairs = pairs;
        FileAlreadyImported = fileAlreadyImported;
        AlreadyListens = alreadyListens;
        AlreadyPlaylists = alreadyPlaylists;
    }

    /// <summary>
    /// A plan whose answers will not change if the owner taps a review while the write runs.
    /// </summary>
    /// <returns>
    /// The frozen plan.
    /// </returns>
    public ImportPlan Freeze()
    {
        return new ImportPlan(Export, Pairs.Select(pair => pair.Copy()).ToList(), FileAlreadyImported, AlreadyListens, AlreadyPlaylists);
    }

    /// <summary>
    /// Gets the export.
    /// </summary>
    public ParsedExport Export { get; }

    /// <summary>
    /// Gets the pairs. Setting <see cref="PlannedPair.Answer"/> is how «Это он» and «Не он» are recorded.
    /// </summary>
    public IReadOnlyList<PlannedPair> Pairs { get; }

    /// <summary>
    /// Gets whether this exact file was already applied.
    /// </summary>
    public bool FileAlreadyImported { get; }

    /// <summary>
    /// Gets how many found listens are already stored.
    /// </summary>
    public int AlreadyListens { get; }

    /// <summary>
    /// Gets how many playlists are already stored with the same source, name and composition.
    /// </summary>
    public int AlreadyPlaylists { get; }

    /// <summary>
    /// The pair with this identity.
    /// </summary>
    /// <param name="key">
    /// The key from <see cref="HistoryMatcher.Key"/>.
    /// </param>
    /// <returns>
    /// The pair, or <see langword="null"/>.
    /// </returns>
    public PlannedPair? Find(string key)
    {
        foreach (var pair in Pairs)
        {
            if (pair.Key == key)
            {
                return pair;
            }
        }

        return null;
    }

    /// <summary>
    /// The numbers the preview shows for the answers so far.
    /// </summary>
    /// <returns>
    /// The counts.
    /// </returns>
    public PreviewNumbers Numbers()
    {
        var found = 0;
        var review = 0;
        var missing = 0;
        foreach (var pair in Pairs)
        {
            switch (pair.Shown)
            {
                case MatchBand.Found:
                    found++;
                    break;
                case MatchBand.Review:
                    review++;
                    break;
                default:
                    missing++;
                    break;
            }
        }

        var playlists = Export.Playlists.Count(playlist => playlist.Tracks.Count > 0);
        var empty = playlists == 0 && Export.Loved.Count == 0 && Export.Listens.Count == 0;
        var newPlaylists = Math.Max(0, playlists - AlreadyPlaylists);
        var newListens = Math.Max(0, Export.Listens.Count - AlreadyListens);
        var nothingNew = !empty && newPlaylists == 0 && newListens == 0;
        return new PreviewNumbers(
            playlists,
            found,
            review,
            missing,
            Export.Listens.Count,
            Export.Loved.Count,
            Export.UnrecognizedLines,
            AlreadyListens,
            FileAlreadyImported || nothingNew,
            empty,
            AlreadyPlaylists);
    }
}

/// <summary>
/// Reads an export, matches it on the phone and writes playlists, hearts, listens and «Желаемое» in one transaction.
/// It never asks <see cref="IImportNetworkFactory"/> for a client.
/// </summary>
public sealed class HistoryImportService
{
    private readonly LibraryDatabase _database;
    private readonly LibraryDbWriter _writer;
    private readonly IImportNetworkFactory _network;
    private readonly ILogger<HistoryImportService> _logger;
    private readonly FavoritesService? _favorites;
    private readonly WishlistStore _wishlist;
    private readonly string _session = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="database">
    /// The library.
    /// </param>
    /// <param name="writer">
    /// The only write path.
    /// </param>
    /// <param name="network">
    /// Held so a test can see that no client was created. Import does not call it.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="favorites">
    /// Reloaded after a heart is written or removed. Null in tests that do not load the heart screen.
    /// </param>
    /// <param name="wishlist">
    /// The library wishlist updated by the import transaction.
    /// </param>
    public HistoryImportService(
        LibraryDatabase database,
        LibraryDbWriter writer,
        IImportNetworkFactory network,
        ILogger<HistoryImportService> logger,
        WishlistStore wishlist,
        FavoritesService? favorites = null)
    {
        _database = database;
        _writer = writer;
        _network = network;
        _logger = logger;
        _favorites = favorites;
        _wishlist = wishlist;
    }

    /// <summary>
    /// Thrown from inside the apply transaction by a test, so the write rolls back and the import stays interrupted.
    /// </summary>
    public Action<SqliteConnection>? FaultDuringApply { get; set; }

    /// <summary>
    /// How many network clients have been asked for. Import leaves this at zero.
    /// </summary>
    public int NetworkCreations => _network.Creations;


    /// <summary>
    /// Reads a file. Nothing is written.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <param name="columns">
    /// Columns for a CSV whose headers were not recognised.
    /// </param>
    /// <param name="progress">
    /// Record counts.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The records that were kept.
    /// </returns>
    public Task<ParsedExport> ReadAsync(string path, CsvColumnChoice? columns, IProgress<ParseProgress>? progress, CancellationToken cancellationToken, string? displayName = null)
    {
        return ExportReader.ReadAsync(path, displayName, columns, progress, cancellationToken);
    }

    /// <summary>
    /// Records that a parse has started, before the first record is read. A killed process leaves this row for startup.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the write.
    /// </param>
    /// <returns>
    /// The marker.
    /// </returns>
    public async Task<long> BeginParseAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return await _writer.ExecuteAsync(connection => connection.Insert(
            """
            INSERT INTO history_import(batch_key, source, file_hash, state, phase, created_at)
            VALUES(@key, 'pending', '', 'running', 'parsing', @now)
            """,
            ("@key", NewBatch()),
            ("@now", now)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops a parse marker after a normal cancel, a handled failure, or a finished read. A killed process never calls this.
    /// </summary>
    /// <param name="id">
    /// The marker from <see cref="BeginParseAsync"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the write.
    /// </param>
    /// <returns>
    /// A task that completes when the marker is gone.
    /// </returns>
    public Task AbandonParseAsync(long id, CancellationToken cancellationToken = default)
    {
        return _writer.ExecuteAsync(connection => connection.Execute(
            "DELETE FROM history_import WHERE id = @id AND state = 'running' AND phase = 'parsing'",
            ("@id", id)), cancellationToken);
    }

    /// <summary>
    /// Matches an export to the collection.
    /// </summary>
    /// <param name="export">
    /// The parsed file.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The plan. Nothing is written.
    /// </returns>
    public Task<ImportPlan> PlanAsync(ParsedExport export, CancellationToken cancellationToken = default)
    {
        return _database.ReadAsync(connection =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pairs = HistoryMatcher.Match(export, connection, cancellationToken);
            var hash = connection.Scalar<long?>(
                "SELECT id FROM history_import WHERE file_hash = @h AND state = 'applied' LIMIT 1",
                ("@h", export.FileHash));
            var alreadyPlaylists = 0;
            var origin = Origin(export.Kind);
            foreach (var playlist in export.Playlists)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (connection.Scalar<long?>(
                    """
                    SELECT id FROM playlist
                    WHERE import_origin = @origin AND source_title = @title AND composition_hash = @hash
                    LIMIT 1
                    """,
                    ("@origin", origin),
                    ("@title", playlist.Name),
                    ("@hash", Composition(playlist))) is not null)
                {
                    alreadyPlaylists++;
                }
            }

            return new ImportPlan(export, pairs, hash is not null, CountStoredListens(connection, export, pairs, cancellationToken), alreadyPlaylists);
        }, cancellationToken);
    }

    /// <summary>
    /// Writes the plan. The running row is committed first; the data is one later transaction. A fault rolls the data back.
    /// </summary>
    /// <param name="plan">
    /// The plan, including answers.
    /// </param>
    /// <param name="switches">
    /// Hearts and «Желаемое».
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while the write waits.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public async Task<ApplyResult> ApplyAsync(ImportPlan plan, ImportSwitches switches, CancellationToken cancellationToken = default)
    {
        if (plan.FileAlreadyImported || plan.Export.Problem != ExportProblem.None || plan.Numbers().Empty)
        {
            _logger.LogInformation("History import was not started: the file is empty or already imported.");
            return new ApplyResult(0, plan.FileAlreadyImported, false);
        }

        var written = WriteCounts.None;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var batch = NewBatch();
        var id = await _writer.ExecuteAsync(connection => connection.Insert(
            """
            INSERT INTO history_import(batch_key, source, file_hash, state, phase, created_at)
            VALUES(@batch, @source, @hash, 'running', 'applying', @now)
            """,
            ("@batch", batch),
            ("@source", Origin(plan.Export.Kind)),
            ("@hash", plan.Export.FileHash),
            ("@now", now)), cancellationToken).ConfigureAwait(false);
        try
        {
            await _writer.ExecuteAsync(connection =>
            {
                written = Write(connection, id, batch, plan, switches, now);
                FaultDuringApply?.Invoke(connection);
                if (written.Dismissed)
                {
                    connection.Execute("UPDATE history_import SET state = 'dismissed', phase = 'done' WHERE id = @id", ("@id", id));
                }
                else
                {
                    connection.Execute(
                        """
                        UPDATE history_import
                        SET state = 'applied', phase = 'done', playlist_count = @p, found_count = @f, review_count = @r,
                            missing_count = @m, listen_count = @l, loved_count = @h, wishlist_count = @w
                        WHERE id = @id
                        """,
                        ("@id", id),
                        ("@p", written.Playlists),
                        ("@f", written.Found),
                        ("@r", written.Review),
                        ("@m", written.Missing),
                        ("@l", written.Listens),
                        ("@h", written.Hearts),
                        ("@w", written.Wishlist));
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "History import {ImportId} was interrupted and its writes were rolled back.", id);
            await _writer.ExecuteAsync(
                connection => connection.Execute("UPDATE history_import SET state = 'interrupted' WHERE id = @id AND state = 'running'", ("@id", id)),
                cancellationToken).ConfigureAwait(false);
            return new ApplyResult(id, false, true);
        }

        if (written.Wishlist > 0)
            _wishlist.NotifyChanged();
        _logger.LogInformation("History import {ImportId} was applied.", id);
        await RefreshFavoritesAsync(cancellationToken).ConfigureAwait(false);
        return new ApplyResult(id, written.Dismissed, false, written.Playlists, written.Hearts, written.Listens, written.Wishlist, written.Missing);
    }

    /// <summary>
    /// Marks imports that were still running when the process stopped as interrupted.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the write.
    /// </param>
    /// <returns>
    /// A task that completes when the rows are updated.
    /// </returns>
    public async Task RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        var changed = await _writer.ExecuteAsync(
            connection => connection.Execute("""
                UPDATE history_import SET state='interrupted' WHERE state='running' AND batch_key NOT GLOB @current
                """, ("@current", _session + "-*")),
            cancellationToken).ConfigureAwait(false);
        if (changed > 0)
        {
            _logger.LogWarning("Marked {Count} history imports as interrupted after a restart.", changed);
        }
    }

    /// <summary>
    /// Imports the owner can open again.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// Applied imports, newest first.
    /// </returns>
    public async Task<IReadOnlyList<PastImport>> ListPastAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _database.ReadAsync(connection => (IReadOnlyList<PastImport>)connection.Query(
            """
            SELECT id, source, created_at, playlist_count, listen_count, loved_count, wishlist_count, state
            FROM history_import
            WHERE state = 'applied'
            ORDER BY created_at DESC, id DESC
            """,
            reader => new PastImport(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetString(7))), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether an import was interrupted and not dismissed.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the banner should show.
    /// </returns>
    public Task<bool> HasInterruptedAsync(CancellationToken cancellationToken = default)
    {
        return _database.ReadAsync(
            connection => connection.Scalar<long>("SELECT COUNT(*) FROM history_import WHERE state = 'interrupted'") > 0,
            cancellationToken);
    }

    /// <summary>
    /// Hides the interrupted banner without deleting anything (there is nothing to delete).
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the write.
    /// </param>
    /// <returns>
    /// A task that completes when the rows are dismissed.
    /// </returns>
    public async Task DismissInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await _writer.ExecuteAsync(
            connection => connection.Execute("UPDATE history_import SET state = 'dismissed' WHERE state = 'interrupted'"),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes what an import wrote: playlists, hearts, listens and «Желаемое» rows it created. Tracks in the library stay.
    /// </summary>
    /// <param name="id">
    /// The import.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the write.
    /// </param>
    /// <returns>
    /// A task that completes when the rows are gone.
    /// </returns>
    public async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        await _writer.ExecuteAsync(connection =>
        {
            var batch = connection.Scalar<string>("SELECT batch_key FROM history_import WHERE id = @id", ("@id", id));
            connection.Execute("DELETE FROM play_event WHERE import_batch = @batch", ("@batch", batch));
            connection.Execute("DELETE FROM feedback WHERE import_batch = @batch", ("@batch", batch));
            connection.Execute("DELETE FROM playlist WHERE import_batch = @batch", ("@batch", batch));
            if (batch is not null)
                WishlistStore.RemoveImport(connection, batch);
            connection.Execute("DELETE FROM history_import WHERE id = @id", ("@id", id));
        }, cancellationToken).ConfigureAwait(false);
        _wishlist.NotifyChanged();
        _logger.LogInformation("Deleted history import {ImportId}.", id);
        await RefreshFavoritesAsync(cancellationToken).ConfigureAwait(false);
    }

    private string NewBatch() => _session + "-" + Guid.NewGuid().ToString("N");

    private async Task RefreshFavoritesAsync(CancellationToken cancellationToken)
    {
        if (_favorites is not null)
        {
            await _favorites.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static WriteCounts Write(SqliteConnection connection, long importId, string batch, ImportPlan plan, ImportSwitches switches, long now)
    {
        if (connection.Scalar<long>(
            "SELECT COUNT(*) FROM history_import WHERE file_hash = @h AND state = 'applied' AND id <> @id AND file_hash <> ''",
            ("@h", plan.Export.FileHash),
            ("@id", importId)) > 0)
        {
            return WriteCounts.None;
        }

        var byKey = new Dictionary<string, PlannedPair>(StringComparer.Ordinal);
        foreach (var pair in plan.Pairs)
        {
            byKey[pair.Key] = pair;
        }

        var origin = Origin(plan.Export.Kind);
        var label = OriginLabel(plan.Export.Kind);
        var source = WishlistSource(plan.Export.Kind);
        var playlists = 0;
        foreach (var playlist in plan.Export.Playlists)
        {
            if (WritePlaylist(connection, importId, batch, origin, label, playlist, byKey, now))
            {
                playlists++;
            }
        }

        if (switches.Hearts)
        {
            foreach (var loved in plan.Export.Loved)
            {
                var pair = byKey.GetValueOrDefault(HistoryMatcher.Key(loved.Artist, loved.Title, loved.VideoId));
                if (pair is { Applied: MatchBand.Found, RecordingId: { } recording, TrackId: { } track })
                {
                    connection.Execute(
                        """
                        INSERT INTO feedback(target_type, target_id, kind, created_at_utc, surface, context_track_id, history_import_id, import_batch)
                        SELECT 'recording', @recording, 'like', @now, 'import', @track, @import, @batch
                        WHERE NOT EXISTS (
                            SELECT 1 FROM feedback WHERE target_type = 'recording' AND target_id = @recording AND kind = 'like')
                        """,
                        ("@recording", recording),
                        ("@track", track),
                        ("@import", importId),
                        ("@batch", batch),
                        ("@now", now));
                }
            }
        }

        foreach (var listen in plan.Export.Listens)
        {
            var pair = byKey.GetValueOrDefault(HistoryMatcher.Key(listen.Artist, listen.Title, listen.VideoId, null));
            if (pair is not { Applied: MatchBand.Found, TrackId: { } track, RecordingId: { } recording })
            {
                continue;
            }

            var keys = ListenKeys(listen);
            var second = listen.At.ToUnixTimeSeconds();
            var stored = connection.Scalar<long>(
                """
                SELECT COUNT(*) FROM history_listen
                WHERE played_at_sec = @s AND ((track_id IS NOT NULL AND track_id = @t) OR (artist_key = @a AND title_key = @b))
                """,
                ("@s", second),
                ("@t", track),
                ("@a", keys.Artist),
                ("@b", keys.Title));
            if (stored > 0)
            {
                continue;
            }

            var played = listen.MsPlayed ?? 0;
            var started = listen.At.ToUnixTimeMilliseconds();
            var eventId = connection.Insert(
                """
                INSERT INTO play_event(
                    track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc,
                    duration_ms, played_ms, max_pos_ms, end_reason, surface_type, initiated_by, route,
                    last_checkpoint_at_utc, counted, history_import_id, import_weight, import_batch)
                VALUES(@track, @recording, 'import', @started, 0, @ended, @duration, @played, @played, @end,
                    'import', 'user', 'unknown', @started, 0, @import, @weight, @batch)
                """,
                ("@track", track),
                ("@recording", recording),
                ("@started", started),
                ("@ended", started + played),
                ("@duration", pair.DurationMs ?? 0),
                ("@played", played),
                ("@end", EndReason(listen, pair.DurationMs)),
                ("@import", importId),
                ("@weight", Weight(listen, pair.DurationMs)),
                ("@batch", batch));
            connection.Execute(
                """
                INSERT INTO history_listen(history_import_id, track_id, artist_key, title_key, played_at_sec, play_event_id)
                VALUES(@import, @track, @a, @b, @s, @event)
                """,
                ("@import", importId),
                ("@track", track),
                ("@a", keys.Artist),
                ("@b", keys.Title),
                ("@s", second),
                ("@event", eventId));
        }

        var wishes = 0;
        if (switches.Wishlist)
        {
            var listens = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var listen in plan.Export.Listens)
            {
                if (!listen.CountsAsFull)
                {
                    continue;
                }

                var key = HistoryMatcher.Key(listen.Artist, listen.Title, listen.VideoId, null);
                listens[key] = listens.GetValueOrDefault(key) + 1;
            }

            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var playlist in plan.Export.Playlists)
            {
                foreach (var track in playlist.Tracks)
                {
                    wanted.Add(HistoryMatcher.Key(track.Artist, track.Title, track.VideoId, track.Path));
                }
            }

            foreach (var loved in plan.Export.Loved)
            {
                wanted.Add(HistoryMatcher.Key(loved.Artist, loved.Title, loved.VideoId, null));
            }

            foreach (var pair in plan.Pairs)
            {
                if (pair.Applied != MatchBand.Missing)
                {
                    continue;
                }

                var fromList = wanted.Contains(pair.Key);
                var fromHistory = listens.GetValueOrDefault(pair.Key) >= 3;
                if (!fromList && !fromHistory)
                {
                    continue;
                }

                if (WishlistStore.AddImported(connection, batch, source, pair.Artist, pair.Title, pair.Album, pair.DurationMs, pair.VideoId, now))
                    wishes++;
            }
        }

        foreach (var pair in plan.Pairs)
        {
            if (pair.Band != MatchBand.Review || pair.Answer is not bool accepted)
            {
                continue;
            }

            connection.Execute(
                """
                INSERT INTO history_choice(pair_key, track_id, accepted) VALUES (@key, @track, @accepted)
                ON CONFLICT(pair_key) DO UPDATE SET track_id = excluded.track_id, accepted = excluded.accepted
                """,
                ("@key", pair.Key),
                ("@track", pair.TrackId),
                ("@accepted", accepted ? 1 : 0));
        }

        return new WriteCounts(
            playlists,
            plan.Pairs.Count(pair => pair.Shown == MatchBand.Found),
            plan.Pairs.Count(pair => pair.Shown == MatchBand.Review),
            plan.Pairs.Count(pair => pair.Applied == MatchBand.Missing),
            (int)connection.Scalar<long>("SELECT COUNT(*) FROM history_listen WHERE history_import_id = @id", ("@id", importId)),
            (int)connection.Scalar<long>("SELECT COUNT(*) FROM feedback WHERE import_batch = @batch", ("@batch", batch)),
            wishes,
            false);
    }

    private static bool WritePlaylist(SqliteConnection connection, long importId, string batch, string origin, string label, ExportPlaylist playlist, Dictionary<string, PlannedPair> byKey, long now)
    {
        var hash = Composition(playlist);
        var existing = connection.Scalar<long?>(
            """
            SELECT id FROM playlist
            WHERE import_origin = @origin AND source_title = @title AND composition_hash = @hash
            LIMIT 1
            """,
            ("@origin", origin),
            ("@title", playlist.Name),
            ("@hash", hash));
        if (existing is not null)
        {
            return false;
        }

        var name = FreshName(connection, playlist.Name);
        var id = connection.Insert(
            """
            INSERT INTO playlist(name, name_norm, kind, created_at, modified_at, description, history_import_id, import_batch, import_origin, source_title, composition_hash, origin_label)
            VALUES(@name, @norm, 'imported', @now, @now, @label, @import, @batch, @origin, @title, @hash, @label)
            """,
            ("@name", name),
            ("@norm", NameNormalizer.Normalize(name)),
            ("@now", now),
            ("@label", label),
            ("@import", importId),
            ("@batch", batch),
            ("@origin", origin),
            ("@title", playlist.Name),
            ("@hash", hash));
        var pos = 0;
        foreach (var track in playlist.Tracks)
        {
            var pair = byKey.GetValueOrDefault(HistoryMatcher.Key(track.Artist, track.Title, track.VideoId, track.Path));
            if (pair is { Applied: MatchBand.Found, TrackId: { } trackId })
            {
                connection.Execute(
                    "INSERT INTO playlist_item(playlist_id, pos, track_id, added_at) VALUES(@id, @pos, @track, @now)",
                    ("@id", id),
                    ("@pos", pos++),
                    ("@track", trackId),
                    ("@now", now));
                continue;
            }

            var title = string.IsNullOrWhiteSpace(track.Title) ? pair?.Title ?? "" : track.Title;
            if (title.Length == 0 && track.VideoId is { Length: > 0 })
            {
                title = "Видео YouTube · " + track.VideoId;
            }

            connection.Execute(
                """
                INSERT INTO playlist_item(playlist_id, pos, artist, title, album, video_id, added_at)
                VALUES(@id, @pos, @artist, @title, @album, @video, @now)
                """,
                ("@id", id),
                ("@pos", pos++),
                ("@artist", track.Artist),
                ("@title", title),
                ("@album", track.Album),
                ("@video", track.VideoId),
                ("@now", now));
        }

        return true;
    }

    private static int CountStoredListens(SqliteConnection connection, ParsedExport export, IReadOnlyList<PlannedPair> pairs, CancellationToken cancellationToken)
    {
        var byKey = pairs.ToDictionary(pair => pair.Key, StringComparer.Ordinal);
        var count = 0;
        foreach (var listen in export.Listens)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (byKey.GetValueOrDefault(HistoryMatcher.Key(listen.Artist, listen.Title, listen.VideoId, null)) is not { Band: MatchBand.Found, TrackId: { } track })
            {
                continue;
            }

            var keys = ListenKeys(listen);
            var stored = connection.Scalar<long>(
                """
                SELECT COUNT(*) FROM history_listen
                WHERE played_at_sec = @s AND ((track_id IS NOT NULL AND track_id = @t) OR (artist_key = @a AND title_key = @b))
                """,
                ("@s", listen.At.ToUnixTimeSeconds()),
                ("@t", track),
                ("@a", keys.Artist),
                ("@b", keys.Title));
            if (stored > 0)
            {
                count++;
            }
        }

        return count;
    }

    private static (string Artist, string Title) ListenKeys(ExportListen listen)
    {
        if (string.IsNullOrWhiteSpace(listen.Title) && listen.VideoId is { Length: > 0 } video)
        {
            return ("video", video);
        }

        return (TextNormalizer.Normalize(listen.Artist), TextNormalizer.Normalize(listen.Title));
    }

    private static string FreshName(SqliteConnection connection, string name)
    {
        var taken = connection.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = @name", ("@name", name)) > 0;
        if (!taken)
        {
            return name.Length == 0 ? "Импорт" : name;
        }

        for (var n = 2; ; n++)
        {
            var candidate = name + " (" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
            if (connection.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = @name", ("@name", candidate)) == 0)
            {
                return candidate;
            }
        }
    }

    private static string Composition(ExportPlaylist playlist)
    {
        var builder = new StringBuilder();
        foreach (var track in playlist.Tracks)
        {
            var title = string.IsNullOrWhiteSpace(track.Title) ? track.VideoId ?? "" : track.Title;
            builder.Append(TextNormalizer.Normalize(track.Artist)).Append('\t').Append(TextNormalizer.Normalize(title)).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string EndReason(ExportListen listen, long? duration)
    {
        if (!JsonExports.IsFullListen(listen.Skipped, listen.ReasonEnd))
        {
            return "skip_next";
        }

        if (string.IsNullOrWhiteSpace(listen.ReasonEnd) && listen.MsPlayed is { } played && duration is > 0 && played * 2 < duration)
        {
            return "skip_next";
        }

        return "completed";
    }

    private static double Weight(ExportListen listen, long? duration)
    {
        if (listen.MsPlayed is { } played && duration is > 0)
        {
            return Math.Clamp(played / (double)duration.Value, 0, 1);
        }

        return 0.5;
    }

    private readonly record struct WriteCounts(int Playlists, int Found, int Review, int Missing, int Listens, int Hearts, int Wishlist, bool Dismissed)
    {
        public static WriteCounts None { get; } = new(0, 0, 0, 0, 0, 0, 0, true);
    }

    private static string Origin(ExportKind kind) => kind switch
    {
        ExportKind.SpotifyExtended => "spotify_extended",
        ExportKind.YouTubeMusic => "youtube_music",
        ExportKind.M3u => "m3u",
        ExportKind.Csv => "csv",
        ExportKind.Text => "text",
        _ => "spotify",
    };

    /// <summary>
    /// The label stored on a playlist («Из Spotify»).
    /// </summary>
    /// <param name="kind">
    /// The export.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string OriginLabel(ExportKind kind) => kind switch
    {
        ExportKind.YouTubeMusic => "Из YouTube Music",
        ExportKind.M3u => "Из M3U",
        ExportKind.Csv => "Из CSV",
        ExportKind.Text => "Из текста",
        _ => "Из Spotify",
    };

    /// <summary>
    /// The source line stored on a «Желаемое» row.
    /// </summary>
    /// <param name="kind">
    /// The export.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    public static string WishlistSource(ExportKind kind) => kind switch
    {
        ExportKind.YouTubeMusic => "Импорт из YouTube Music",
        ExportKind.Spotify or ExportKind.SpotifyExtended => "Импорт из Spotify",
        _ => "Импорт списка",
    };
}
