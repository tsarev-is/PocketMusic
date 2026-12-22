using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Why a cover of an identified album is replaced.
/// </summary>
public enum TidyCoverReason
{
    /// <summary>
    /// Smaller than <see cref="TidyCovers.MinimumSide"/> on its short side.
    /// </summary>
    Small,

    /// <summary>
    /// A frame of a video, not a square.
    /// </summary>
    Video,

    /// <summary>
    /// The tracks of the album carry different covers.
    /// </summary>
    Mixed,
}

/// <summary>
/// Replaces a poor cover of an album whose edition is identified (a cover too small, a frame of a video, the tracks with different covers) with the
/// front cover of that edition from the Cover Art Archive. The cover of before stays in the files and the folder: «Вернуть как было» shows it again.
/// A cover the owner chose, or an album whose tags the owner edited, is never touched; a cover the app itself put is the work of the cover refresh.
/// </summary>
/// <param name="writer">
/// The library database writer.
/// </param>
/// <param name="archive">
/// The Cover Art Archive.
/// </param>
/// <param name="publisher">
/// Publishes the cover of an album.
/// </param>
/// <param name="services">
/// The switches of the external services.
/// </param>
/// <param name="events">
/// Library change events.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
/// <param name="signals">
/// Tells the report that its lists changed.
/// </param>
/// <param name="albums">
/// Writes the cover into the files of the album and takes it back; without it only the library changes.
/// </param>
public sealed class TidyCovers(LibraryDbWriter writer, CoverArtClient archive, AlbumCoverPublisher publisher, ExternalServices services, LibraryEvents events,
    TimeProvider time, ILogger<TidyCovers> logger, HealthSignals? signals = null, AlbumRegroups? albums = null)
{
    /// <summary>
    /// The short side below which a cover is too small.
    /// </summary>
    public const int MinimumSide = 500;

    // A cover is a square: the frame of a video (16:9, 4:3) is not.
    private const double SquareTolerance = 0.1;

    /// <summary>
    /// An album whose cover is to be replaced.
    /// </summary>
    /// <param name="ReleaseId">
    /// The album.
    /// </param>
    /// <param name="FileId">
    /// The first file of the album, by which the pass reaches it.
    /// </param>
    /// <param name="Reason">
    /// Why.
    /// </param>
    internal sealed record Candidate(long ReleaseId, long FileId, TidyCoverReason Reason);

    /// <summary>
    /// Reads the albums whose cover the pass has to look at.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <param name="releaseId">
    /// Only this album, or <see langword="null"/> for the whole library.
    /// </param>
    /// <returns>
    /// The albums.
    /// </returns>
    internal static List<Candidate> Candidates(SqliteConnection c, long? releaseId = null) => c.Query(
        $"""
        SELECT r.id, a.width, a.height,
            (SELECT count(DISTINCT f.artwork_id) FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
                WHERE t.release_id = r.id AND +t.state = 'active' AND f.publish_state = 'published' AND f.artwork_id IS NOT NULL),
            (SELECT min(tf.file_id) FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
                WHERE t.release_id = r.id AND +t.state = 'active' AND f.publish_state = 'published')
        FROM release r
        JOIN artwork a ON a.id = r.artwork_id
        LEFT JOIN cover_origin o ON o.release_id = r.id
        WHERE r.mbid IS NOT NULL AND r.hidden_at IS NULL {(releaseId is null ? string.Empty : "AND r.id = @r")}
          AND coalesce(o.app_managed, 0) = 0 AND coalesce(o.provider, '') <> 'owner'
          AND NOT EXISTS (SELECT 1 FROM tidy_cover x WHERE x.release_id = r.id)
          AND NOT EXISTS (SELECT 1 FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN owner_edit w ON w.file_id = tf.file_id WHERE t.release_id = r.id)
        ORDER BY r.id
        """,
        r => (Release: r.GetInt64(0), Width: r.GetInt32OrNull(1), Height: r.GetInt32OrNull(2), Covers: r.GetInt64(3), File: r.GetInt64OrNull(4)),
        ("@r", releaseId))
        .Select(row => (row.Release, row.File, Reason: ReasonOf(row.Width, row.Height, row.Covers)))
        .Where(row => row.File is not null && row.Reason is not null)
        .Select(row => new Candidate(row.Release, row.File!.Value, row.Reason!.Value))
        .ToList();

    /// <summary>
    /// Tells why a cover is poor.
    /// </summary>
    /// <param name="width">
    /// Its width.
    /// </param>
    /// <param name="height">
    /// Its height.
    /// </param>
    /// <param name="covers">
    /// How many different covers the tracks of the album carry.
    /// </param>
    /// <returns>
    /// The reason, or <see langword="null"/> for a good cover.
    /// </returns>
    internal static TidyCoverReason? ReasonOf(int? width, int? height, long covers)
    {
        if (covers > 1)
        {
            return TidyCoverReason.Mixed;
        }

        if (width is not { } w || height is not { } h || w <= 0 || h <= 0)
        {
            return null;
        }

        if (Math.Abs(w - h) > Math.Max(w, h) * SquareTolerance)
        {
            return TidyCoverReason.Video;
        }

        return Math.Min(w, h) < MinimumSide ? TidyCoverReason.Small : null;
    }

    /// <summary>
    /// Looks at the cover of one album and replaces it with the front cover of its edition when it is poor and the archive has a good one.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="intent">
    /// The purpose of the requests.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="mayGoOn">
    /// Whether the automatic work may still go on: asked before the files get the cover.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the cover was replaced.
    /// </returns>
    public async Task<bool> CheckAsync(long releaseId, OutboundIntent intent, CancellationToken token, Func<bool>? mayGoOn = null)
    {
        if (!services.IsEnabled(OutboundProvider.CoverArtArchive))
        {
            return false;
        }

        var (candidate, album) = await writer.Database.ReadAsync(c => (Candidates(c, releaseId).FirstOrDefault(), CoverAlbum.Read(c, releaseId)), token)
            .ConfigureAwait(false);
        if (candidate is null || album is not { Mbid: { } mbid, Sha256: { } sha, ArtworkId: { } previous })
        {
            return false;
        }

        CoverSource? front;
        try
        {
            front = await archive.FindFrontAsync(mbid, false, intent, token, accept: source => source.Image.Side >= MinimumSide
                && (candidate.Reason != TidyCoverReason.Small || source.Image.Side > album.Side)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException
            or OutboundWifiRequiredException or PlaybackDeferredException or IOException)
        {
            // The album keeps its turn for the next pass.
            logger.LogInformation($"The cover of album {releaseId} was not looked up ({exception.GetType().Name}).");
            return false;
        }

        if (front is null && await archive.IsFrontRefusedAsync(mbid, token).ConfigureAwait(false))
        {
            // The archive did not say whether it has a cover: the album keeps its turn, and is asked about when the pause is over.
            return false;
        }

        var replaced = false;
        long? change = null;

        // The cover, what puts the former one back and the change of the files are one record: a process that dies after it goes on from it.
        void Record(SqliteConnection c, bool fixedOne, AlbumChangePlan? plan)
        {
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            change = plan?.Save(c, now);
            c.Execute(
                """
                INSERT INTO tidy_cover (release_id, state, reason, artwork_id, previous_artwork_id, change_id, created_at, updated_at)
                VALUES (@r, @state, @reason, CASE WHEN @fixed THEN (SELECT artwork_id FROM release WHERE id = @r) END, @previous, @change, @now, @now)
                ON CONFLICT (release_id) DO UPDATE SET state = excluded.state, reason = excluded.reason, artwork_id = excluded.artwork_id,
                    previous_artwork_id = excluded.previous_artwork_id, change_id = excluded.change_id, updated_at = excluded.updated_at
                """,
                ("@r", releaseId), ("@state", fixedOne ? "fixed" : "checked"), ("@reason", Name(candidate.Reason)), ("@fixed", fixedOne),
                ("@previous", previous), ("@change", change), ("@now", now));
        }

        try
        {
            if (front is not null)
            {
                // Peers get the files, not the library: the new cover goes into them too.
                var plan = albums is null ? null : await albums.PlanCoverAsync(releaseId, front.Path, token).ConfigureAwait(false);
                if (mayGoOn?.Invoke() == false)
                {
                    return false;
                }

                replaced = await publisher.PublishManagedAsync(releaseId, front, sha, token, confirmedReplacement: true, record: c => Record(c, true, plan))
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation($"The cover of album {releaseId} was not replaced ({exception.GetType().Name}).");
            return false;
        }

        if (!replaced)
        {
            await writer.ExecuteAsync(c => Record(c, false, null), token).ConfigureAwait(false);
            return false;
        }

        logger.LogInformation($"The cover of album {releaseId} was replaced ({candidate.Reason}).");
        signals?.Raise();
        if (change is { } files)
        {
            await albums!.RunSavedAsync(files, mayGoOn, token).ConfigureAwait(false);
        }

        return replaced;
    }

    /// <summary>
    /// «Вернуть как было» of a replaced cover: the album shows the cover of its files or its folder again.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// What became of it.
    /// </returns>
    public async Task<TidyUndoResult> UndoAsync(long releaseId)
    {
        if (albums is not null && await albums.TakeCoverBackAsync(releaseId).ConfigureAwait(false) is not TidyUndoResult.Restored and var refused)
        {
            if (refused == TidyUndoResult.Changed)
            {
                await writer.ExecuteAsync(c => c.Execute("UPDATE tidy_cover SET state = 'accepted' WHERE release_id = @r AND state = 'fixed'", ("@r", releaseId)))
                    .ConfigureAwait(false);
            }

            signals?.Raise();
            return refused;
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var (result, tracks) = await writer.ExecuteAsync(c =>
        {
            var fixedCover = c.Scalar<long?>("SELECT artwork_id FROM tidy_cover WHERE release_id = @r AND state = 'fixed'", ("@r", releaseId));
            if (fixedCover is null)
            {
                return (TidyUndoResult.Failed, (IReadOnlyList<long>)[]);
            }

            if (c.Scalar<long>("SELECT count(*) FROM cover_origin WHERE release_id = @r AND app_managed = 1 AND artwork_id = @a", ("@r", releaseId),
                    ("@a", fixedCover)) == 0)
            {
                // Another cover took its place since: the owner chose one, or the files brought their own.
                c.Execute("UPDATE tidy_cover SET state = 'accepted', updated_at = @now WHERE release_id = @r", ("@now", now), ("@r", releaseId));
                return (TidyUndoResult.Changed, []);
            }

            c.Execute("DELETE FROM cover_origin WHERE release_id = @r AND app_managed = 1", ("@r", releaseId));
            LibraryIndexer.RecomputeReleaseArtwork(c, releaseId);
            c.Execute("UPDATE tidy_cover SET state = 'undone', updated_at = @now WHERE release_id = @r", ("@now", now), ("@r", releaseId));
            return (TidyUndoResult.Restored, c.Query("SELECT id FROM track WHERE release_id = @r AND state = 'active'", r => r.GetInt64(0), ("@r", releaseId)));
        }).ConfigureAwait(false);
        if (tracks.Count > 0)
        {
            events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
        }

        signals?.Raise();
        return result;
    }

    private static string Name(TidyCoverReason reason) => reason switch
    {
        TidyCoverReason.Small => "small",
        TidyCoverReason.Video => "video",
        _ => "mixed",
    };

    /// <summary>
    /// Reads the stored reason of a replaced cover.
    /// </summary>
    /// <param name="name">
    /// The stored text.
    /// </param>
    /// <returns>
    /// The reason.
    /// </returns>
    internal static TidyCoverReason Parse(string? name) => name switch
    {
        "small" => TidyCoverReason.Small,
        "video" => TidyCoverReason.Video,
        _ => TidyCoverReason.Mixed,
    };
}
