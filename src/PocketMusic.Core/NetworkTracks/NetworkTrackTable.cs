using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// A track outside the collection.
/// </summary>
/// <param name="TrackId">
/// The negative number it has in queues and rankings.
/// </param>
/// <param name="Id">
/// The stable ID, <c>Source:Id</c>.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="DurationMs">
/// The length, 0 when unknown.
/// </param>
public sealed record NetworkTrack(long TrackId, string Id, string Artist, string Title, long DurationMs)
{
    /// <summary>
    /// The album, when the search gave one.
    /// </summary>
    public string? Album { get; init; }

    /// <summary>
    /// The track of the library it became after a download.
    /// </summary>
    public long? OwnedTrackId { get; init; }

    /// <summary>
    /// The owner answered «Никогда» about the track: it is neither shown in an edition nor played.
    /// </summary>
    public bool Refused { get; init; }

    /// <summary>
    /// The artist of the library, when the collection has the artist.
    /// </summary>
    public long? ArtistId { get; init; }

    /// <summary>
    /// The artist of MusicBrainz, when the graph knows it.
    /// </summary>
    public string? ArtistMbid { get; init; }

    /// <summary>
    /// The copy as the search found it.
    /// </summary>
    public RawResult? Copy { get; init; }
}

/// <summary>
/// A network track as an edition showed it when it came out.
/// </summary>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="DurationMs">
/// The length, 0 when unknown.
/// </param>
internal sealed record NetworkSnapshot(string Artist, string Title, long DurationMs);

/// <summary>
/// A track the pool takes.
/// </summary>
/// <param name="Copy">
/// The copy the search found.
/// </param>
/// <param name="Title">
/// The title without the noise of the source.
/// </param>
/// <param name="Artist">
/// The artist that was asked for.
/// </param>
/// <param name="Version">
/// The code of the version.
/// </param>
/// <param name="Styles">
/// The styles of the artist, as far as the collection tells them.
/// </param>
internal sealed record PoolTrack(RawResult Copy, string Title, string Artist, string Version, IReadOnlyList<string> Styles);

/// <summary>
/// The rows of <c>network_track</c> and <c>network_artist</c>, for the code that already holds a connection.
/// </summary>
internal static class NetworkTrackTable
{
    /// <summary>
    /// The number of the artist in rankings: the artist of the library, or a negative one. Needs <see cref="ArtistJoin"/>.
    /// </summary>
    internal const string ArtistNumber = "coalesce(la.id, -na.num)";

    /// <summary>
    /// Joins the artist of a row <c>n</c> of <c>network_track</c>.
    /// </summary>
    internal const string ArtistJoin = "JOIN network_artist na ON na.num = n.artist_num LEFT JOIN artist la ON la.id = na.artist_id AND la.kind = 'normal'";

    /// <summary>
    /// Whether «Никогда» stands against a row <c>n</c> or its artist. Needs <see cref="ArtistJoin"/>.
    /// </summary>
    internal const string Never = "(n.refused = 1 OR na.never_at IS NOT NULL OR EXISTS (SELECT 1 FROM feedback nf WHERE nf.target_type = 'artist' AND nf.kind = 'never' AND nf.target_id = la.id))";

    /// <summary>
    /// Whether a row <c>n</c> was answered with «Меньше такого», and the answer still holds.
    /// </summary>
    internal const string Disliked = $"-n.num IN (SELECT target FROM ({Recommendations.Control.Dislikes.Latest}))";

    /// <summary>
    /// The signal types that concern a track.
    /// </summary>
    internal const string TrackSignals = "('recording', 'network_track')";

    /// <summary>
    /// The signal types that concern an artist.
    /// </summary>
    internal const string ArtistSignals = "('artist', 'network_artist')";

    internal static string SignalType(Recommendations.Signals.FeedbackTargetType type, long id) => type switch
    {
        Recommendations.Signals.FeedbackTargetType.Artist => id < 0 ? "network_artist" : "artist",
        _ => id < 0 ? "network_track" : "recording",
    };

    internal static IReadOnlyList<NetworkTrack> Read(SqliteConnection connection, IEnumerable<long> trackIds)
    {
        var (list, parameters) = Sql.InList(trackIds.Where(NetworkTrackIds.IsNetwork).Select(id => -id).Distinct().ToArray());
        return connection.Query(
            $"""
            SELECT -n.num, n.id, n.artist, n.title, n.duration_ms, n.album, n.owned_track_id, la.id, na.mbid, n.copy_json, n.refused
            FROM network_track n {ArtistJoin} WHERE n.num IN {list}
            """, Map, parameters);
    }

    /// <summary>
    /// The schema version that holds the loudness of network tracks.
    /// </summary>
    internal const int LoudnessVersion = 57;

    /// <summary>
    /// The measured loudness of network tracks that have sound.
    /// </summary>
    /// <param name="connection">
    /// The library, at <see cref="LoudnessVersion"/> or later.
    /// </param>
    /// <param name="trackIds">
    /// Track numbers; those that are not network tracks are left out.
    /// </param>
    /// <returns>
    /// The integrated loudness (LUFS) and the true peak by the negative number.
    /// </returns>
    internal static Dictionary<long, (double Lufs, double? Peak)> ReadLoudness(SqliteConnection connection, IEnumerable<long> trackIds)
    {
        var (list, parameters) = Sql.InList(trackIds.Where(NetworkTrackIds.IsNetwork).Select(id => -id).Distinct().ToArray());
        return connection.Query($"SELECT -num, loudness_lufs, loudness_peak FROM network_track WHERE num IN {list} AND loudness_lufs IS NOT NULL",
                r => (Id: r.GetInt64(0), Lufs: r.GetDouble(1), Peak: r.GetDoubleOrNull(2)), parameters)
            .ToDictionary(row => row.Id, row => (row.Lufs, row.Peak));
    }

    /// <summary>
    /// Whether the loudness of a copy is still to be measured.
    /// </summary>
    /// <param name="connection">
    /// The library, at <see cref="LoudnessVersion"/> or later.
    /// </param>
    /// <param name="id">
    /// The copy, <c>Source:Id</c>.
    /// </param>
    /// <returns>
    /// <see langword="false"/> also when no network track has this copy.
    /// </returns>
    internal static bool NeedsLoudness(SqliteConnection connection, string id) =>
        connection.Scalar<long>("SELECT EXISTS (SELECT 1 FROM network_track WHERE id = @id AND loudness_at IS NULL AND owned_track_id IS NULL)", ("@id", id)) != 0;

    /// <summary>
    /// Keeps the measured loudness of a copy; a copy is measured once.
    /// </summary>
    /// <param name="connection">
    /// The library, at <see cref="LoudnessVersion"/> or later.
    /// </param>
    /// <param name="id">
    /// The copy, <c>Source:Id</c>.
    /// </param>
    /// <param name="lufs">
    /// The integrated loudness, <see langword="null"/> when the stream had no sound.
    /// </param>
    /// <param name="peak">
    /// The true peak, linear.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds, UTC.
    /// </param>
    /// <returns>
    /// The negative number of the track, or <see langword="null"/> when nothing was kept.
    /// </returns>
    internal static long? SaveLoudness(SqliteConnection connection, string id, double? lufs, double? peak, long now) =>
        connection.Query("""
            UPDATE network_track SET loudness_at = @now, loudness_lufs = @lufs, loudness_peak = @peak
            WHERE id = @id AND loudness_at IS NULL RETURNING -num
            """, r => (long?)r.GetInt64(0), ("@id", id), ("@now", now), ("@lufs", lufs), ("@peak", peak)).FirstOrDefault();

    internal static NetworkTrack? Find(SqliteConnection connection, string id) => connection.Query(
        $"""
        SELECT -n.num, n.id, n.artist, n.title, n.duration_ms, n.album, n.owned_track_id, la.id, na.mbid, n.copy_json, n.refused
        FROM network_track n {ArtistJoin} WHERE n.id = @id
        """, Map, ("@id", id)).FirstOrDefault();

    private static NetworkTrack Map(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4))
    {
        Album = r.GetStringOrNull(5), OwnedTrackId = r.GetInt64OrNull(6), ArtistId = r.GetInt64OrNull(7), ArtistMbid = r.GetStringOrNull(8),
        Copy = r.GetStringOrNull(9) is { } json ? ReadCopy(json) : null, Refused = r.GetBoolean(10),
    };

    /// <summary>
    /// The artists and the styles of network tracks, as <see cref="AffinityStore.ReadLinks"/> gives them for recordings.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="recordings">
    /// A subquery of recording numbers, or <see langword="null"/> for all.
    /// </param>
    /// <returns>
    /// The links by the negative number.
    /// </returns>
    internal static IEnumerable<KeyValuePair<long, RecordingLinks>> Links(SqliteConnection connection, string? recordings) => connection.Query(
        $"SELECT -n.num, {ArtistNumber}, n.styles_json FROM network_track n {ArtistJoin} WHERE n.owned_track_id IS NULL AND {(recordings is null ? "1" : $"-n.num IN ({recordings})")}",
        r => new KeyValuePair<long, RecordingLinks>(r.GetInt64(0), new RecordingLinks([(r.GetInt64(1), 1.0)], [], ReadStyles(r.GetString(2)))));

    internal static IReadOnlyList<string> ReadStyles(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, RecommendationJson.Default.StringArray) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The number of an artist outside the collection; a new one gets a row. The artist of the library is linked when there is one.
    /// </summary>
    internal static long ArtistNum(SqliteConnection connection, string name, string? mbid)
    {
        var key = TextNormalizer.Normalize(name);
        if (mbid is not null)
        {
            if (connection.Scalar<long?>("SELECT num FROM network_artist WHERE mbid = @mbid ORDER BY num LIMIT 1", ("@mbid", mbid)) is { } known)
            {
                return known;
            }

            // A namesake: the name belongs to an artist with another identifier, and what is said about one is not said about the other.
            if (connection.Scalar<long>("SELECT EXISTS (SELECT 1 FROM network_artist WHERE key = @key AND mbid IS NOT NULL)", ("@key", key)) != 0)
            {
                key += " " + mbid;
            }
        }

        connection.Execute(
            "INSERT INTO network_artist (key, name, mbid) VALUES (@key, @name, @mbid) ON CONFLICT (key) DO UPDATE SET mbid = coalesce(mbid, excluded.mbid)",
            ("@key", key), ("@name", name), ("@mbid", mbid));
        return connection.Scalar<long>("SELECT num FROM network_artist WHERE key = @key", ("@key", key));
    }

    /// <summary>
    /// Links the artists the collection has got since: their signals and candidates belong to the artist of the library. A name the owner joined
    /// with an artist is that artist, whatever identifier the network has for it.
    /// </summary>
    internal static void LinkArtists(SqliteConnection connection)
    {
        var known = connection.Query(
            """
            SELECT a.id, n.name, iif(n.joined, NULL, a.mbid) FROM artist a
            JOIN (SELECT id AS artist_id, name, 0 AS joined FROM artist UNION SELECT artist_id, name, joined_at IS NOT NULL FROM artist_name) n ON n.artist_id = a.id
            WHERE a.kind = 'normal' AND EXISTS (SELECT 1 FROM recording_artist ra JOIN v_track_visible t ON t.recording_id = ra.recording_id WHERE ra.artist_id = a.id) ORDER BY a.id
            """, r => (Id: r.GetInt64(0), Key: TextNormalizer.Normalize(r.GetString(1)), Mbid: r.GetStringOrNull(2)));
        var byName = known.ToLookup(a => a.Key, a => (a.Id, a.Mbid), StringComparer.Ordinal);
        var byMbid = known.Where(a => a.Mbid is not null).ToLookup(a => a.Mbid!, a => a.Id, StringComparer.Ordinal);
        foreach (var row in connection.Query("SELECT num, name, mbid, artist_id FROM network_artist",
            r => (Num: r.GetInt64(0), Key: TextNormalizer.Normalize(r.GetString(1)), Mbid: r.GetStringOrNull(2), Artist: r.GetInt64OrNull(3))))
        {
            var own = row.Mbid is { } mbid && byMbid[mbid].Any() ? byMbid[mbid].Select(id => (long?)id).First() : Only(byName[row.Key], row.Mbid, row.Artist);
            if (own != row.Artist)
            {
                LinkArtist(connection, row.Num, own);
            }
        }
    }

    /// <summary>
    /// The one artist of the library a name of the network may mean: a name alone does not choose between namesakes, and an artist with
    /// another identifier is another artist.
    /// </summary>
    /// <param name="artists">
    /// The artists with the name.
    /// </param>
    /// <param name="mbid">
    /// The identifier of the artist of the network.
    /// </param>
    /// <param name="linked">
    /// The artist it was taken for before; it stays while it fits.
    /// </param>
    /// <returns>
    /// The artist, or <see langword="null"/>.
    /// </returns>
    internal static long? Only(IEnumerable<(long Id, string? Mbid)> artists, string? mbid, long? linked)
    {
        var fitting = artists.Where(a => mbid is null || a.Mbid is null || a.Mbid == mbid).Select(a => a.Id).Distinct().ToList();
        return fitting.Count == 1 ? fitting[0] : linked is { } before && fitting.Contains(before) ? before : null;
    }

    internal static void LinkArtist(SqliteConnection connection, long num, long? artistId)
    {
        connection.Execute("UPDATE network_artist SET artist_id = @artist WHERE num = @num", ("@artist", artistId), ("@num", num));
        if (artistId is not { } own)
        {
            return;
        }

        connection.Execute("UPDATE taste_signal SET target_type = 'artist', target_id = @artist WHERE target_type = 'network_artist' AND target_id = -@num",
            ("@artist", own), ("@num", num));
        MoveFeedback(connection, "artist", -num, own);
        Recommendations.Recaps.RecapStore.MoveReferences(connection, "artist", -num, own);
        connection.Execute("INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1");
    }

    /// <summary>
    /// Moves a ♥ and a «Никогда» from a network track or artist to the library; what the library already has stays as it is.
    /// </summary>
    internal static void MoveFeedback(SqliteConnection connection, string type, long from, long to, long? contextTrackId = null)
    {
        connection.Execute(
            """
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
            SELECT target_type, @to, kind, created_at_utc, surface, coalesce(@context, context_track_id) FROM feedback WHERE target_type = @type AND target_id = @from
            ON CONFLICT (target_type, target_id, kind) DO NOTHING
            """, ("@type", type), ("@from", from), ("@to", to), ("@context", contextTrackId));
        connection.Execute("DELETE FROM feedback WHERE target_type = @type AND target_id = @from", ("@type", type), ("@from", from));
    }

    /// <summary>
    /// Takes a track into the pool, or brings a known one up to date; finding it again does not lengthen its stay. What was refused or downloaded
    /// does not come back.
    /// </summary>
    /// <returns>
    /// Whether the row is new in the pool.
    /// </returns>
    internal static bool Add(SqliteConnection connection, PoolTrack track, long artistNum, long now)
    {
        var known = connection.Query("SELECT pooled, refused, owned_track_id FROM network_track WHERE id = @id",
            r => ((bool Pooled, bool Refused, long? Owned)?)(r.GetBoolean(0), r.GetBoolean(1), r.GetInt64OrNull(2)), ("@id", track.Copy.Ref)).FirstOrDefault();
        if (known is { Refused: true } or { Owned: not null })
        {
            return false;
        }

        connection.Execute(
            """
            INSERT INTO network_track (id, artist_num, artist, title, album, duration_ms, version, styles_json, copy_json, found_at)
            VALUES (@id, @num, @artist, @title, @album, @duration, @version, @styles, @copy, @now)
            ON CONFLICT (id) DO UPDATE SET styles_json = excluded.styles_json, copy_json = excluded.copy_json, pooled = 1,
                found_at = CASE WHEN pooled = 1 THEN found_at ELSE excluded.found_at END
            """,
            ("@id", track.Copy.Ref), ("@num", artistNum), ("@artist", track.Artist), ("@title", track.Title), ("@album", track.Copy.Album),
            ("@duration", Math.Max(0, track.Copy.DurationMs ?? 0)), ("@version", track.Version),
            ("@styles", JsonSerializer.Serialize(track.Styles.ToArray(), RecommendationJson.Default.StringArray)),
            ("@copy", JsonSerializer.Serialize(track.Copy, RecommendationJson.Default.RawResult)), ("@now", now));
        return known?.Pooled != true;
    }

    /// <summary>
    /// Takes the candidates nobody was offered for four weeks out of the pool. A row that a listen, an edition, the queue or an answer names
    /// stays without being a candidate; the others are deleted.
    /// </summary>
    internal static void Expire(SqliteConnection connection, long before) => connection.Execute(
        """
        UPDATE network_track SET pooled = 0 WHERE pooled = 1 AND max(found_at, coalesce(last_offered_at, 0)) < @before;
        DELETE FROM network_track WHERE pooled = 0 AND refused = 0 AND liked_at IS NULL AND owned_track_id IS NULL AND max(found_at, coalesce(last_offered_at, 0)) < @before
            AND id NOT IN (SELECT network_track_id FROM play_event WHERE network_track_id IS NOT NULL)
            AND id NOT IN (SELECT network_track_id FROM generated_issue_item WHERE network_track_id IS NOT NULL)
            AND id NOT IN (SELECT network_track_id FROM queue_entry WHERE network_track_id IS NOT NULL)
            AND -num NOT IN (SELECT target_id FROM taste_signal WHERE target_type = 'network_track');
        """, ("@before", before));

    /// <summary>
    /// Writes down that the radio or an edition offered the tracks.
    /// </summary>
    internal static void Offered(SqliteConnection connection, IEnumerable<long> trackIds, long now)
    {
        foreach (var id in trackIds.Where(NetworkTrackIds.IsNetwork))
        {
            connection.Execute("UPDATE network_track SET last_offered_at = @now WHERE num = -@id", ("@now", now), ("@id", id));
        }
    }

    internal static NormalizedCopy CopyOf(NetworkTrack track)
    {
        var copy = track.Copy ?? Minimal(track);
        return ResultNormalizer.Normalize(copy) with { Title = track.Title, Artists = [track.Artist] };
    }

    // A row restored without the answer of the search still has everything a download needs: the source and the ID.
    private static RawResult Minimal(NetworkTrack track)
    {
        var split = track.Id.IndexOf(':', StringComparison.Ordinal);
        return new RawResult(RawKind.Track, track.Id[..split], track.Id[(split + 1)..], track.Title, [track.Artist], track.Album, track.DurationMs > 0 ? track.DurationMs : null, 1);
    }

    internal static RawResult? ReadCopy(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, RecommendationJson.Default.RawResult);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
