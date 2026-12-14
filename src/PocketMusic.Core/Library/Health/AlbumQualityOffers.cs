using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Library.Health;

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
    string? Coverage, DateTimeOffset FoundAt);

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
internal sealed record DueAlbum(long ReleaseId, string Files, QualityFacts? Refused);

/// <summary>
/// The better copies of albums the check found, what the owner answered, and when each album was looked at.
/// </summary>
public sealed class AlbumQualityOffers(LibraryDbWriter writer, TimeProvider time)
{
    // The tracks of the album «r» with their files: a replaced, an added or a deleted track makes another text, a hidden one does not.
    private const string Files = """
        (SELECT group_concat(x.track_id || ':' || x.file_id) FROM (
            SELECT tf.track_id, tf.file_id FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
            WHERE t.release_id = r.id AND t.state = 'active' ORDER BY tf.track_id) x)
        """;

    // A visible album the app downloaded at least one track of. A single track is no album: it has its own «Найти копию лучше».
    private const string Downloaded = """
        r.hidden_at IS NULL
            AND (SELECT count(*) FROM track t WHERE t.release_id = r.id AND t.state = 'active') > 1
            AND EXISTS (SELECT 1 FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
                JOIN provenance p ON p.file_id = tf.file_id AND p.source = 'download'
                WHERE t.release_id = r.id AND t.state = 'active' AND t.hidden_at IS NULL)
        """;

    private const string Replacing = "a.release_id = r.id AND a.state IN ('downloading', 'submitted', 'waiting')";

    // The answer of a replacement started since the offer: done (also when «Вернуть прежний» brought the files back), or not the same recordings.
    private const string Settled = "a.release_id = r.id AND a.state IN ('replaced', 'rejected') AND a.created_at >= o.found_at";

    /// <summary>
    /// Raised when an offer came or went; on any thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Reads the offers that still hold: the album is there, its files are the ones the copy was compared with, and no replacement runs or was
    /// made since.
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
        return await writer.Database.ReadAsync(c => Read(c, null), token).ConfigureAwait(false);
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
        return await writer.Database.ReadAsync(c => Read(c, releaseId).SingleOrDefault(), token).ConfigureAwait(false);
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
    /// Whether the library has an album the check would look at.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a downloaded album is there.
    /// </returns>
    public async Task<bool> HasAlbumsAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Scalar<long>($"SELECT EXISTS (SELECT 1 FROM release r WHERE {Downloaded})") != 0).ConfigureAwait(false);
    }

    /// <summary>
    /// The albums whose turn came: never asked about first, then the ones asked about longest ago. An album changed since its check is due at once.
    /// </summary>
    internal Task<IReadOnlyList<DueAlbum>> DueAsync(DateTimeOffset checkedBefore, CancellationToken token) => writer.Database.ReadAsync<IReadOnlyList<DueAlbum>>(
        c => c.Query(
            $"""
            SELECT * FROM (
                SELECT r.id, {Files} AS files, q.refused_codec, q.refused_kbps, q.checked_at, q.files AS seen, coalesce(q.asked_at, q.checked_at, 0) AS turn
                FROM release r LEFT JOIN album_quality_check q ON q.release_id = r.id
                WHERE {Downloaded} AND NOT EXISTS (SELECT 1 FROM album_replacement a WHERE {Replacing}))
            WHERE files IS NOT NULL AND (checked_at IS NULL OR checked_at <= @before OR seen IS NOT files)
            ORDER BY turn, id
            """,
            r => new DueAlbum(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : new QualityFacts(r.GetString(2), r.GetDoubleOrNull(3))
                { Evidence = QualityEvidence.Declared }),
            ("@before", checkedBefore.ToUnixTimeMilliseconds())), token);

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
    /// Keeps what a look found: the offer, or none.
    /// </summary>
    internal async Task SaveAsync(DueAlbum album, bool asked, QualityFacts current, CopyCandidate? better)
    {
        var changed = await writer.ExecuteAsync(c =>
        {
            // The album may have gone while the sources were asked.
            if (c.Execute("""
                INSERT INTO album_quality_check (release_id, asked_at, checked_at, files) SELECT id, @asked, @now, @files FROM release WHERE id = @r
                ON CONFLICT (release_id) DO UPDATE SET asked_at = coalesce(excluded.asked_at, asked_at), checked_at = excluded.checked_at, files = excluded.files
                """, ("@r", album.ReleaseId), ("@asked", asked ? Now : null), ("@now", Now), ("@files", album.Files)) == 0)
                return false;
            var gone = c.Execute("DELETE FROM album_quality_offer WHERE release_id = @r", ("@r", album.ReleaseId)) > 0;
            if (better is null)
                return gone;
            c.Execute("""
                INSERT INTO album_quality_offer (release_id, files, source, codec, kbps, quality, current_quality, coverage, found_at)
                VALUES (@r, @files, @source, @codec, @kbps, @quality, @current, @coverage, @now)
                """, ("@r", album.ReleaseId), ("@files", album.Files), ("@source", better.Source), ("@codec", better.Quality.Codec),
                ("@kbps", better.Quality.Kbps), ("@quality", better.Quality.Caption), ("@current", current.Caption), ("@coverage", better.Coverage), ("@now", Now));
            return true;
        }).ConfigureAwait(false);
        if (changed)
            Changed?.Invoke();
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static List<AlbumQualityOffer> Read(SqliteConnection c, long? releaseId) => c.Query(
        $"""
        SELECT r.id, r.title, a.name, art.sha256, o.source, o.quality, o.current_quality, o.coverage, o.found_at
        FROM album_quality_offer o JOIN release r ON r.id = o.release_id JOIN artist a ON a.id = r.album_artist_id LEFT JOIN artwork art ON art.id = r.artwork_id
        WHERE (@r IS NULL OR r.id = @r) AND r.hidden_at IS NULL AND o.files IS {Files}
            AND NOT EXISTS (SELECT 1 FROM album_replacement a WHERE ({Replacing}) OR ({Settled}))
        ORDER BY o.found_at DESC, r.id
        """,
        r => new AlbumQualityOffer(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetString(4), r.GetString(5), r.GetString(6),
            r.GetStringOrNull(7), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8))), ("@r", releaseId));
}
