using System.Collections.Concurrent;
using System.Text.Json;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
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

    private sealed record LocalTrack(long Id, long? DurationMs, string? Mbid, string Title, string[] Artists);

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
        var marks = await TracksAsync([copy], token).ConfigureAwait(false);
        return marks.GetValueOrDefault(copy.Ref, OwnedMark.None);
    }

    // One snapshot for the portion that just arrived. Resolve stronger evidence first, before reading any title matches.
    internal Task<Dictionary<string, OwnedMark>> TracksAsync(IReadOnlyList<NormalizedCopy> copies, CancellationToken token) =>
        database.ReadAsync(c =>
        {
            var marks = new Dictionary<string, OwnedMark>(StringComparer.Ordinal);
            var downloads = DownloadJobStore.FindImportedTracks(c, copies.Select(copy => copy.Ref));
            foreach (var copy in copies)
                if (downloads.TryGetValue(copy.Ref, out var downloaded))
                    marks[copy.Ref] = new(OwnedState.Yes, downloaded);

            var mbids = copies.Where(copy => !marks.ContainsKey(copy.Ref)).Select(copy => copy.Mbid).OfType<string>().Distinct().ToList();
            if (mbids.Count > 0)
            {
                var known = c.Query("""
                    SELECT r.mbid,min(t.id) FROM recording r JOIN track t ON t.recording_id=r.id
                    WHERE r.mbid IN (SELECT value FROM json_each(@ids)) AND t.state='active' GROUP BY r.mbid
                    """, r => (Mbid: r.GetString(0), Track: r.GetInt64(1)), ("@ids", Keys(mbids))).ToDictionary(row => row.Mbid, row => row.Track);
                foreach (var copy in copies)
                    if (copy.Mbid is { } mbid && known.TryGetValue(mbid, out var id))
                        marks.TryAdd(copy.Ref, new(OwnedState.Yes, id));
            }

            var wanted = copies.Where(copy => !marks.ContainsKey(copy.Ref) && copy.Artists.Count > 0 && copy.Raw.DurationMs.HasValue)
                .ToLookup(copy => NameNormalizer.Normalize(copy.Title));
            if (wanted.Count == 0)
                return marks;
            // One pass over the titles for the whole portion. Equal titles have equal transliterations.
            var candidates = c.Query("""
                SELECT t.id,COALESCE(f.duration_ms,r.duration_ms),r.mbid,t.title_norm,
                    (SELECT group_concat(a.name, '|' ORDER BY ra.position) FROM recording_artist ra JOIN artist a ON a.id=ra.artist_id
                        WHERE ra.recording_id=r.id)
                FROM track t
                JOIN recording r ON r.id=t.recording_id
                LEFT JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1
                LEFT JOIN file f ON f.id=tf.file_id
                WHERE t.state='active' AND pm_translit(t.title_norm) IN (SELECT value FROM json_each(@translit))
                ORDER BY t.id
                """, r => new LocalTrack(r.GetInt64(0), r.GetInt64OrNull(1), r.GetStringOrNull(2), r.GetString(3),
                    r.GetStringOrNull(4)?.Split('|', StringSplitOptions.RemoveEmptyEntries) ?? []),
                ("@translit", Keys(wanted.Select(g => TranslitKey.Compute(g.Key)).Distinct().ToList())));
            var byTitle = candidates.ToLookup(t => TranslitKey.Compute(t.Title));
            foreach (var group in wanted)
            {
                token.ThrowIfCancellationRequested();
                var locals = byTitle[TranslitKey.Compute(group.Key)];
                foreach (var copy in group)
                {
                    foreach (var local in locals)
                    {
                        if (copy.Mbid is not null && local.Mbid is not null && local.Mbid != copy.Mbid)
                            continue;
                        if (local.DurationMs is not { } found || Math.Abs(copy.Raw.DurationMs!.Value - found) > DurationToleranceMs)
                            continue;
                        if (copy.Version != RecordingMatcher.VersionOf(local.Title))
                            continue;
                        if (RecordingMatcher.ArtistSimilarity(copy.Artists, local.Artists) < RecordingClusterer.ArtistThreshold)
                            continue;
                        marks[copy.Ref] = new(OwnedState.Yes, local.Id);
                        break;
                    }
                }
            }
            return marks;
        }, token);

    private static string Keys(IReadOnlyList<string> values) =>
        JsonSerializer.Serialize(values, DiscographyJson.Default.IReadOnlyListString);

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
