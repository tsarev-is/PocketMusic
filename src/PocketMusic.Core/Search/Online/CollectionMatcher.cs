using System.Collections.Concurrent;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Text;
using PocketMusic.Core.Presentation;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// A track of the tracklist of a network edition.
/// </summary>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="DurationMs">
/// The length, when the page tells it.
/// </param>
public sealed record EditionTrackKey(string Title, long? DurationMs);

/// <summary>
/// The tracklists of the network albums whose page was opened. An album is marked «есть» or «N из M» only against such a list: a
/// search result alone does not tell which edition it is.
/// </summary>
public sealed class AlbumTotals
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<EditionTrackKey>> _tracks = new(StringComparer.Ordinal);

    /// <summary>
    /// Remembers the tracklist of an edition.
    /// </summary>
    /// <param name="albumRef">
    /// The reference of the album (<c>Source:Id</c>).
    /// </param>
    /// <param name="tracks">
    /// The tracks in the order of the release.
    /// </param>
    public void Set(string albumRef, IReadOnlyList<EditionTrackKey> tracks) => _tracks[albumRef] = tracks;

    /// <summary>
    /// Gets the tracklist of an edition.
    /// </summary>
    /// <param name="albumRef">
    /// The reference of the album.
    /// </param>
    /// <returns>
    /// The tracks, or <see langword="null"/> when the edition is not known.
    /// </returns>
    public IReadOnlyList<EditionTrackKey>? Get(string albumRef) => _tracks.GetValueOrDefault(albumRef);
}

/// <summary>
/// Finds out what of the network results is already in the collection (<c>есть</c>): by the copy that was downloaded, by the MBID, and
/// otherwise by the normalized artist and title with the duration within 3 s.
/// </summary>
/// <param name="database">
/// The library.
/// </param>
/// <param name="totals">
/// The sizes of the albums seen.
/// </param>
public sealed class CollectionMatcher(LibraryDatabase database, AlbumTotals totals)
{
    /// <summary>
    /// The allowed difference of durations in milliseconds.
    /// </summary>
    public const long DurationToleranceMs = 3000;

    private sealed record LocalTrack(long Id, long? DurationMs, string? Mbid, string Artists);

    internal sealed record LocalArtist(string Name, string? Mbid)
    {
        internal PlaceholderArt Placeholder => ArtworkPlaceholders.ForArtist(Name, Mbid);
    }

    /// <summary>
    /// Checks a recording.
    /// </summary>
    /// <param name="copy">
    /// The recording.
    /// </param>
    /// <param name="token">
    /// Cancels the check.
    /// </param>
    /// <returns>
    /// «есть» with the track of the collection, or no mark.
    /// </returns>
    public async Task<OwnedMark> TrackAsync(NormalizedCopy copy, CancellationToken token = default)
    {
        var titleKey = NameNormalizer.Normalize(copy.Title);
        var translit = TranslitKey.Compute(titleKey);
        return await database.ReadAsync(c =>
        {
            if (DownloadJobStore.FindImportedTrack(c, copy.Ref) is { } downloaded)
                return new OwnedMark(OwnedState.Yes, downloaded);
            if (copy.Mbid is not null
                && c.Scalar<long?>("SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id WHERE r.mbid = @mbid AND t.state = 'active' LIMIT 1",
                    ("@mbid", copy.Mbid)) is { } known)
                return new OwnedMark(OwnedState.Yes, known);
            var candidates = c.Query(
                """
                SELECT t.id, COALESCE(f.duration_ms, r.duration_ms), r.mbid,
                    (SELECT group_concat(a.name, '|') FROM artist a WHERE a.id IN (SELECT artist_id FROM recording_artist WHERE recording_id = r.id
                        UNION SELECT credit_id FROM recording_artist WHERE recording_id = r.id))
                FROM track t
                JOIN recording r ON r.id = t.recording_id
                LEFT JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
                LEFT JOIN file f ON f.id = tf.file_id
                WHERE t.state = 'active' AND (t.title_norm = @title OR pm_translit(t.title_norm) = @translit)
                """,
                r => new LocalTrack(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? string.Empty : r.GetString(3)),
                ("@title", titleKey), ("@translit", translit));
            foreach (var local in candidates)
            {
                // Another recording of the MusicBrainz is another track, whatever the title says.
                if (copy.Mbid is not null && local.Mbid is not null && local.Mbid != copy.Mbid)
                    continue;
                // The title alone is not evidence: the artist and the length must both be known and agree.
                var names = local.Artists.Split('|', StringSplitOptions.RemoveEmptyEntries);
                if (copy.Artists.Count == 0 || names.Length == 0
                    || RecordingMatcher.ArtistSimilarity(copy.Artists, names) < RecordingClusterer.ArtistThreshold)
                    continue;
                if (copy.Raw.DurationMs is not { } wanted || local.DurationMs is not { } found || Math.Abs(wanted - found) > DurationToleranceMs)
                    continue;
                return new OwnedMark(OwnedState.Yes, local.Id);
            }

            return OwnedMark.None;
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks an album against the tracklist of its edition.
    /// </summary>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="token">
    /// Cancels the check.
    /// </param>
    /// <returns>
    /// «есть» when every track of the edition is in the collection, «N из M» when some are, no mark when none are or when the
    /// edition is not known (its page was not opened).
    /// </returns>
    public async Task<OwnedMark> AlbumAsync(RawResult album, CancellationToken token = default)
    {
        if (totals.Get(album.Ref) is not { Count: > 0 } edition)
            return OwnedMark.None;
        var titleKey = NameNormalizer.Normalize(album.Title);
        var translit = TranslitKey.Compute(titleKey);
        var locals = await database.ReadAsync(c => c.Query(
            """
            SELECT t.title_norm, COALESCE(f.duration_ms, r.duration_ms), a.name
            FROM track t
            JOIN release rel ON rel.id = t.release_id
            JOIN artist a ON a.id = rel.album_artist_id
            LEFT JOIN recording r ON r.id = t.recording_id
            LEFT JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
            LEFT JOIN file f ON f.id = tf.file_id
            WHERE t.state = 'active' AND rel.hidden_at IS NULL AND (rel.title_norm = @title OR pm_translit(rel.title_norm) = @translit)
            """,
            r => (Title: r.GetString(0), Duration: r.IsDBNull(1) ? (long?)null : r.GetInt64(1), Artist: r.GetString(2)),
            ("@title", titleKey), ("@translit", translit)), token).ConfigureAwait(false);
        var pool = locals
            .Where(l => album.Artists.Count == 0 || RecordingMatcher.ArtistSimilarity(album.Artists, [l.Artist]) >= RecordingClusterer.ArtistThreshold)
            .ToList();
        // Each track of the edition is matched once, and a track of the collection answers one track of the edition.
        var have = 0;
        foreach (var wanted in edition)
        {
            var key = NameNormalizer.Normalize(wanted.Title);
            var keyTranslit = TranslitKey.Compute(key);
            var at = pool.FindIndex(l => (l.Title == key || TranslitKey.Compute(l.Title) == keyTranslit)
                && (wanted.DurationMs is not { } w || l.Duration is not { } d || Math.Abs(w - d) <= DurationToleranceMs));
            if (at < 0)
                continue;
            pool.RemoveAt(at);
            have++;
        }

        if (have == 0)
            return OwnedMark.None;
        return have >= edition.Count ? new OwnedMark(OwnedState.Yes, null, have, edition.Count) : new OwnedMark(OwnedState.Partial, null, have, edition.Count);
    }

    /// <summary>
    /// Checks an artist.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="token">
    /// Cancels the check.
    /// </param>
    /// <returns>
    /// «в коллекции» when the collection has tracks of an artist with this name, otherwise no mark.
    /// </returns>
    public async Task<OwnedMark> ArtistAsync(RawResult artist, CancellationToken token = default)
        => (await FindArtistsAsync(artist.Title, token).ConfigureAwait(false)).Count == 0 ? OwnedMark.None : new(OwnedState.Yes);

    internal async Task<IReadOnlyList<LocalArtist>> FindArtistsAsync(string? name, CancellationToken token)
    {
        var key = NameNormalizer.Normalize(name);
        if (key.Length == 0)
            return [];
        var translit = TranslitKey.Compute(key);
        var found = await database.ReadAsync(c => c.Query(
            """
            SELECT a.name, a.mbid, min(n.rank) FROM (
                    SELECT id AS artist_id, 0 AS rank FROM artist WHERE name_norm = @name
                    UNION ALL SELECT artist_id, 1 FROM artist_spelling WHERE name_norm = @name
                    UNION ALL SELECT o.id, 2 FROM artist_alias al JOIN artist o ON o.mbid = al.mbid WHERE al.name_norm = @name
                    UNION ALL SELECT id, 3 FROM artist WHERE @translit <> '' AND pm_translit(name_norm) = @translit) n
                JOIN artist a ON a.id = n.artist_id
            WHERE EXISTS (SELECT 1 FROM recording_artist ra JOIN track t ON t.recording_id = ra.recording_id AND t.state = 'active'
                    WHERE ra.artist_id = a.id)
            GROUP BY a.id ORDER BY a.id
            """,
            r => (Artist: new LocalArtist(r.GetString(0), r.GetStringOrNull(1)), Rank: r.GetInt32(2)),
            ("@name", key), ("@translit", translit)), token).ConfigureAwait(false);
        // The name itself first, then another spelling or an alias, then the other alphabet. An alias of two artists names neither.
        var best = found.Select(row => row.Rank).DefaultIfEmpty().Min();
        var artists = found.Where(row => row.Rank == best).Select(row => row.Artist).ToList();
        return best == 2 && artists.Count > 1 ? [] : artists;
    }
}
