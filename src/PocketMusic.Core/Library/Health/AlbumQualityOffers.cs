using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// A better copy of an album or a track that waits for the owner.
/// </summary>
/// <param name="Title">
/// The title of the album or the track.
/// </param>
/// <param name="Artist">
/// Its artist.
/// </param>
/// <param name="Cover">
/// The hash of its cover, when it has one.
/// </param>
/// <param name="Source">
/// The label of the source that has the copy («Soulseek»).
/// </param>
/// <param name="Quality">
/// The quality of the copy («MP3 320»).
/// </param>
/// <param name="CurrentQuality">
/// The quality of the album or the track («Opus 138»).
/// </param>
/// <param name="FoundAt">
/// When it was found.
/// </param>
public abstract record QualityOffer(string Title, string Artist, string? Cover, string Source, string Quality, string CurrentQuality, DateTimeOffset FoundAt)
{
    /// <summary>
    /// Whether the offer keeps the copy it found: «Заменить» downloads it without a new search.
    /// </summary>
    public bool HasCopy { get; init; }

    /// <summary>
    /// Whether the copy kept could not be fetched the last time: its peer was offline or no longer shares it.
    /// </summary>
    public bool Unavailable { get; init; }
}

/// <summary>
/// A better copy of an album that waits for the owner.
/// </summary>
/// <param name="ReleaseId">
/// The album.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artist">
/// Its artist.
/// </param>
/// <param name="Cover">
/// The hash of its cover, when it has one.
/// </param>
/// <param name="Source">
/// The label of the source that has the copy («Soulseek»).
/// </param>
/// <param name="Quality">
/// The quality of the copy («MP3 320»).
/// </param>
/// <param name="CurrentQuality">
/// The quality of the album («Opus 138»).
/// </param>
/// <param name="Coverage">
/// The tracks the copy has, «12/12».
/// </param>
/// <param name="FoundAt">
/// When it was found.
/// </param>
public sealed record AlbumQualityOffer(long ReleaseId, string Title, string Artist, string? Cover, string Source, string Quality, string CurrentQuality,
    string? Coverage, DateTimeOffset FoundAt) : QualityOffer(Title, Artist, Cover, Source, Quality, CurrentQuality, FoundAt)
{
    /// <summary>
    /// The tracks of the album with the files the copy was weighed against («track:file,...»).
    /// </summary>
    internal string? Files { get; init; }

    /// <summary>
    /// The primary file of each track the copy was weighed against, by the track.
    /// </summary>
    internal IReadOnlyDictionary<long, long> FileOf => (Files ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(pair => pair.Split(':')).Where(pair => pair.Length == 2)
        .ToDictionary(pair => long.Parse(pair[0], System.Globalization.CultureInfo.InvariantCulture),
            pair => long.Parse(pair[1], System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>
/// A better copy of a single track that waits for the owner.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="ReleaseId">
/// Its release, when it has one.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artist">
/// Its artist.
/// </param>
/// <param name="Cover">
/// The hash of its cover, when it has one.
/// </param>
/// <param name="Source">
/// The label of the source that has the copy («Soulseek»).
/// </param>
/// <param name="Quality">
/// The quality of the copy («MP3 320»).
/// </param>
/// <param name="CurrentQuality">
/// The quality of the track («MP3 128»).
/// </param>
/// <param name="FoundAt">
/// When it was found.
/// </param>
public sealed record TrackQualityOffer(long TrackId, long? ReleaseId, string Title, string Artist, string? Cover, string Source, string Quality,
    string CurrentQuality, DateTimeOffset FoundAt) : QualityOffer(Title, Artist, Cover, Source, Quality, CurrentQuality, FoundAt)
{
    /// <summary>
    /// The primary file the copy was weighed against.
    /// </summary>
    internal long FileId { get; init; }
}

/// <summary>
/// An album whose turn to be checked came.
/// </summary>
/// <param name="ReleaseId">
/// The album.
/// </param>
/// <param name="Files">
/// Its tracks and their files now: what the answer belongs to.
/// </param>
/// <param name="Refused">
/// The quality the owner does not want offered, or <see langword="null"/>.
/// </param>
internal sealed record DueAlbum(long ReleaseId, string Files, QualityFacts? Refused)
{
    /// <summary>
    /// Its files as they were when its turn came, with their sizes and modification times: what an offer is weighed against.
    /// </summary>
    internal string? Versions { get; init; }
}

/// <summary>
/// A single track whose turn to be checked came.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="FileId">
/// Its primary file now: what the answer belongs to.
/// </param>
/// <param name="Refused">
/// The quality the owner does not want offered, or <see langword="null"/>.
/// </param>
internal sealed record DueTrack(long TrackId, long FileId, QualityFacts? Refused)
{
    /// <summary>
    /// The size and the modification time of the file when its turn came: what an offer is weighed against.
    /// </summary>
    internal string? Version { get; init; }
}

/// <summary>
/// The better copies of albums and of single tracks the check found, with the copy each offer keeps, what the owner answered, and when each
/// album and track was looked at.
/// </summary>
/// <param name="writer">
/// The library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="quality">
/// «Достаточное качество»: an offer for what reaches it is not shown.
/// </param>
public sealed partial class AlbumQualityOffers(LibraryDbWriter writer, TimeProvider time, QualitySettings? quality = null)
{
    // The «+» before a state keeps the tracks of an album on the index of the album; the planner would read every track of the library for each album.
    // The tracks of the album «r» with their files: a replaced, an added or a deleted track makes another text, a hidden one does not.
    internal const string Files = """
        (SELECT group_concat(x.track_id || ':' || x.file_id) FROM (
            SELECT tf.track_id, tf.file_id FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
            WHERE t.release_id = r.id AND +t.state = 'active' ORDER BY tf.track_id) x)
        """;

    // The files of the album with their sizes and modification times: a file rewritten in place keeps its ID, not these.
    internal const string Versions = """
        (SELECT group_concat(x.v) FROM (
            SELECT tf.track_id || ':' || tf.file_id || ':' || f.size || ':' || f.mtime AS v FROM track t
            JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
            WHERE t.release_id = r.id AND +t.state = 'active' ORDER BY tf.track_id) x)
        """;

    // A visible album of several tracks with at least one visible track: downloaded, imported or found in a folder. A single track is no
    // album: it is checked as a track.
    internal const string Checked = """
        r.hidden_at IS NULL
            AND (SELECT count(*) FROM track t WHERE t.release_id = r.id AND +t.state = 'active') > 1
            AND EXISTS (SELECT 1 FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
                WHERE t.release_id = r.id AND +t.state = 'active' AND t.hidden_at IS NULL)
        """;

    private const string Replacing = "a.release_id = r.id AND a.state IN ('downloading', 'submitted', 'waiting')";

    // The answer of a replacement started since the offer: done (also when «Вернуть прежний» brought the files back), or not the same recordings.
    // A copy that did not come at all answers nothing: the offer stays, as «temporarily unavailable».
    private const string Settled = "a.release_id = r.id AND a.state IN ('replaced', 'rejected') AND a.reason IS NOT 'lost' AND a.created_at >= o.found_at";

    private const string Lost = "a.release_id = r.id AND a.state = 'rejected' AND a.reason IS 'lost' AND a.created_at >= o.found_at";

    /// <summary>
    /// Raised when an offer came or went; on any thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// «Достаточное качество» of the owner.
    /// </summary>
    internal QualityGoal Goal => quality?.Goal ?? QualityGoal.Standard;

    /// <summary>
    /// Tells the readers to read the offers again: «Достаточное качество» changed, and an offer may no longer be needed.
    /// </summary>
    public void Refresh() => Changed?.Invoke();

    /// <summary>
    /// Reads the offers of albums that still hold: the album is there, its files are the ones the copy was compared with, no replacement runs or
    /// was made since, and the album does not reach «Достаточное качество» now.
    /// </summary>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The offers, the newest first.
    /// </returns>
    public async Task<IReadOnlyList<AlbumQualityOffer>> ListAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var goal = Goal;
        return await writer.Database.ReadAsync(c => Read(c, null, goal), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads every offer that still holds, of albums and of single tracks.
    /// </summary>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The offers, the newest first.
    /// </returns>
    public async Task<IReadOnlyList<QualityOffer>> ListAllAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var goal = Goal;
        return await writer.Database.ReadAsync<IReadOnlyList<QualityOffer>>(c => [.. Read(c, null, goal).Cast<QualityOffer>().Concat(ReadTracks(c, null, goal))
            .OrderByDescending(offer => offer.FoundAt)], token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the offer of one album.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The offer, or <see langword="null"/>.
    /// </returns>
    public async Task<AlbumQualityOffer?> FindAsync(long releaseId, CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var goal = Goal;
        return await writer.Database.ReadAsync(c => Read(c, releaseId, goal).SingleOrDefault(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// «Не предлагать»: the offer goes, and the album is offered only a copy that is better than this one.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// A task that completes when the answer is saved.
    /// </returns>
    public async Task RefuseAsync(long releaseId)
    {
        await writer.ExecuteAsync(c =>
        {
            c.Execute("""
                INSERT INTO album_quality_check (release_id, refused_codec, refused_kbps)
                SELECT release_id, codec, kbps FROM album_quality_offer WHERE release_id = @r
                ON CONFLICT (release_id) DO UPDATE SET refused_codec = excluded.refused_codec, refused_kbps = excluded.refused_kbps
                """, ("@r", releaseId));
            c.Execute("DELETE FROM album_quality_offer WHERE release_id = @r", ("@r", releaseId));
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// «Не предлагать» of an offer of either kind.
    /// </summary>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <returns>
    /// A task that completes when the answer is saved.
    /// </returns>
    public async Task RefuseAsync(QualityOffer offer)
    {
        // The answer is about the copy that was shown: an offer a later look replaced is not refused by it.
        var (table, key, id) = Key(offer);
        var refused = await writer.ExecuteAsync(c =>
        {
            if (c.Execute($"""
                INSERT INTO {(table == "album_quality_offer" ? "album_quality_check" : "track_quality_check")} ({key}, refused_codec, refused_kbps)
                SELECT {key}, codec, kbps FROM {table} WHERE {key} = @id AND found_at = @found
                ON CONFLICT ({key}) DO UPDATE SET refused_codec = excluded.refused_codec, refused_kbps = excluded.refused_kbps
                """, ("@id", id), ("@found", offer.FoundAt.ToUnixTimeMilliseconds())) == 0)
                return false;
            c.Execute($"DELETE FROM {table} WHERE {key} = @id AND found_at = @found", ("@id", id), ("@found", offer.FoundAt.ToUnixTimeMilliseconds()));
            return true;
        }).ConfigureAwait(false);
        if (refused)
            Changed?.Invoke();
    }

    private static (string Table, string Key, long Id) Key(QualityOffer offer) => offer switch
    {
        AlbumQualityOffer album => ("album_quality_offer", "release_id", album.ReleaseId),
        TrackQualityOffer track => ("track_quality_offer", "track_id", track.TrackId),
        _ => throw new ArgumentException("An unknown offer.", nameof(offer)),
    };

    /// <summary>
    /// Whether an offer is still the one that was shown, in the transaction that queues its copy: the same look (a later look or «Не предлагать»
    /// ends it), and the very files the copy was weighed against, also by their sizes and modification times.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="offer">
    /// The offer as it was shown.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the copy must not be queued for it.
    /// </returns>
    internal static bool Holds(SqliteConnection c, QualityOffer offer) => offer switch
    {
        AlbumQualityOffer album => c.Scalar<long>(
            $"""
            SELECT EXISTS (SELECT 1 FROM album_quality_offer o JOIN release r ON r.id = o.release_id
                WHERE o.release_id = @r AND o.found_at = @found AND o.versions = {Versions})
            """, ("@r", album.ReleaseId), ("@found", album.FoundAt.ToUnixTimeMilliseconds())) != 0,
        TrackQualityOffer track => c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM track_quality_offer o JOIN track_file tf ON tf.track_id = o.track_id AND tf.is_primary = 1
                JOIN file f ON f.id = tf.file_id
                WHERE o.track_id = @t AND o.found_at = @found AND f.id = o.file_id AND o.version = f.size || ':' || f.mtime)
            """, ("@t", track.TrackId), ("@found", track.FoundAt.ToUnixTimeMilliseconds())) != 0,
        _ => false,
    };

    /// <summary>
    /// Ties the download of a track's copy to its offer, in the transaction that creates the download: whether the copy came is told by this
    /// download only.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <param name="job">
    /// The download.
    /// </param>
    internal static void Tie(SqliteConnection c, TrackQualityOffer offer, long job) => c.Execute(
        "UPDATE track_quality_offer SET job_id = @job WHERE track_id = @t AND found_at = @found",
        ("@job", job), ("@t", offer.TrackId), ("@found", offer.FoundAt.ToUnixTimeMilliseconds()));

    /// <summary>
    /// Whether an offer is still the one that was shown: the same copy found at the same moment, for the same files.
    /// </summary>
    internal static bool Same(QualityOffer shown, QualityOffer? now) => now is not null && now.FoundAt == shown.FoundAt
        && now.Quality == shown.Quality && now.Source == shown.Source
        && (shown, now) switch
        {
            (AlbumQualityOffer a, AlbumQualityOffer b) => a.Files is null || a.Files == b.Files,
            (TrackQualityOffer a, TrackQualityOffer b) => a.FileId == 0 || a.FileId == b.FileId,
            _ => false,
        };

    /// <summary>
    /// Whether the library has an album or a single track the check would look at.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when one is there.
    /// </returns>
    public async Task<bool> HasAlbumsAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Scalar<long>($"SELECT EXISTS (SELECT 1 FROM release r WHERE {Checked})") != 0
            || c.Scalar<long>($"SELECT EXISTS (SELECT 1 FROM {SingleTracks})") != 0).ConfigureAwait(false);
    }

    /// <summary>
    /// The albums whose turn came: never asked about first, then the ones asked about longest ago. An album changed since its check, or checked
    /// under a lower «Достаточное качество», is due at once.
    /// </summary>
    internal Task<IReadOnlyList<DueAlbum>> DueAsync(DateTimeOffset checkedBefore, QualityGoal goal, CancellationToken token) =>
        writer.Database.ReadAsync<IReadOnlyList<DueAlbum>>(c => c.Query(
            $"""
            SELECT * FROM (
                SELECT r.id, {Files} AS files, q.refused_codec, q.refused_kbps, q.checked_at, q.files AS seen, coalesce(q.asked_at, q.checked_at, 0) AS turn,
                    coalesce(q.goal, 0) AS goal, {Versions} AS versions
                FROM release r LEFT JOIN album_quality_check q ON q.release_id = r.id
                WHERE {Checked} AND NOT EXISTS (SELECT 1 FROM album_replacement a WHERE {Replacing}))
            WHERE files IS NOT NULL AND (checked_at IS NULL OR checked_at <= @before OR seen IS NOT files OR goal < @goal)
            ORDER BY turn, id
            """,
            r => new DueAlbum(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : new QualityFacts(r.GetString(2), r.GetDoubleOrNull(3))
                { Evidence = QualityEvidence.Declared }) { Versions = r.GetStringOrNull(8) },
            ("@before", checkedBefore.ToUnixTimeMilliseconds()), ("@goal", (int)goal)), token);

    /// <summary>
    /// The number of albums the sources were asked about since a moment.
    /// </summary>
    internal Task<long> AskedSinceAsync(DateTimeOffset since, CancellationToken token) => writer.Database.ReadAsync(
        c => c.Scalar<long>("SELECT count(*) FROM album_quality_check WHERE asked_at > @since", ("@since", since.ToUnixTimeMilliseconds())), token);

    /// <summary>
    /// The sources did not answer: the album keeps its turn of the month, behind the others.
    /// </summary>
    internal Task SaveFailureAsync(long releaseId) => writer.ExecuteAsync(c => c.Execute("""
        INSERT INTO album_quality_check (release_id, asked_at) SELECT id, @now FROM release WHERE id = @r
        ON CONFLICT (release_id) DO UPDATE SET asked_at = excluded.asked_at
        """, ("@r", releaseId), ("@now", Now)));

    /// <summary>
    /// Keeps what a look found: the offer with the copy it found, or none.
    /// </summary>
    internal async Task SaveAsync(DueAlbum album, bool asked, QualityFacts current, CopyCandidate? better, QualityGoal goal = QualityGoal.Standard,
        StoredAlbumCopy? copy = null)
    {
        var changed = await writer.ExecuteAsync(c =>
        {
            // The album may have gone while the sources were asked.
            if (c.Execute("""
                INSERT INTO album_quality_check (release_id, asked_at, checked_at, files, goal) SELECT id, @asked, @now, @files, @goal FROM release WHERE id = @r
                ON CONFLICT (release_id) DO UPDATE SET asked_at = coalesce(excluded.asked_at, asked_at), checked_at = excluded.checked_at,
                    files = excluded.files, goal = excluded.goal
                """, ("@r", album.ReleaseId), ("@asked", asked ? Now : null), ("@now", Now), ("@files", album.Files), ("@goal", (int)goal)) == 0)
                return false;
            var gone = c.Execute("DELETE FROM album_quality_offer WHERE release_id = @r", ("@r", album.ReleaseId)) > 0;
            if (better is null)
                return gone;
            c.Execute("""
                INSERT INTO album_quality_offer (release_id, files, source, codec, kbps, quality, current_quality, coverage, copy_json, found_at, versions)
                VALUES (@r, @files, @source, @codec, @kbps, @quality, @current, @coverage, @copy, @now, @versions)
                """, ("@r", album.ReleaseId), ("@files", album.Files), ("@source", better.Source), ("@codec", better.Quality.Codec),
                ("@kbps", better.Quality.Kbps), ("@quality", better.Quality.Caption), ("@current", current.Caption), ("@coverage", better.Coverage),
                ("@copy", copy is null ? null : StoredCopies.Write(copy)), ("@now", Now), ("@versions", album.Versions));
            return true;
        }).ConfigureAwait(false);
        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// Reads the copy an offer of an album keeps, while the offer is the one that was shown.
    /// </summary>
    /// <param name="offer">
    /// The offer as it was shown.
    /// </param>
    /// <returns>
    /// Whether the offer still holds, and its copy: <see langword="null"/> for an offer of an earlier version, which keeps none.
    /// </returns>
    internal Task<(bool Holds, StoredAlbumCopy? Copy)> CopyOfAsync(AlbumQualityOffer offer) => writer.Database.ReadAsync(c =>
        Same(offer, Read(c, offer.ReleaseId, Goal).SingleOrDefault())
            ? (true, StoredCopies.ReadAlbum(c.Scalar<string?>("SELECT copy_json FROM album_quality_offer WHERE release_id = @r", ("@r", offer.ReleaseId))))
            : (false, null));

    /// <summary>
    /// Remembers that the copy an offer keeps could not be fetched, or that it could again.
    /// </summary>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <param name="unavailable">
    /// Whether the copy is out of reach now.
    /// </param>
    /// <returns>
    /// A task that completes when it is saved.
    /// </returns>
    internal async Task MarkAsync(QualityOffer offer, bool unavailable)
    {
        var (table, key, id) = Key(offer);
        var changed = await writer.ExecuteAsync(c => c.Execute(
            $"UPDATE {table} SET unavailable_at = @at WHERE {key} = @id AND found_at = @found AND (unavailable_at IS NULL) <> (@at IS NULL)",
            ("@at", unavailable ? Now : null), ("@id", id), ("@found", offer.FoundAt.ToUnixTimeMilliseconds())) > 0).ConfigureAwait(false);
        if (changed)
            Changed?.Invoke();
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static List<AlbumQualityOffer> Read(SqliteConnection c, long? releaseId, QualityGoal goal) => c.Query(
        $"""
        SELECT r.id, r.title, a.name, art.sha256, o.source, o.quality, o.current_quality, o.coverage, o.found_at, o.copy_json IS NOT NULL,
            o.unavailable_at IS NOT NULL OR EXISTS (SELECT 1 FROM album_replacement a WHERE {Lost}
                AND NOT EXISTS (SELECT 1 FROM album_replacement b WHERE b.release_id = r.id AND b.id > a.id)), o.files
        FROM album_quality_offer o JOIN release r ON r.id = o.release_id JOIN artist a ON a.id = r.album_artist_id LEFT JOIN artwork art ON art.id = r.artwork_id
        WHERE (@r IS NULL OR r.id = @r) AND r.hidden_at IS NULL AND o.files IS {Files}
            AND NOT EXISTS (SELECT 1 FROM album_replacement a WHERE ({Replacing}) OR ({Settled}))
        ORDER BY o.found_at DESC, r.id
        """,
        r => new AlbumQualityOffer(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetString(4), r.GetString(5), r.GetString(6),
            r.GetStringOrNull(7), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)))
        {
            HasCopy = r.GetBoolean(9), Unavailable = r.GetBoolean(10), Files = r.GetStringOrNull(11),
        },
        ("@r", releaseId))
        // An offer the owner no longer needs: every track of the album reaches «Достаточное качество» now.
        .Where(offer => AlbumBetterCopy.ReadAlbum(c, offer.ReleaseId) is { } album && AlbumQualityCheck.CanSoundBetter(album, goal))
        .ToList();
}
