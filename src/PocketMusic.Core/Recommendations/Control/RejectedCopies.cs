using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Control;

/// <summary>
/// The other copies of a song the owner rejected: the same artist, title and version under another number of the network or as a file. The song
/// may have left the pool since, and its copies differ in length by the silence at their ends. A live take or a remix is another song.
/// </summary>
internal static class RejectedCopies
{
    /// <summary>
    /// Finds them among the candidates.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="candidates">
    /// The candidates.
    /// </param>
    /// <param name="rejected">
    /// The rejected recordings, the ones outside the collection by their negative numbers.
    /// </param>
    /// <param name="nameOf">
    /// The name of an artist by the number a candidate has it under.
    /// </param>
    /// <returns>
    /// The recordings of the copies. A copy the owner answered with a ♥ or «Больше такого» is none of them.
    /// </returns>
    internal static IReadOnlyList<long> Among(SqliteConnection connection, IReadOnlyList<TrackCandidate> candidates, IReadOnlySet<long> rejected, Func<long, string> nameOf)
    {
        if (rejected.Count == 0)
        {
            return [];
        }

        var numbers = "[" + string.Join(',', rejected) + "]";
        var songs = connection.Query(
            """
            SELECT a.name, c.title, c.version, coalesce(c.duration_ms, 0) FROM json_each(@numbers) n JOIN recording c ON c.id = n.value
            JOIN recording_artist ra ON ra.recording_id = c.id AND ra.role = 'primary' JOIN artist a ON a.id = ra.artist_id
            UNION ALL SELECT t.artist, t.title, t.version, t.duration_ms FROM json_each(@numbers) n JOIN network_track t ON t.num = -n.value
            """, r => (Key: Key(r.GetString(0), r.GetString(1), r.GetString(2)), Length: r.GetInt64(3)), ("@numbers", numbers))
            .Where(song => song.Key is not null).ToLookup(song => song.Key, song => song.Length);
        if (songs.Count == 0)
        {
            return [];
        }

        // Titles are compared first: they are normalised already, the names of the artists are not.
        var titles = songs.Select(song => song.Key!.Value.Title).ToHashSet(StringComparer.Ordinal);
        var kept = connection.Query(
            "SELECT DISTINCT coalesce(t.recording_id, s.context_track_id) FROM taste_signal s LEFT JOIN track t ON t.id = s.context_track_id WHERE s.kind = 'more_like' AND s.context_track_id IS NOT NULL",
            r => r.GetInt64(0)).ToHashSet();
        return [.. candidates.Where(track => !rejected.Contains(track.RecordingId) && !track.Liked && !kept.Contains(track.RecordingId) && titles.Contains(TitleOf(track.DisplayTitle)) &&
            track.ArtistIds.Any(artist => songs[Key(nameOf(artist), track.DisplayTitle, track.Version)].Any(length => SameLength(length, track.DurationMs)))).Select(track => track.RecordingId)];
    }

    private static bool SameLength(long one, long other) => one <= 0 || other <= 0 || Math.Abs(one - other) <= Math.Max(one, other) * ResultNormalizer.DurationDifference;

    // The guest may stand in the title of one copy and in the credit of the other.
    private static string TitleOf(string title) => TextNormalizer.Normalize(CreditText.SplitGuests(title).Main);

    private static (string Artist, string Title, string Version)? Key(string artist, string title, string version) =>
        (TextNormalizer.Normalize(artist), TitleOf(title)) is ({ Length: > 0 } name, { Length: > 0 } song) ? (name, song, version is "original" or "remaster" ? "unknown" : version) : null;
}
