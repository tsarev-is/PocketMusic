using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// An album of the library «Дополнить альбом» completes: where its catalog entry is and what its tracks already are.
/// </summary>
/// <param name="ReleaseId">
/// The album.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artist">
/// The artist of the album.
/// </param>
/// <param name="ArtistId">
/// The artist in the library.
/// </param>
/// <param name="ArtistMbid">
/// The MusicBrainz ID of the artist, when known.
/// </param>
/// <param name="GroupMbid">
/// The MusicBrainz release group, when known.
/// </param>
/// <param name="ReleaseMbid">
/// The MusicBrainz release: the edition, when known.
/// </param>
/// <param name="Source">
/// The source most tracks of the album came from, or <see langword="null"/>.
/// </param>
/// <param name="Codec">
/// The codec most tracks of the album have, or <see langword="null"/>.
/// </param>
public sealed record AlbumCompletionTarget(long ReleaseId, string Title, string Artist, long ArtistId, string? ArtistMbid, string? GroupMbid,
    string? ReleaseMbid, string? Source, string? Codec)
{
    /// <summary>
    /// The copy of the album most tracks came from (<c>Soulseek:&lt;folder&gt;</c>, a playlist of YouTube Music), or <see langword="null"/>.
    /// </summary>
    public string? Copy { get; init; }

    /// <summary>
    /// The bitrate most tracks of the album have, or <see langword="null"/>.
    /// </summary>
    public int? BitrateKbps { get; init; }
}

/// <summary>
/// «Дополнить альбом»: the edition of the album, the copies of the missing tracks that follow the source and the format the album already
/// has, and the summary.
/// </summary>
public sealed class AlbumCompletion(LibraryDbWriter writer)
{
    /// <summary>
    /// Reads the album.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The album, or <see langword="null"/> when it is gone.
    /// </returns>
    public Task<AlbumCompletionTarget?> ReadAsync(long releaseId, CancellationToken token = default) => writer.Database.ReadAsync(c => c.Query(
        """
        SELECT r.title, a.name, a.id, a.mbid, g.mbid, r.mbid,
            (SELECT substr(p.source_id, 1, instr(p.source_id, ':') - 1) FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
                JOIN provenance p ON p.file_id = tf.file_id AND p.source = 'download' AND instr(p.source_id, ':') > 1
                WHERE t.release_id = r.id AND t.state = 'active' GROUP BY 1 ORDER BY count(*) DESC, 1 LIMIT 1),
            (SELECT f.codec FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
                WHERE t.release_id = r.id AND t.state = 'active' AND f.codec IS NOT NULL GROUP BY 1 ORDER BY count(*) DESC, 1 LIMIT 1),
            (SELECT f.bitrate FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
                WHERE t.release_id = r.id AND t.state = 'active' AND f.bitrate IS NOT NULL GROUP BY 1 ORDER BY count(*) DESC, 1 DESC LIMIT 1),
            (SELECT copy FROM (SELECT json_extract(a.discography_json, '$.candidates[' || coalesce(json_extract(a.discography_json, '$.candidateIndex'), 0)
                    || '].copy.source') || ':' || json_extract(a.discography_json, '$.candidates[' || coalesce(json_extract(a.discography_json,
                    '$.candidateIndex'), 0) || '].copy.id') AS copy
                FROM track t JOIN download_job j ON j.track_id = t.id AND j.state = 'imported' JOIN download_job a ON a.id = j.parent_id
                WHERE t.release_id = r.id AND t.state = 'active' AND a.discography_json IS NOT NULL)
                WHERE copy IS NOT NULL GROUP BY copy ORDER BY count(*) DESC, copy LIMIT 1)
        FROM release r JOIN artist a ON a.id = r.album_artist_id LEFT JOIN release_group g ON g.id = r.release_group_id
        WHERE r.id = @r
        """,
        r => new AlbumCompletionTarget(releaseId, r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetStringOrNull(3), r.GetStringOrNull(4),
            r.GetStringOrNull(5), r.GetStringOrNull(6), r.GetStringOrNull(7))
        {
            BitrateKbps = r.GetInt32OrNull(8),
            Copy = r.GetStringOrNull(9),
        },
        ("@r", releaseId)).FirstOrDefault(), token);

    /// <summary>
    /// The entry of the catalog of the artist that is the album, by its title.
    /// </summary>
    /// <param name="releases">
    /// The catalog.
    /// </param>
    /// <param name="title">
    /// The title of the album.
    /// </param>
    /// <returns>
    /// The entry, or <see langword="null"/> when no title is close enough.
    /// </returns>
    public static CatalogRelease? Match(IReadOnlyList<CatalogRelease> releases, string title) => releases
        .Select(release => (Release: release, Score: RecordingMatcher.TitleSimilarity(title, release.Title)))
        .Where(pair => pair.Score >= RecordingClusterer.TitleThreshold)
        .OrderByDescending(pair => pair.Score)
        .ThenBy(pair => pair.Release.IsMusicBrainz ? 0 : 1)
        .Select(pair => pair.Release)
        .FirstOrDefault();

    /// <summary>
    /// Orders the copies of the album: the source and the format of the tracks the album has first, so that the album stays of one kind.
    /// </summary>
    /// <param name="candidates">
    /// The copies in the order of the album sources.
    /// </param>
    /// <param name="source">
    /// The source of the album's tracks.
    /// </param>
    /// <param name="codec">
    /// The codec of the album's tracks.
    /// </param>
    /// <returns>
    /// The copies, the preferred first; the order inside each group stays.
    /// </returns>
    public static IReadOnlyList<AlbumCandidate> Prefer(IReadOnlyList<AlbumCandidate> candidates, string? source, string? codec) =>
        Prefer(candidates, new AlbumCompletionTarget(0, "", "", 0, null, null, null, source, codec));

    /// <summary>
    /// Orders the copies of the album: the very copy its tracks came from (the same Soulseek folder, the same playlist) first, then the
    /// copies of its source in its audio profile (MP3 320 before a peer's MP3 128), then its source, then its format.
    /// </summary>
    /// <param name="candidates">
    /// The copies in the order of the album sources.
    /// </param>
    /// <param name="album">
    /// The album: its copy, source, codec and bitrate.
    /// </param>
    /// <returns>
    /// The copies, the preferred first; the order inside each group stays.
    /// </returns>
    public static IReadOnlyList<AlbumCandidate> Prefer(IReadOnlyList<AlbumCandidate> candidates, AlbumCompletionTarget album) => candidates
        .Select((candidate, index) => (Candidate: candidate, Index: index))
        .OrderByDescending(pair => SameCopy(pair.Candidate, album))
        .ThenByDescending(pair => Same(pair.Candidate.Copy.Source, album.Source) && SameProfile(pair.Candidate, album))
        .ThenByDescending(pair => Same(pair.Candidate.Copy.Source, album.Source) && Same(AlbumSourcePolicy.FormatOf(pair.Candidate.Copy)?.Codec, album.Codec))
        .ThenByDescending(pair => Same(pair.Candidate.Copy.Source, album.Source))
        .ThenByDescending(pair => SameProfile(pair.Candidate, album))
        .ThenByDescending(pair => Same(AlbumSourcePolicy.FormatOf(pair.Candidate.Copy)?.Codec, album.Codec))
        .ThenBy(pair => pair.Index)
        .Select(pair => pair.Candidate)
        .ToList();

    /// <summary>
    /// The copy one missing track of the album is taken from: the first preferred copy that is of the album's kind (its very copy, or
    /// its source in its audio profile) and has the track. Otherwise the track is looked up alone.
    /// </summary>
    /// <param name="candidates">
    /// The copies of the album the sources found.
    /// </param>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="position">
    /// The position of the track in the edition.
    /// </param>
    /// <returns>
    /// The copy, or <see langword="null"/>.
    /// </returns>
    public static AlbumCandidate? TrackCopy(IReadOnlyList<AlbumCandidate> candidates, AlbumCompletionTarget album, int position) =>
        Prefer(candidates, album).FirstOrDefault(candidate => candidate.Matches.ContainsKey(position)
            && (SameCopy(candidate, album) || Same(candidate.Copy.Source, album.Source) && SameProfile(candidate, album)));

    private static bool SameCopy(AlbumCandidate candidate, AlbumCompletionTarget album) =>
        album.Copy is { } copy && string.Equals(candidate.Copy.Source + ":" + candidate.Copy.Id, copy, StringComparison.Ordinal);

    // The codec of the album, at its bitrate or better (a VBR file tells a little less than its nominal rate).
    private static bool SameProfile(AlbumCandidate candidate, AlbumCompletionTarget album) =>
        AlbumSourcePolicy.FormatOf(candidate.Copy) is { } format && Same(format.Codec, album.Codec)
        && (album.BitrateKbps is not { } wanted || format.BitrateKbps is { } rate && rate >= wanted * 0.9);

    private static bool Same(string? value, string? wanted) => wanted is not null && string.Equals(value, wanted, StringComparison.OrdinalIgnoreCase);
}
