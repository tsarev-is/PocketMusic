using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// An edition the owner can choose for scattered tracks.
/// </summary>
/// <param name="Id">
/// Its MBID.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Year">
/// Its year.
/// </param>
/// <param name="Country">
/// Its country.
/// </param>
/// <param name="Discs">
/// Its discs.
/// </param>
/// <param name="Total">
/// Its tracks.
/// </param>
/// <param name="Matched">
/// The tracks of it the library has.
/// </param>
/// <param name="GroupId">
/// The MBID of its release group.
/// </param>
public sealed record AlbumEdition(string Id, string Title, int? Year, string? Country, int Discs, int Total, int Matched, string GroupId);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<AlbumEdition>))]
internal sealed partial class AlbumEditionJson : JsonSerializerContext;

/// <summary>
/// What became of the edition the owner chose.
/// </summary>
public enum AlbumGatherResult
{
    /// <summary>
    /// The tracks are one album now.
    /// </summary>
    Gathered,

    /// <summary>
    /// A track plays or a peer receives a file: the album is gathered as soon as it ends.
    /// </summary>
    Waiting,

    /// <summary>
    /// It could not be done.
    /// </summary>
    Failed,
}

/// <summary>
/// Gathers scattered tracks into albums: one import or one folder at a time, with the tracks of the library that complete its albums. What is sure is done
/// at once and can be taken back as a whole; editions that fit equally well are offered to the owner.
/// </summary>
public sealed partial class AlbumRegroups
{
    private const int MaxRecordings = 80;
    private const int MaxGroups = 4;
    private const int MaxAlbums = 12;

    // An import waits this long for its names to be tidied and its recordings to be recognized; after that it is looked at as it is.
    private static readonly TimeSpan Patience = TimeSpan.FromDays(1);

    private readonly LibraryDbWriter _writer;
    private readonly FileRewriter _rewriter;
    private readonly TagReader _reader;
    private readonly MusicBrainzClient _client;
    private readonly ExternalServices _services;
    private readonly TimeProvider _time;
    private readonly ILogger<AlbumRegroups> _logger;
    private readonly CoverArtClient? _covers;
    private readonly HealthSignals? _signals;
    private readonly IAlbumTracklists? _tracklists;

    // The job and the owner («Запустить сейчас») may begin at once: the second one looks at what the first left.
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="writer">
    /// The writer of the library database.
    /// </param>
    /// <param name="rewriter">
    /// Changes the files of an album.
    /// </param>
    /// <param name="reader">
    /// Reads the tags.
    /// </param>
    /// <param name="client">
    /// MusicBrainz.
    /// </param>
    /// <param name="services">
    /// The external services the owner allows.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="covers">
    /// The Cover Art Archive; without it only a cover of the tracks themselves is spread.
    /// </param>
    /// <param name="signals">
    /// Tells the report of the library health about changes.
    /// </param>
    /// <param name="tracklists">
    /// The tracklists of YouTube Music; without them the downloaded singles stay as they are.
    /// </param>
    public AlbumRegroups(LibraryDbWriter writer, FileRewriter rewriter, TagReader reader, MusicBrainzClient client, ExternalServices services, TimeProvider time,
        ILogger<AlbumRegroups> logger, CoverArtClient? covers = null, HealthSignals? signals = null, IAlbumTracklists? tracklists = null)
    {
        _writer = writer;
        _rewriter = rewriter;
        _reader = reader;
        _client = client;
        _services = services;
        _time = time;
        _logger = logger;
        _covers = covers;
        _signals = signals;
        _tracklists = tracklists;
    }

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private sealed record Row(long FileId, long TrackId, long? ReleaseId, string Path, string? Recording, string? ReleaseMbid, bool Primary, long? DurationMs, long Size,
        string Codec, bool Decided, bool OwnAlbum, bool Busy, bool Asked, long? FetchedAt, long? Batch, bool InChange,
        bool Heard, bool Contradicted, long Mtime)
    {
        /// <summary>
        /// Whether tags wait to be written into the file; a busy one may also just wait for an answer of MusicBrainz.
        /// </summary>
        public bool IsWritten { get; init; }

        // The bytes of the file: known from the library, or found when it was looked at first.
        public string? Sha { get; set; }

        // The library has not read yet what is on the disk now.
        public bool Stale { get; set; }

        // The import a file came with; a file that was already in the folders belongs to its folder.
        public string Cohort => Batch is { } batch ? "batch:" + batch.ToString(CultureInfo.InvariantCulture) : "folder:" + System.IO.Path.GetDirectoryName(Path);
    }

    private static List<Row> ReadRows(SqliteConnection c) => c.Query(
        $"""
        SELECT f.id, t.id, t.release_id, f.path,
            CASE WHEN a.acoustid_state = 'confirmed' THEN a.acoustid_recording_mbid
                WHEN a.acoustid_state = 'other_recording' THEN NULL ELSE rec.mbid END,
            r.mbid, tf.is_primary, f.duration_ms, f.size, f.codec, {AlbumChangeRules.OwnerDecided},
            r.source_edition IS NOT NULL OR r.download_source_key IS NOT NULL,
            coalesce(e.outcome = 'pending' OR e.write_state IS NOT NULL AND NOT {AlbumChangeRules.NameWaits}, 0),
            coalesce(a.lookup_requested = 1 AND a.acoustid_state IN ('none', 'deferred') OR n.state = 'waiting', 0),
            (SELECT max(p.fetched_at) FROM provenance p WHERE p.file_id = f.id), b.batch,
            EXISTS (SELECT 1 FROM album_change_member m JOIN album_change g ON g.id = m.change_id
                WHERE m.file_id = f.id AND g.state IN ('planned', 'installing', 'switched')),
            coalesce(a.acoustid_state = 'confirmed' AND a.acoustid_recording_mbid IS NOT NULL, 0), coalesce(a.acoustid_state = 'other_recording', 0),
            f.mtime, f.sha256, coalesce(e.write_state IS NOT NULL AND NOT {AlbumChangeRules.NameWaits}, 0)
        FROM v_track_visible t
        JOIN track_file tf ON tf.track_id = t.id
        JOIN file f ON f.id = tf.file_id AND f.publish_state = 'published'
        JOIN recording rec ON rec.id = t.recording_id
        LEFT JOIN release r ON r.id = t.release_id
        LEFT JOIN file_analysis a ON a.file_id = f.id
        LEFT JOIN enrichment_item e ON e.file_id = f.id
        LEFT JOIN tidy_name n ON n.file_id = f.id
        LEFT JOIN (SELECT track_id, max(batch_id) AS batch FROM import_item WHERE track_id IS NOT NULL AND state = 'done' GROUP BY track_id) b ON b.track_id = t.id
        WHERE (SELECT count(*) FROM track_file o WHERE o.file_id = f.id) = 1
        ORDER BY f.path
        """,
        r => new Row(r.GetInt64(0), r.GetInt64(1), r.GetInt64OrNull(2), r.GetString(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetBoolean(6), r.GetInt64OrNull(7),
            r.GetInt64(8), r.GetString(9), r.GetBoolean(10), r.GetBoolean(11), r.GetBoolean(12), r.GetBoolean(13), r.GetInt64OrNull(14), r.GetInt64OrNull(15),
            r.GetBoolean(16), r.GetBoolean(17), r.GetBoolean(18), r.GetInt64(19)) { Sha = r.GetStringOrNull(20), IsWritten = r.GetBoolean(21) });

    // What an import was looked at with. Without MusicBrainz its recordings were not looked up, so the import is due again once the owner allows it.
    private string StampOf(IEnumerable<Row> rows) => StampOf(rows, _services.IsEnabled(OutboundProvider.MusicBrainz));

    private static string StampOf(IEnumerable<Row> rows, bool musicBrainz)
    {
        var ordered = rows.OrderBy(r => r.FileId).ToList();
        var text = string.Join('\n', ordered.Select(r => $"{r.FileId}:{r.Recording}:{r.Heard}:{r.Decided}"));
        if (ordered.Exists(r => r.Recording is not null) && !musicBrainz)
        {
            text += "\nwithout MusicBrainz";
        }

        return HashOf(text);
    }

    private static string HashOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Whether an import or a folder changed since it was looked at.
    /// </summary>
    internal static bool HasChanged(SqliteConnection c)
    {
        var (rows, known) = (ReadRows(c), Known(c));
        return Changed(rows, known, (cohort, stamp) => stamp == StampOf(cohort, true) || stamp == StampOf(cohort, false)).Any()
            || HasChangedSingles(c, rows, known) || DueParts(c, rows, known).Any();
    }

    private static Dictionary<string, string?> Known(SqliteConnection c) =>
        c.Query("SELECT key, stamp FROM album_cohort", r => (r.GetString(0), r.GetStringOrNull(1))).ToDictionary(r => r.Item1, r => r.Item2);

    private static IEnumerable<IGrouping<string, Row>> Changed(IReadOnlyList<Row> rows, IReadOnlyDictionary<string, string?> known, Func<IEnumerable<Row>, string?, bool> looked) =>
        rows.Where(r => !r.OwnAlbum).GroupBy(r => r.Cohort).Where(g => !looked(g, known.GetValueOrDefault(g.Key)));

    /// <summary>
    /// The imports and folders that changed since they were looked at, and that nothing is still expected for.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// Their numbers, ascending, with what they are looked at for.
    /// </returns>
    internal async Task<IReadOnlyList<(long Id, string Stamp)>> DueAsync(CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var due = await _writer.Database.ReadAsync(c =>
        {
            var unfinished = c.Query("""
                SELECT DISTINCT batch_id FROM import_item WHERE state IN ('receiving', 'staged', 'waiting_access', 'extracting', 'publishing')
                """, r => r.GetInt64(0)).ToHashSet();
            var (rows, known) = (ReadRows(c), Known(c));
            var singles = DueSingles(c, rows, known).Concat(DueParts(c, rows, known)).ToList();
            var changed = Changed(rows, known, (cohort, stamp) => stamp == StampOf(cohort)).Where(g => !g.Any(r => r.Batch is { } batch && unfinished.Contains(batch))).ToList();
            if (changed.Count == 0)
            {
                return singles;
            }

            var young = Now - (long)Patience.TotalMilliseconds;
            var untidy = TidyNames.Read(c).Where(n => n.Due).Select(n => n.FileId).ToHashSet();
            // The singles first: MusicBrainz, which the others may have to wait for, is not asked about them.
            return singles.Concat(changed.Where(g => !g.Any(r => r.Busy || r.InChange || r.FetchedAt > young && (r.Asked || untidy.Contains(r.FileId))))
                .Select(g => (g.Key, Stamp: StampOf(g)))).ToList();
        }, token).ConfigureAwait(false);
        return due.Count == 0 ? [] : await _writer.ExecuteAsync(c =>
        {
            foreach (var (key, _) in due)
            {
                c.Execute("INSERT OR IGNORE INTO album_cohort (key) VALUES (@k)", ("@k", key));
            }

            return due.Select(d => (Id: c.Scalar<long>("SELECT id FROM album_cohort WHERE key = @k", ("@k", d.Key)), d.Stamp)).OrderBy(d => d.Id).ToList();
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Looks at one import or folder and gathers the albums that are sure.
    /// </summary>
    /// <param name="cohortId">
    /// Its number.
    /// </param>
    /// <param name="intent">
    /// How MusicBrainz and the Cover Art Archive may be asked.
    /// </param>
    /// <param name="mayGoOn">
    /// Whether the work may still go on.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The number of albums gathered.
    /// </returns>
    internal async Task<int> CheckAsync(long cohortId, OutboundIntent intent, Func<bool>? mayGoOn, CancellationToken token)
    {
        await _turn.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await LookAsync(cohortId, intent, mayGoOn, token).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task<int> LookAsync(long cohortId, OutboundIntent intent, Func<bool>? mayGoOn, CancellationToken token)
    {
        var key = await _writer.Database.ReadAsync(c => c.Scalar<string>("SELECT key FROM album_cohort WHERE id = @id", ("@id", cohortId)), token).ConfigureAwait(false);
        if (key is null)
        {
            return 0;
        }

        if (key.StartsWith(SinglesCohort, StringComparison.Ordinal))
        {
            return await LookAtSinglesAsync(cohortId, key, intent, mayGoOn, token).ConfigureAwait(false);
        }

        if (key.StartsWith(PartsCohort, StringComparison.Ordinal))
        {
            try
            {
                return await LookAtPartsAsync(cohortId, key, intent, mayGoOn, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException or IOException or UnauthorizedAccessException)
            {
                // The album keeps its turn for the next pass.
                _logger.LogInformation($"The parts of cohort {cohortId} were not joined ({exception.GetType().Name}).");
                return 0;
            }
        }

        var rows = await _writer.Database.ReadAsync(ReadRows, token).ConfigureAwait(false);
        var cohort = rows.Where(r => r.Cohort == key && !r.OwnAlbum).ToList();
        var stamp = StampOf(cohort);
        var gathered = 0;
        var complete = true;
        try
        {
            if (_services.IsEnabled(OutboundProvider.MusicBrainz) && cohort.Any(r => r.Recording is not null))
            {
                (gathered, complete) = await GatherAsync(key, rows, cohort, intent, mayGoOn, token).ConfigureAwait(false);
            }

            gathered += await BringTogetherAsync(key, cohort, mayGoOn, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException
            or OutboundWifiRequiredException or PlaybackDeferredException or IOException or UnauthorizedAccessException)
        {
            // The import keeps its turn for the next pass.
            _logger.LogInformation($"The albums of cohort {cohortId} were not looked up ({exception.GetType().Name}).");
            return gathered;
        }

        // A file that changed since the library read it was left out: the import is looked at again when the scanner has read it.
        if (complete && !cohort.Exists(r => r.Stale))
        {
            await SetStampAsync(cohortId, stamp, token).ConfigureAwait(false);
        }

        if (gathered > 0)
        {
            _signals?.Raise();
        }

        return gathered;
    }

    private Task SetStampAsync(long cohortId, string stamp, CancellationToken token) => _writer.ExecuteAsync(c => c.Execute(
        "UPDATE album_cohort SET stamp = @s, checked_at = @now WHERE id = @id", ("@s", stamp), ("@now", Now), ("@id", cohortId)), token);

    /// <summary>
    /// Carries out the changes that waited for a track to end, for a peer or for space.
    /// </summary>
    /// <param name="ownerOnly">
    /// Only what the owner chose, not what the app decided by itself.
    /// </param>
    /// <param name="mayGoOn">
    /// Whether the work may still go on.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when each had its turn.
    /// </returns>
    internal async Task RunPlannedAsync(bool ownerOnly, Func<bool>? mayGoOn, CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var planned = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT id, state = 'switched' FROM album_change WHERE state = 'switched' OR state IN ('planned', 'installing') AND (automatic = 0 OR NOT @own)
            ORDER BY state <> 'switched', id
            """, r => (Id: r.GetInt64(0), Switched: r.GetBoolean(1)), ("@own", ownerOnly)), token).ConfigureAwait(false);
        foreach (var (change, switched) in planned)
        {
            // A change the library has already made is finished in any case: until then its files are shared under no name.
            if (!switched && mayGoOn?.Invoke() == false)
            {
                break;
            }

            await RunAsync(change, mayGoOn, token).ConfigureAwait(false);
        }

        if (planned.Count > 0)
        {
            _signals?.Raise();
        }
    }

    /// <summary>
    /// Deletes what no change needs any more: kept pictures, imports and folders whose files are gone.
    /// </summary>
    /// <returns>
    /// A task that completes when it is gone.
    /// </returns>
    internal async Task CleanAsync()
    {
        await _rewriter.CleanPicturesAsync().ConfigureAwait(false);
        var keys = await _writer.Database.ReadAsync(c =>
        {
            var known = c.Query("SELECT key FROM album_cohort", r => r.GetString(0));
            return known.Count == 0 ? [] : known.Except(CohortsOf(c)).ToList();
        }).ConfigureAwait(false);
        if (keys.Count > 0)
        {
            await _writer.ExecuteAsync(c =>
            {
                foreach (var key in keys)
                {
                    c.Execute("DELETE FROM album_change WHERE cohort = @k AND state = 'offer'", ("@k", key));
                    c.Execute("DELETE FROM album_cohort WHERE key = @k", ("@k", key));
                }
            }).ConfigureAwait(false);
        }
    }

    private static IEnumerable<string> CohortsOf(SqliteConnection c)
    {
        var rows = ReadRows(c);
        return rows.Select(r => r.Cohort).Concat(Singles(c, rows).Select(g => g.Key)).Concat(SplitAlbums(c, rows).Select(g => g.Key));
    }

    /// <summary>
    /// Gathers the tracks of an offer into the edition the owner chose.
    /// </summary>
    /// <param name="offerId">
    /// The offer.
    /// </param>
    /// <param name="edition">
    /// The edition.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What became of it.
    /// </returns>
    public async Task<AlbumGatherResult> ChooseAsync(long offerId, AlbumEdition edition, CancellationToken token = default)
    {
        var (cohort, files) = await _writer.Database.ReadAsync(c => (
            c.Scalar<string>("SELECT cohort FROM album_change WHERE id = @id AND state = 'offer'", ("@id", offerId)),
            c.Query("SELECT file_id FROM album_change_member WHERE change_id = @id", r => r.GetInt64(0), ("@id", offerId)).ToHashSet()), token).ConfigureAwait(false);
        if (cohort is null)
        {
            return AlbumGatherResult.Failed;
        }

        try
        {
            var intent = OutboundIntent.AfterImport;
            var rows = await _writer.Database.ReadAsync(ReadRows, token).ConfigureAwait(false);
            var editions = await _client.BrowseEditionsAsync(edition.GroupId, intent, token).ConfigureAwait(false);
            if ((await _client.GetReleaseAsync(edition.Id, intent, token).ConfigureAwait(false)).Value?.Group is not { } group)
            {
                return AlbumGatherResult.Failed;
            }

            var tracks = await TracksOfAsync(rows, rows.Where(r => files.Contains(r.FileId)).ToList(), editions, null, token).ConfigureAwait(false);
            if (AlbumRegroupPlanner.Decide([(group, editions)], tracks, edition.Id) is not { } decision
                || await PlanAsync(cohort, decision.Best, rows, automatic: false, intent, token).ConfigureAwait(false) is not { } plan)
            {
                return AlbumGatherResult.Failed;
            }

            var change = await _writer.ExecuteAsync(c =>
            {
                c.Execute("DELETE FROM album_change WHERE id = @id", ("@id", offerId));
                return plan.Save(c, Now);
            }, token).ConfigureAwait(false);
            var run = await RunAsync(change, null, token).ConfigureAwait(false);
            _signals?.Raise();
            return run switch
            {
                AlbumRun.Done => AlbumGatherResult.Gathered,
                AlbumRun.Cancelled => AlbumGatherResult.Failed,
                _ => AlbumGatherResult.Waiting,
            };
        }
        catch (Exception exception) when (exception is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException
            or OutboundWifiRequiredException or PlaybackDeferredException or IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"The chosen edition was not gathered ({exception.GetType().Name}).");
            return AlbumGatherResult.Failed;
        }
    }

    /// <summary>
    /// «Оставить как есть» of an offer: its tracks stay where they are and are not offered again.
    /// </summary>
    /// <param name="offerId">
    /// The offer.
    /// </param>
    /// <returns>
    /// What offers it again.
    /// </returns>
    public async Task<LibraryUndo> KeepAsync(long offerId)
    {
        await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change SET state = 'cancelled', decision = 'kept', updated_at = @now WHERE id = @id AND state = 'offer'",
            ("@now", Now), ("@id", offerId))).ConfigureAwait(false);
        _signals?.Raise();
        return new LibraryUndo(async () =>
        {
            await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change SET state = 'offer', decision = NULL WHERE id = @id AND decision = 'kept'", ("@id", offerId)))
                .ConfigureAwait(false);
            _signals?.Raise();
        });
    }

    /// <summary>
    /// «Вернуть как было» of an album: the tags, the pictures, the names and the folders of all its files at once, or of none.
    /// </summary>
    /// <param name="changeId">
    /// The change.
    /// </param>
    /// <returns>
    /// Whether the files are as before.
    /// </returns>
    public async Task<TidyUndoResult> UndoAsync(long changeId)
    {
        if (await FinishUndoAsync(changeId).ConfigureAwait(false) is { } begun)
        {
            _signals?.Raise();
            return begun;
        }

        var members = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT m.file_id, m.undo, m.edit, m.old_path, m.new_path, f.path, f.publish_state = 'published', g.kind, g.title, g.artist, g.release_id,
                m.problem, m.new_sha
            FROM album_change g JOIN album_change_member m ON m.change_id = g.id JOIN file f ON f.id = m.file_id
            WHERE g.id = @id AND g.state = 'done' AND g.decision IS NULL AND g.undo_of IS NULL
            """,
            r => (File: r.GetInt64(0), Undo: r.GetStringOrNull(1), Edit: r.GetString(2), Old: r.GetString(3), New: r.GetString(4), Path: r.GetString(5),
                Published: r.GetBoolean(6), Kind: r.GetString(7), Title: r.GetStringOrNull(8), Artist: r.GetStringOrNull(9), Release: r.GetInt64OrNull(10), Problem: r.GetStringOrNull(11), Written: r.GetStringOrNull(12)),
            ("@id", changeId))).ConfigureAwait(false);
        if (members.Count == 0 || members.Any(m => m.Undo is null))
        {
            return TidyUndoResult.Failed;
        }

        try
        {
            var files = new List<AlbumChangeFile>();
            foreach (var m in members)
            {
                var source = _rewriter.Exists(m.Path) ? _rewriter.HashOf(m.Path) : null;
                // A track that was edited, moved or replaced since, or an old place that is taken: the album is taken back as a whole or not at all.
                var edit = JsonSerializer.Deserialize(m.Edit, TagEditJson.Default.TagEdit)!;
                // Only into the very bytes the app left there: equal tags do not tell another recording, and a file that only moved has none to compare.
                var now = m.Problem is null && m.Published && m.Path == m.New && source is not null && source == m.Written ? _reader.Read(m.Path, _reader.Sniff(m.Path)) : null;
                if (now is null || _rewriter.Exists(m.Old) && !members.Any(o => FileRewriter.PathKey(o.New) == FileRewriter.PathKey(m.Old) && _rewriter.IsSameDocument(o.New, m.Old))
                    || TagWriter.CanWrite(_reader.Sniff(m.Path).Container) && !WithoutTitle(edit).IsAlreadyIn(now))
                {
                    await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change SET problem = 'changed' WHERE id = @id", ("@id", changeId))).ConfigureAwait(false);
                    _signals?.Raise();
                    return TidyUndoResult.Changed;
                }

                var before = JsonSerializer.Deserialize(m.Undo!, TagEditJson.Default.TagEdit)! with { TargetPath = null };
                files.Add(new AlbumChangeFile(m.File, m.New, m.Old, WithoutLaterNames(before, edit, now)) { Source = source });
            }

            var undo = new AlbumChangePlan(members[0].Kind, files)
            {
                Automatic = false, UndoOf = changeId, Title = members[0].Title, Artist = members[0].Artist, ReleaseId = members[0].Release,
            };
            var change = await _writer.ExecuteAsync(c => undo.Save(c, Now)).ConfigureAwait(false);
            var run = await RunAsync(change, null, default).ConfigureAwait(false);
            if (run is not AlbumRun.Done)
            {
                // Nothing was touched, unless the library has the former files already: then the rest is finished when they are free.
                await _writer.ExecuteAsync(c => c.Execute(
                    $"DELETE FROM album_change WHERE id = @id AND state IN ('planned', 'cancelled') AND {NoCopiesLeft}", ("@id", change))).ConfigureAwait(false);
            }

            _signals?.Raise();
            return run switch
            {
                AlbumRun.Done => TidyUndoResult.Restored,
                AlbumRun.Busy => TidyUndoResult.Busy,
                _ => TidyUndoResult.Failed,
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"An album was not taken back ({exception.GetType().Name}).");
            return TidyUndoResult.Failed;
        }
    }

    // An earlier «Вернуть как было» is in the library already and its files were held: it is finished, not begun again. Null when there is none.
    private async Task<TidyUndoResult?> FinishUndoAsync(long changeId)
    {
        var undo = await _writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT id FROM album_change WHERE undo_of = @id AND state = 'switched'", ("@id", changeId)))
            .ConfigureAwait(false);
        return undo is not { } change ? null
            : await RunAsync(change, null, default).ConfigureAwait(false) == AlbumRun.Done ? TidyUndoResult.Restored : TidyUndoResult.Busy;
    }

    // A change whose copies are still on the disk keeps its record: only the record knows their names.
    private const string NoCopiesLeft =
        "NOT EXISTS (SELECT 1 FROM album_change_member m WHERE m.change_id = album_change.id AND m.part_path IS NOT NULL)";

    /// <summary>
    /// Prepares the change that puts the cover of an album into its files: peers see the files, not the library. The caller saves it together with the cover.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="picture">
    /// The picture.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The change, or <see langword="null"/> when no file needs it.
    /// </returns>
    internal async Task<AlbumChangePlan?> PlanCoverAsync(long releaseId, string picture, CancellationToken token)
    {
        if (_rewriter.KeepPicture(await File.ReadAllBytesAsync(picture, token).ConfigureAwait(false)) is not { } kept)
        {
            return null;
        }

        var edit = new TagEdit { CoverPath = kept.Path, CoverSha256 = kept.Sha256 };
        var rows = (await _writer.Database.ReadAsync(ReadRows, token).ConfigureAwait(false))
            .Where(r => r.ReleaseId == releaseId && r is { Decided: false, InChange: false } && IsWritable(r.Path)).ToList();
        var files = new List<AlbumChangeFile>();
        foreach (var row in rows)
        {
            if (await TrackOfAsync(row, true, token).ConfigureAwait(false) is { } track && track.Tags.Artwork?.Sha256 != kept.Sha256)
            {
                files.Add(new AlbumChangeFile(row.FileId, row.Path, row.Path, edit) { Source = track.Source });
            }
        }

        return files.Count == 0 ? null : new AlbumChangePlan(AlbumChangePlan.Cover, files)
        {
            ReleaseId = releaseId, Matched = files.Count, Total = files.Count,
        };
    }

    /// <summary>
    /// Carries out a saved change. What cannot be done now is done in a later pass.
    /// </summary>
    /// <param name="changeId">
    /// The change.
    /// </param>
    /// <param name="mayGoOn">
    /// Whether the work may still go on.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the files are changed, or wait for it.
    /// </returns>
    internal Task RunSavedAsync(long changeId, Func<bool>? mayGoOn, CancellationToken token) => RunAsync(changeId, mayGoOn, token);

    /// <summary>
    /// Puts the pictures of before back into the files of an album.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// <see cref="TidyUndoResult.Restored"/> when the files have them, also when the cover was never in the files.
    /// </returns>
    internal async Task<TidyUndoResult> TakeCoverBackAsync(long releaseId)
    {
        var change = await _writer.ExecuteAsync(c =>
        {
            // What was not written yet is not written any more.
            c.Execute($"""
                DELETE FROM album_change WHERE state IN ('planned', 'cancelled') AND {NoCopiesLeft}
                    AND id = (SELECT change_id FROM tidy_cover WHERE release_id = @r AND state = 'fixed')
                """, ("@r", releaseId));
            return c.Query("SELECT g.id, g.state, g.decision FROM tidy_cover x JOIN album_change g ON g.id = x.change_id WHERE x.release_id = @r AND x.state = 'fixed'",
                r => (Id: r.GetInt64(0), State: r.GetString(1), Decision: r.GetStringOrNull(2)), ("@r", releaseId)).FirstOrDefault();
        }).ConfigureAwait(false);
        if (change.State is not null && await FinishUndoAsync(change.Id).ConfigureAwait(false) is { } begun and not TidyUndoResult.Restored)
        {
            return begun;
        }

        if (change.State is null || change.Decision == "undone")
        {
            // The files have their pictures of before: they never got others, or an earlier try ended between the files and the library.
            return TidyUndoResult.Restored;
        }

        return change.State == "done" ? await UndoAsync(change.Id).ConfigureAwait(false) : TidyUndoResult.Busy;
    }

    // A title or an artist that changed after the album was gathered is not a part of the album: taking the album back leaves it.
    private static TagEdit WithoutLaterNames(TagEdit undo, TagEdit edit, TagSnapshot now)
    {
        var title = edit.Title is not null && edit.Title != now.Title;
        var artist = (edit.Artist is not null || edit.CreditedArtists is not null)
            && !new TagEdit { Artist = edit.Artist, ArtistMbid = edit.ArtistMbid, CreditedArtists = edit.CreditedArtists }.IsAlreadyIn(now);
        if (!title && !artist)
        {
            return undo;
        }

        var clear = undo.Clear?.Where(field => !(title && field == "title") && !(artist && (field is "artist" or TagEdit.ArtistIdentity))).ToList();
        return undo with
        {
            Title = title ? null : undo.Title,
            Artist = artist ? null : undo.Artist, Artists = artist ? null : undo.Artists, ArtistMbid = artist ? null : undo.ArtistMbid,
            CreditedArtists = artist ? null : undo.CreditedArtists,
            Clear = clear is { Count: > 0 } ? clear : null,
        };
    }

    // A title tidied since the album was gathered is no reason to keep the album.
    private static TagEdit WithoutTitle(TagEdit edit) => edit with { Title = null, Artist = null, ArtistMbid = null, CreditedArtists = null };

    private async Task<AlbumRun> RunAsync(long changeId, Func<bool>? mayGoOn, CancellationToken token)
    {
        var run = await _rewriter.RunAlbumAsync(changeId, mayGoOn, token).ConfigureAwait(false);
        if (run == AlbumRun.Cancelled)
        {
            // The files changed under the plan: the import is looked at anew.
            await _writer.ExecuteAsync(c => c.Execute(
                """
                UPDATE album_cohort SET stamp = NULL WHERE key = (SELECT cohort FROM album_change WHERE id = @id AND state = 'cancelled' AND problem = 'changed')
                """, ("@id", changeId)), CancellationToken.None).ConfigureAwait(false);
        }

        _logger.LogInformation($"Change {changeId} of an album: {run}.");
        return run;
    }

    // The bytes first, then the tags: a file that changes in between is not the one the plan names.
    private async Task<RegroupTrack?> TrackOfAsync(Row row, bool inCohort, CancellationToken token)
    {
        if (!row.Decided)
        {
            row.Sha = await _rewriter.SourceAsync(row.FileId, row.Path, new FileStamp(row.Size, row.Mtime), row.Sha, token).ConfigureAwait(false);
            row.Stale = row.Sha is null;
            if (row.Stale)
            {
                return null;
            }
        }

        var sniff = _reader.Sniff(row.Path);
        var tags = _reader.Read(row.Path, sniff);
        return tags.ReadInterrupted ? null : new RegroupTrack(row.FileId, row.TrackId, row.Path, tags)
        {
            Recording = row.Recording, Heard = row.Heard, Contradicted = row.Contradicted, ReleaseId = row.ReleaseId, DurationMs = tags.DurationMs ?? row.DurationMs, InCohort = inCohort, Protected = row.Decided,
            Primary = row.Primary, Size = row.Size, Lossless = row.Codec.ToLowerInvariant() is "flac" or "alac" or "pcm" or "wav", Source = row.Sha,
        };
    }

    // The tracks of the import, and those of the library that are on the same editions.
    private async Task<List<RegroupTrack>> TracksOfAsync(IReadOnlyList<Row> all, IReadOnlyList<Row> cohort, IEnumerable<MbRelease> editions, Func<bool>? mayGoOn,
        CancellationToken token)
    {
        var recordings = editions.SelectMany(e => e.Media).SelectMany(m => m.Tracks).Select(t => t.RecordingId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = cohort.Select(r => r.FileId).ToHashSet();
        var tracks = new List<RegroupTrack>();
        foreach (var row in cohort.Where(r => !r.InChange).Concat(all.Where(r => !own.Contains(r.FileId)
            && r is { OwnAlbum: false, InChange: false, Busy: false, Recording: { } recording } && recordings.Contains(recording))))
        {
            token.ThrowIfCancellationRequested();
            if (row.Sha is null && mayGoOn?.Invoke() == false)
            {
                // A file the library has no hash of is read whole.
                throw new PlaybackDeferredException();
            }

            if (await TrackOfAsync(row, own.Contains(row.FileId), token).ConfigureAwait(false) is { } track)
            {
                tracks.Add(track);
            }
        }

        return tracks;
    }

    private async Task<(int Gathered, bool Complete)> GatherAsync(string key, IReadOnlyList<Row> all, List<Row> cohort, OutboundIntent intent, Func<bool>? mayGoOn,
        CancellationToken token)
    {
        var groups = await GroupsAsync(all, cohort, intent, token).ConfigureAwait(false);
        var editions = new Dictionary<string, IReadOnlyList<MbRelease>>();
        var left = cohort.ToList();
        var gathered = 0;
        await _writer.ExecuteAsync(c => c.Execute("DELETE FROM album_change WHERE cohort = @k AND state = 'offer'", ("@k", key)), token).ConfigureAwait(false);
        for (var album = 0; album < MaxAlbums && left.Count > 0; album++)
        {
            var remaining = left.Where(r => r.Recording is not null).Select(r => r.Recording!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var next = groups.Where(g => g.Recordings.Overlaps(remaining))
                .OrderByDescending(g => g.Recordings.Count(remaining.Contains)).ThenBy(g => g.Group.SecondaryTypes.Count > 0)
                .ThenBy(g => g.Group.PrimaryType != "Album").ThenBy(g => g.Group.FirstReleaseDate ?? "9999", StringComparer.Ordinal).Take(MaxGroups).ToList();
            if (next.Count == 0)
            {
                break;
            }

            foreach (var group in next.Where(g => !editions.ContainsKey(g.Group.Id)))
            {
                editions[group.Group.Id] = await _client.BrowseEditionsAsync(group.Group.Id, intent, token).ConfigureAwait(false);
            }

            var candidates = next.Select(g => (g.Group, editions[g.Group.Id])).ToList();
            var tracks = await TracksOfAsync(all, left, candidates.SelectMany(g => g.Item2), mayGoOn, token).ConfigureAwait(false);
            if (AlbumRegroupPlanner.Decide(candidates, tracks) is not { } decision)
            {
                // None of these albums is here: the groups behind them have their turn.
                groups = [.. groups.Where(g => !next.Contains(g))];
                continue;
            }

            var used = decision.Best.Matches.Select(m => m.Track.FileId).ToHashSet();
            left = [.. left.Where(r => !used.Contains(r.FileId))];
            all = [.. all.Where(r => !used.Contains(r.FileId))];
            if (!decision.Sure)
            {
                if (decision.Choices.Count == 1
                    && await PlanAsync(key, decision.Best, all, automatic: true, null, token).ConfigureAwait(false) is null)
                {
                    // The only edition is what the tracks are already: there is nothing to ask.
                    continue;
                }

                await OfferAsync(key, decision, token).ConfigureAwait(false);
                continue;
            }

            if (await PlanAsync(key, decision.Best, all, automatic: true, intent, token).ConfigureAwait(false) is not { } plan)
            {
                continue;
            }

            if (mayGoOn?.Invoke() == false)
            {
                return (gathered, false);
            }

            var change = await _writer.ExecuteAsync(c => plan.Save(c, Now), token).ConfigureAwait(false);
            if (await RunAsync(change, mayGoOn, token).ConfigureAwait(false) == AlbumRun.Done)
            {
                gathered++;
            }
        }

        return (gathered, true);
    }

    private sealed record GroupOf(MbReleaseGroup Group, HashSet<string> Recordings);

    private async Task<List<GroupOf>> GroupsAsync(IReadOnlyList<Row> all, IReadOnlyList<Row> cohort, OutboundIntent intent, CancellationToken token)
    {
        var groups = new Dictionary<string, GroupOf>(StringComparer.OrdinalIgnoreCase);
        foreach (var mbid in cohort.Where(r => r is { Recording: not null, Decided: false }).Select(r => r.Recording!).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRecordings))
        {
            token.ThrowIfCancellationRequested();
            var recording = (await _client.GetRecordingAsync(mbid, intent, token).ConfigureAwait(false)).Value;
            foreach (var group in recording?.Releases.Select(r => r.Group).OfType<MbReleaseGroup>() ?? [])
            {
                if (!groups.TryGetValue(group.Id, out var known))
                {
                    groups[group.Id] = known = new GroupOf(group, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }

                known.Recordings.Add(mbid);
            }
        }

        // A single song says nothing by itself: its albums are looked at only when the library has one of them, or the file names its edition.
        var editions = cohort.Select(r => r.ReleaseMbid).Concat(all.Where(r => r.Recording is not null).Select(r => r.ReleaseMbid)).OfType<string>().ToHashSet();
        var albums = editions.Count == 0 ? [] : await _writer.Database.ReadAsync(c => c.Query(
            "SELECT r.mbid, g.mbid FROM release r JOIN release_group g ON g.id = r.release_group_id WHERE r.mbid IS NOT NULL AND g.mbid IS NOT NULL",
            r => (Edition: r.GetString(0), Group: r.GetString(1))), token).ConfigureAwait(false);
        var inLibrary = albums.Where(a => editions.Contains(a.Edition)).Select(a => a.Group).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. groups.Values.Where(g => g.Recordings.Count > 1 || inLibrary.Contains(g.Group.Id))];
    }

    private Task OfferAsync(string key, RegroupDecision decision, CancellationToken token)
    {
        var editions = decision.Choices.Select(p => new AlbumEdition(p.Edition.Id, p.Edition.Title, p.Edition.Year, p.Edition.Country, p.Edition.Media.Count, p.Total,
            p.Matched, p.Group.Id)).ToList();
        var best = decision.Best;
        return _writer.ExecuteAsync(c =>
        {
            var id = c.Insert(
                """
                INSERT INTO album_change (kind, state, cohort, group_mbid, title, artist, matched, total, candidates, created_at, updated_at)
                VALUES ('regroup', 'offer', @cohort, @group, @title, @artist, @matched, @total, @candidates, @now, @now)
                """,
                ("@cohort", key), ("@group", best.Group.Id), ("@title", best.Edition.Title), ("@artist", MbCreditText.Join(best.Edition.Credits)), ("@matched", best.Matched),
                ("@total", best.Total), ("@candidates", JsonSerializer.Serialize(editions, AlbumEditionJson.Default.ListAlbumEdition)), ("@now", Now));
            foreach (var match in best.Matches.Where(m => !m.Track.Protected))
            {
                c.Execute("INSERT INTO album_change_member (change_id, file_id, edit, old_path, new_path) VALUES (@c, @f, '{}', @p, @p)",
                    ("@c", id), ("@f", match.Track.FileId), ("@p", match.Track.Path));
            }
        }, token);
    }

    /// <summary>
    /// The change that gathers an album, or <see langword="null"/> when it is gathered already or a file the owner keeps stands in its way.
    /// </summary>
    private async Task<AlbumChangePlan?> PlanAsync(string key, RegroupPlan plan, IReadOnlyList<Row> all, bool automatic, OutboundIntent? intent, CancellationToken token)
    {
        var movable = plan.Matches.Where(m => !m.Track.Protected).ToList();
        var edits = movable.ToDictionary(m => m.Track.FileId, m => RegroupTags.Of(plan, m));
        // Without an intent only the question is asked whether there is anything to change: no picture is looked for and nothing is remembered.
        var cover = intent is null ? null : await CoverAsync(plan, movable, intent, token).ConfigureAwait(false);
        if (cover is { } picture)
        {
            foreach (var match in movable.Where(m => m.Track.Tags.Artwork?.Sha256 != picture.Sha256 && IsWritable(m.Track.Path)))
            {
                edits[match.Track.FileId] = edits[match.Track.FileId] with { CoverPath = picture.Path, CoverSha256 = picture.Sha256 };
            }
        }

        if (intent is not null)
        {
            await ConfirmNamesAsync(movable, token).ConfigureAwait(false);
        }

        var after = movable.Select(m => (m.Track.FileId, m.Track.Path, After: edits[m.Track.FileId].ApplyTo(m.Track.Tags))).ToList();
        var targets = _rewriter.AlbumTargets(after);
        if (await OtherEditionAsync(plan, targets, token).ConfigureAwait(false))
        {
            targets = _rewriter.AlbumTargets(after, $" [{plan.Edition.Id[..Math.Min(8, plan.Edition.Id.Length)]}]");
        }

        var moves = movable.Any(m => targets[m.Track.FileId] != m.Track.Path);
        foreach (var kept in plan.Matches.Where(m => m.Track.Protected))
        {
            // The owner keeps this track as it is: an album it is in already is not taken away from it, and nothing takes its name.
            if (moves && kept.Track.ReleaseId is { } release && AlbumRegroupPlanner.AlbumAgrees(kept.Track.Tags.Album, plan.Edition.Title)
                    && movable.Any(m => m.Track.ReleaseId == release)
                || targets.Values.Any(t => FileRewriter.PathKey(t) == FileRewriter.PathKey(kept.Track.Path)))
            {
                _logger.LogInformation($"An album waits: file {kept.Track.FileId} stays as the owner keeps it.");
                return null;
            }
        }

        var marks = await _writer.Database.ReadAsync(c => movable.ToDictionary(m => m.Track.FileId, m => c.Query(
            """
            SELECT m.lesser_of, t.release_id, r.mbid FROM track_file tf JOIN track t ON t.id = tf.track_id LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN album_change_member m ON m.file_id = tf.file_id AND m.lesser_of IS NOT NULL
                AND EXISTS (SELECT 1 FROM album_change g WHERE g.id = m.change_id AND g.state = 'done' AND coalesce(g.decision, '') <> 'undone')
            WHERE tf.file_id = @f ORDER BY m.change_id DESC LIMIT 1
            """, r => (Lesser: r.GetInt64OrNull(0), Edition: r.GetStringOrNull(2)), ("@f", m.Track.FileId)).FirstOrDefault()), token).ConfigureAwait(false);
        var files = movable.Where(m => targets[m.Track.FileId] != m.Track.Path || m.LesserOf is { } better && marks[m.Track.FileId].Lesser != better
                || (IsWritable(m.Track.Path) ? !edits[m.Track.FileId].IsAlreadyIn(m.Track.Tags) : marks[m.Track.FileId].Edition != plan.Edition.Id))
            .Select(m => new AlbumChangeFile(m.Track.FileId, m.Track.Path, targets[m.Track.FileId], edits[m.Track.FileId])
            {
                Source = m.Track.Source,
                Disc = m.Disc.Position, Position = m.Slot.Position, LesserOf = m.LesserOf,
                Evidence = m.LesserOf is not null ? "copy" : m.Evidence == RegroupEvidence.Recording ? "recording" : "position",
            }).ToList();
        return files.Count == 0 ? null : new AlbumChangePlan(AlbumChangePlan.Regroup, files)
        {
            Automatic = automatic, Cohort = key, ReleaseMbid = plan.Edition.Id, GroupMbid = plan.Group.Id, Title = plan.Edition.Title,
            Artist = MbCreditText.Join(plan.Edition.Credits), Total = plan.Total,
            // A track the owner keeps elsewhere is in the library, but not in this album.
            Matched = plan.Matches.Where(m => !m.Track.Protected || AlbumRegroupPlanner.AlbumAgrees(m.Track.Tags.Album, plan.Edition.Title))
                .Select(m => m.Slot).Distinct().Count(),
        };
    }

    // With its number in the tags a title like «7 Rings» would look like one with the number of the track in front: MusicBrainz says it is the title.
    private Task ConfirmNamesAsync(IReadOnlyList<RegroupMatch> matches, CancellationToken token)
    {
        var named = matches.Where(m => m.Evidence == RegroupEvidence.Recording && m.Track.Tags.Title is { } title && title == m.Slot.Title
            && TagNoise.NumberAtStart(title) is not null).ToList();
        return named.Count == 0 ? Task.CompletedTask : _writer.ExecuteAsync(c =>
        {
            foreach (var match in named)
            {
                TidyNames.Confirm(c, match.Track.FileId, match.Slot.Title, Now);
            }
        }, token);
    }

    private bool IsWritable(string path) => TagWriter.CanWrite(_reader.Sniff(path).Container);

    // Another edition of the same name and year has the folder already: this one gets a folder of its own.
    private async Task<bool> OtherEditionAsync(RegroupPlan plan, IReadOnlyDictionary<long, string> targets, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(targets.Values.First())! + Path.DirectorySeparatorChar;
        return await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.id FROM file f JOIN track_file tf ON tf.file_id = f.id JOIN track t ON t.id = tf.track_id JOIN release r ON r.id = t.release_id
            WHERE f.publish_state = 'published' AND t.state = 'active' AND r.mbid IS NOT NULL AND r.mbid <> @edition
              AND substr(f.path, 1, length(@folder)) = @folder AND instr(substr(f.path, length(@folder) + 1), @separator) = 0
            """, r => r.GetInt64(0), ("@edition", plan.Edition.Id), ("@folder", folder), ("@separator", Path.DirectorySeparatorChar.ToString())), token).ConfigureAwait(false)
            is { Count: > 0 } others && others.Any(id => !targets.ContainsKey(id));
    }

    // One picture for the album when its tracks have none, different ones or a poor one: the front of the edition, else the good one most of the tracks have.
    private async Task<(string Path, string Sha256)?> CoverAsync(RegroupPlan plan, IReadOnlyList<RegroupMatch> movable, OutboundIntent intent, CancellationToken token)
    {
        var writable = movable.Where(m => IsWritable(m.Track.Path)).ToList();
        var pictures = writable.Select(m => m.Track.Tags.Artwork).ToList();
        var kinds = pictures.OfType<ArtworkFacts>().GroupBy(a => a.Sha256).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        var first = kinds.FirstOrDefault()?.First();
        if (writable.Count == 0 || kinds.Count == 1 && pictures.TrueForAll(p => p is not null) && TidyCovers.ReasonOf(first!.Width, first.Height, 1) is null
            || await HasOwnerCoverAsync(plan.Matches, token).ConfigureAwait(false))
        {
            return null;
        }

        if (_covers is not null && _services.IsEnabled(OutboundProvider.CoverArtArchive))
        {
            try
            {
                if (await _covers.FindFrontAsync(plan.Edition.Id, false, intent, token, accept: source => source.Image.Side >= TidyCovers.MinimumSide).ConfigureAwait(false) is { } front)
                {
                    return _rewriter.KeepPicture(await File.ReadAllBytesAsync(front.Path, token).ConfigureAwait(false));
                }
            }
            catch (Exception exception) when (exception is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException
                or OutboundWifiRequiredException or IOException)
            {
                _logger.LogInformation($"The cover of an album was not looked up ({exception.GetType().Name}).");
            }
        }

        var good = kinds.FirstOrDefault(g => g.First() is { Width: not null, Height: not null } a && TidyCovers.ReasonOf(a.Width, a.Height, 1) is null);
        if (good is null || good.Count() * 2 < writable.Count)
        {
            return null;
        }

        var source = writable.First(m => m.Track.Tags.Artwork?.Sha256 == good.Key).Track.Path;
        return _reader.ReadPicture(source, good.Key) is { } bytes ? _rewriter.KeepPicture(bytes) : null;
    }

    private Task<bool> HasOwnerCoverAsync(IReadOnlyList<RegroupMatch> matches, CancellationToken token)
    {
        var releases = string.Join(',', matches.Select(m => m.Track.ReleaseId).OfType<long>().Distinct());
        var files = string.Join(',', matches.Select(m => m.Track.FileId).Distinct());
        return _writer.Database.ReadAsync(c => c.Scalar<long>(
            $"""
            SELECT EXISTS (SELECT 1 FROM cover_origin WHERE provider = 'owner' AND release_id IN ({releases}))
                OR EXISTS (SELECT 1 FROM owner_edit w WHERE w.cover = 1 AND (w.file_id IN ({files}) OR EXISTS (
                    SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = w.file_id AND t.release_id IN ({releases}))))
            """) == 1, token);
    }

    // An album whose tags are already right, with its files in several folders: only the places change, and no service is asked.
    private async Task<int> BringTogetherAsync(string key, IReadOnlyList<Row> cohort, Func<bool>? mayGoOn, CancellationToken token)
    {
        var gathered = 0;
        var releases = cohort.Select(r => r.ReleaseId).OfType<long>().Distinct().ToHashSet();
        if (releases.Count == 0)
        {
            return 0;
        }

        var rows = (await _writer.Database.ReadAsync(ReadRows, token).ConfigureAwait(false)).Where(r => r.ReleaseId is { } id && releases.Contains(id)).ToList();
        foreach (var album in rows.GroupBy(r => r.ReleaseId!.Value).Where(g => g.Select(r => Path.GetDirectoryName(r.Path)).Distinct().Count() > 1))
        {
            if (album.Any(r => r.Decided || r.OwnAlbum || r.Busy || r.InChange) || mayGoOn?.Invoke() == false)
            {
                continue;
            }

            var tracks = new List<RegroupTrack>();
            foreach (var row in album)
            {
                token.ThrowIfCancellationRequested();
                if (await TrackOfAsync(row, true, token).ConfigureAwait(false) is { } track)
                {
                    tracks.Add(track);
                }
            }

            var first = tracks.FirstOrDefault()?.Tags;
            if (tracks.Count != album.Count() || first?.Album is not { Length: > 0 } title || AlbumRegroupPlanner.SaysNothing(title)
                || tracks.Any(t => t.Tags.Album != title || t.Tags.AlbumArtist != first.AlbumArtist || t.Tags.Year != first.Year || t.Tags.TrackNumber is null
                    || t.Tags.DiscTotal != first.DiscTotal || t.Tags.DiscTotal is null && t.Tags.DiscNumber > 1)
                || string.IsNullOrWhiteSpace(first.AlbumArtist) && tracks.Select(t => t.Tags.Artists.FirstOrDefault()).Distinct().Count() > 1
                || tracks.Select(t => (t.Tags.DiscNumber ?? 1, t.Tags.TrackNumber)).Distinct().Count() != tracks.Count)
            {
                continue;
            }

            var targets = _rewriter.AlbumTargets([.. tracks.Select(t => (t.FileId, t.Path, t.Tags))]);
            var files = tracks.Where(t => targets[t.FileId] != t.Path).Select(t => new AlbumChangeFile(t.FileId, t.Path, targets[t.FileId], new TagEdit())
            {
                Source = t.Source,
                Disc = t.Tags.DiscNumber, Position = t.Tags.TrackNumber, Evidence = "tags",
            }).ToList();
            if (files.Count == 0)
            {
                continue;
            }

            var plan = new AlbumChangePlan(AlbumChangePlan.Regroup, files)
            {
                Cohort = key, ReleaseId = album.Key, Title = title, Artist = first.AlbumArtist ?? first.Artists.FirstOrDefault(), Matched = tracks.Count,
                Total = first.TrackTotal is { } total && first.DiscTotal is null or 1 ? Math.Max(total, tracks.Count) : tracks.Count,
            };
            var change = await _writer.ExecuteAsync(c => plan.Save(c, Now), token).ConfigureAwait(false);
            if (await RunAsync(change, mayGoOn, token).ConfigureAwait(false) == AlbumRun.Done)
            {
                gathered++;
            }
        }

        return gathered;
    }
}
