using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.ListenBrainz;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Graph;

/// <summary>
/// The MusicBrainz IDs of the artists whose files name none, found in ListenBrainz or MusicBrainz by the artist and one of their tracks. They serve the graph alone: the artist of the
/// library stays without an ID, so a wrong guess joins no artists and gets into no tags. The name is the key: an artist renamed is looked for again.
/// </summary>
internal static partial class ArtistIdentities
{
    /// <summary>
    /// The name the answers are kept under in the cache of metadata answers. An empty one says that both services were asked and the artist stays unknown.
    /// </summary>
    internal const string Provider = "mb-artist";

    /// <summary>
    /// The name under which the cache keeps that ListenBrainz does not know an artist: the name is not sent there again for a month, and MusicBrainz is asked.
    /// </summary>
    internal const string MissProvider = "lb-artist";

    /// <summary>
    /// SQL of the ID of an artist: its own, or the one found.
    /// </summary>
    /// <param name="artist">
    /// The alias of the table <c>artist</c>.
    /// </param>
    /// <returns>
    /// The expression.
    /// </returns>
    internal static string Of(string artist) =>
        $"coalesce({artist}.mbid, (SELECT nullif(i.payload, '') FROM metadata_cache i WHERE i.provider = '{Provider}' AND i.key = {artist}.name_norm))";

    /// <summary>
    /// SQL of the condition that an artist has an ID, by which its rows are found through the indexes.
    /// </summary>
    /// <param name="artist">
    /// The alias of the table <c>artist</c>.
    /// </param>
    /// <param name="mbid">
    /// The ID: a parameter or a column.
    /// </param>
    /// <returns>
    /// The condition.
    /// </returns>
    internal static string Is(string artist, string mbid) =>
        $"({artist}.mbid = {mbid} OR {artist}.mbid IS NULL AND {artist}.name_norm IN (SELECT i.key FROM metadata_cache i WHERE i.provider = '{Provider}' AND i.payload = {mbid}))";

    /// <summary>
    /// The artists to ask about, the ones never asked first and then by the age of the answer, never by the taste. Those only MusicBrainz is left for stand
    /// last, so that its refusals keep no place from the others. Each goes with one track, always the same:
    /// its own before a joint one, the plain version before others. Namesakes and joint credits are left out, a name would not tell them apart.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="before">
    /// An answer without an ID is asked for again when it is older.
    /// </param>
    /// <param name="count">
    /// How many at most.
    /// </param>
    /// <returns>
    /// The artists.
    /// </returns>
    internal static List<UnknownArtist> Due(SqliteConnection connection, DateTimeOffset before, int count) => connection.Query(
        """
        SELECT name_norm, name, title, missed FROM (
            SELECT a.name_norm, a.name, coalesce(m.fetched_at, 0) AS asked, l.key IS NOT NULL AS missed, (
                SELECT c.title FROM recording_artist ra JOIN recording c ON c.id = ra.recording_id
                WHERE ra.artist_id = a.id AND trim(c.title) <> '' AND EXISTS (SELECT 1 FROM v_track_visible t WHERE t.recording_id = c.id)
                ORDER BY ra.role <> 'primary', (SELECT count(*) FROM recording_artist o WHERE o.recording_id = c.id), c.version NOT IN ('original', 'unknown'),
                    c.title LIKE '%(%' OR c.title LIKE '%[%', c.id
                LIMIT 1) AS title
            FROM artist a LEFT JOIN metadata_cache m ON m.provider = @provider AND m.key = a.name_norm
                LEFT JOIN metadata_cache l ON l.provider = @miss AND l.key = a.name_norm AND l.fetched_at >= @before
            WHERE a.mbid IS NULL AND a.kind = 'normal' AND a.name_norm <> '' AND (m.key IS NULL OR m.payload = '' AND m.fetched_at < @before)
                AND NOT EXISTS (SELECT 1 FROM artist n WHERE n.name_norm = a.name_norm AND n.id <> a.id) AND NOT EXISTS (SELECT 1 FROM credit_part p WHERE p.credit_id = a.id)
        ) WHERE title IS NOT NULL ORDER BY missed, asked, name_norm LIMIT @count
        """,
        r => new UnknownArtist(r.GetString(0), r.GetString(1), Song(r.GetString(2)), r.GetBoolean(3)), ("@provider", Provider), ("@miss", MissProvider), ("@before", before.ToUnixTimeMilliseconds()), ("@count", count));

    /// <summary>
    /// The song without what stands behind its title: «(feat. …)», «[… Remix]», « - Live». Guests and remixes are written in many ways, and the song tells
    /// enough of its artist.
    /// </summary>
    /// <param name="title">
    /// The title of a track.
    /// </param>
    /// <returns>
    /// The title of the song, or the same title when nothing would be left.
    /// </returns>
    internal static string Song(string title)
    {
        var song = title.Trim();
        for (var end = Addition().Match(song); end is { Success: true, Index: > 0 }; end = Addition().Match(song))
        {
            song = song[..end.Index];
        }

        return song;
    }

    [GeneratedRegex(@"\s*(\([^()]*\)|\[[^\[\]]*\]|\s[-–]\s[^-–]*\b(remix|mix|edit|live|version|remaster(ed)?|acoustic|instrumental|demo)\b[^-–]*)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Addition();

    /// <summary>
    /// The one artist the recordings found by the name and the track belong to.
    /// </summary>
    /// <param name="artist">
    /// Who was asked about.
    /// </param>
    /// <param name="found">
    /// The recordings.
    /// </param>
    /// <returns>
    /// The ID, or <see langword="null"/> when nobody is named exactly so, or several artists are who have a track of this name.
    /// </returns>
    internal static string? Choose(UnknownArtist artist, IEnumerable<MbRecording> found) =>
        Choose(artist, found.SelectMany(r => r.Credits, (r, c) => (r.Title, c.Name, c.ArtistId)));

    /// <summary>
    /// The same for an answer of ListenBrainz.
    /// </summary>
    /// <param name="artist">
    /// Who was asked about.
    /// </param>
    /// <param name="found">
    /// The recordings.
    /// </param>
    /// <returns>
    /// The ID, or <see langword="null"/>.
    /// </returns>
    internal static string? Choose(UnknownArtist artist, IEnumerable<LbRecording> found) => Choose(artist, found.Select(r => (r.Title, r.Artist, (string?)r.ArtistMbid)));

    private static string? Choose(UnknownArtist artist, IEnumerable<(string Title, string Name, string? Id)> found)
    {
        var (name, title) = (TextNormalizer.Normalize(artist.Name), TextNormalizer.Normalize(artist.Title));
        if (name.Length == 0 || title.Length == 0)
        {
            return null;
        }

        var ids = found.Where(r => r.Id is not null && TextNormalizer.Normalize(Song(r.Title)) == title && TextNormalizer.Normalize(r.Name) == name)
            .Select(r => r.Id!).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return ids.Length == 1 && Guid.TryParseExact(ids[0], "D", out var id) ? id.ToString("D") : null;
    }

    /// <summary>
    /// Keeps an answer. The connections the phone knows itself are found again with the ID.
    /// </summary>
    /// <param name="connection">
    /// The write connection.
    /// </param>
    /// <param name="artist">
    /// Who was asked about.
    /// </param>
    /// <param name="mbid">
    /// The ID, or <see langword="null"/>.
    /// </param>
    /// <param name="now">
    /// The time of the answer.
    /// </param>
    internal static void Store(SqliteConnection connection, UnknownArtist artist, string? mbid, DateTimeOffset now)
    {
        MetadataCache.Put(connection, Provider, artist.Key, mbid ?? string.Empty, null, now);
        if (mbid is not null)
        {
            connection.Execute("INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1");
        }
    }
}

/// <summary>
/// An artist of the library without a MusicBrainz ID.
/// </summary>
/// <param name="Key">
/// The normalised name the answer is kept under.
/// </param>
/// <param name="Name">
/// The name.
/// </param>
/// <param name="Title">
/// One song of the artist.
/// </param>
/// <param name="IsMissed">
/// Whether ListenBrainz said lately that it does not know the artist.
/// </param>
internal sealed record UnknownArtist(string Key, string Name, string Title, bool IsMissed = false);
