using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Recommendations.Control;

/// <summary>
/// The artists the owner excluded, of the library and outside of it, under every name they are known by. The app offers nothing they take part in,
/// and passes over their tracks in what it has offered already.
/// </summary>
internal sealed class ExcludedArtists
{
    /// <summary>
    /// The version of the schema that tells which spellings the owner joined.
    /// </summary>
    internal const int Version = 65;

    private readonly Dictionary<string, Exclusion> _nodes = new(StringComparer.Ordinal);

    // The names that decide alone: of an artist without an identifier, and the ones the owner joined. The others may belong to a namesake.
    private readonly Dictionary<string, Exclusion> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exclusion> _identified = new(StringComparer.Ordinal);

    // Artists with a comma or an ampersand in the name: their parts are nobody.
    private HashSet<string> _groups = [];

    /// <summary>
    /// Whether no artist is excluded.
    /// </summary>
    internal bool IsEmpty => _nodes.Count == 0;

    /// <summary>
    /// Reads them.
    /// </summary>
    /// <param name="connection">
    /// The library, at <see cref="Version"/> or later.
    /// </param>
    /// <returns>
    /// The artists.
    /// </returns>
    internal static ExcludedArtists Read(SqliteConnection connection)
    {
        var result = new ExcludedArtists();
        if (!Any(connection))
        {
            return result;
        }

        var library = connection.Query(
            $"SELECT a.id, a.name, a.mbid, f.created_at_utc, {ArtistIdentities.Of("a")} FROM feedback f JOIN artist a ON a.id = f.target_id WHERE f.target_type = 'artist' AND f.kind = 'never'",
            r => (Exclusion: new Exclusion(r.GetInt64(0), r.GetString(1), r.GetInt64(3)), Mbid: r.GetStringOrNull(2), Found: r.GetStringOrNull(4))).ToDictionary(a => a.Exclusion.Id);
        foreach (var (artist, mbid, found) in library.Values)
        {
            result.Add(artist, artist.Name, ArtistGraph.Node(artist.Id, found), mbid is null);
        }

        foreach (var (id, name, joined) in connection.Query(
            """
            SELECT n.artist_id, n.name, n.joined_at IS NOT NULL FROM artist_name n JOIN feedback f ON f.target_id = n.artist_id WHERE f.target_type = 'artist' AND f.kind = 'never'
            """, r => (r.GetInt64(0), r.GetString(1), r.GetBoolean(2))))
        {
            if (library.TryGetValue(id, out var artist))
            {
                result.Add(artist.Exclusion, name, null, joined || artist.Mbid is null);
            }
        }

        // An artist outside the collection that is linked to one of the library is that artist, with the identifier the network knows.
        foreach (var (id, name, mbid, at, own) in connection.Query(
            """
            SELECT -num, name, mbid, never_at, artist_id FROM network_artist
            WHERE never_at IS NOT NULL OR artist_id IN (SELECT target_id FROM feedback WHERE target_type = 'artist' AND kind = 'never')
            """, r => (r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetInt64OrNull(3), r.GetInt64OrNull(4))))
        {
            if (own is { } linked && library.TryGetValue(linked, out var artist))
            {
                result.Add(artist.Exclusion, name, ArtistGraph.Node(id, mbid), mbid is null);
            }
            else if (at is { } said)
            {
                result.Add(new Exclusion(id, name, said), name, ArtistGraph.Node(id, mbid), mbid is null);
            }
        }

        result._groups = connection.Query(
            """
            SELECT name FROM (SELECT name FROM graph_artist WHERE key LIKE 'mbid:%'
                UNION SELECT name FROM artist WHERE mbid IS NOT NULL AND id NOT IN (SELECT credit_id FROM credit_part))
            WHERE name LIKE '%,%' OR name LIKE '%&%' OR name LIKE '%;%' OR name LIKE '%/%' OR name LIKE '% and %' OR name LIKE '% и %' OR name LIKE '% x %'
            """, r => TextNormalizer.Normalize(r.GetString(0))).Where(result.Mentions).ToHashSet(StringComparer.Ordinal);
        return result;
    }

    private void Add(Exclusion artist, string name, string? node, bool alone)
    {
        if (node is not null)
        {
            _nodes.TryAdd(node, artist);
        }

        if (TextNormalizer.Normalize(name) is { Length: > 0 } key)
        {
            (alone ? _names : _identified).TryAdd(key, artist);
        }
    }

    /// <summary>
    /// The excluded artist a name of the network means. An identifier decides against a namesake, but not against a name the owner joined.
    /// </summary>
    /// <param name="mbid">
    /// The identifier, when it is known.
    /// </param>
    /// <param name="name">
    /// The name of one artist.
    /// </param>
    /// <returns>
    /// The artist, or <see langword="null"/>.
    /// </returns>
    internal Exclusion? Find(string? mbid, string name)
    {
        if (IsEmpty)
        {
            return null;
        }

        if (mbid is not null && _nodes.TryGetValue(ArtistGraph.Node(mbid), out var known))
        {
            return known;
        }

        var key = TextNormalizer.Normalize(name);
        return _names.TryGetValue(key, out var named) || mbid is null && _identified.TryGetValue(key, out named) ? named : null;
    }

    /// <summary>
    /// The excluded artists of a credit as it is written: «A, B feat. C».
    /// </summary>
    /// <param name="mbid">
    /// The identifier that came with the credit; it may be the one of its first artist.
    /// </param>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// The artists.
    /// </returns>
    internal IReadOnlyList<Exclusion> InCredit(string? mbid, string credit)
    {
        if (IsEmpty)
        {
            return [];
        }

        if (Find(mbid, credit) is { } whole)
        {
            return [whole];
        }

        if (!Mentions(TextNormalizer.Normalize(credit)))
        {
            return [];
        }

        var (main, guests) = CreditText.SplitGuests(credit);
        var names = guests.SelectMany(guest => CreditText.PossibleNames(guest).Prepend(guest));
        if (guests.Count > 0)
        {
            names = names.Prepend(main);
        }

        if (!_groups.Contains(TextNormalizer.Normalize(main)))
        {
            names = names.Concat(CreditText.PossibleNames(main));
        }

        return [.. names.Select(name => Find(null, name)).OfType<Exclusion>().Distinct()];
    }

    /// <summary>
    /// Whether an artist or a release outside the collection has an excluded artist.
    /// </summary>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is not to be offered.
    /// </returns>
    internal bool Has(ReleaseOffer offer) => Of(offer).Count > 0;

    /// <summary>
    /// The excluded artists of an artist or a release outside the collection.
    /// </summary>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <returns>
    /// The artists.
    /// </returns>
    internal IReadOnlyList<Exclusion> Of(ReleaseOffer offer) => OfTrack(offer.Artist, offer.ArtistMbid, offer.ArtistId, offer.Copy);

    /// <summary>
    /// The excluded artists a copy names beside the one it was asked for: a guest, or another artist of a joint track.
    /// </summary>
    /// <param name="copy">
    /// The copy as the search found it.
    /// </param>
    /// <param name="artist">
    /// The artist it was asked for, who is known better than by the name.
    /// </param>
    /// <returns>
    /// The artists.
    /// </returns>
    internal IReadOnlyList<Exclusion> OfCopy(RawResult copy, string artist)
    {
        if (IsEmpty || !Mentions(TextNormalizer.Normalize(string.Join(", ", copy.Artists.Append(copy.Title)))))
        {
            return [];
        }

        return [.. NamesOf(copy, artist).SelectMany(name => InCredit(null, name)).Distinct()];
    }

    /// <summary>
    /// The artists a copy names beside the one it was asked for.
    /// </summary>
    /// <param name="copy">
    /// The copy as the search found it.
    /// </param>
    /// <param name="artist">
    /// The artist it was asked for.
    /// </param>
    /// <returns>
    /// The names.
    /// </returns>
    internal static IReadOnlyList<string> NamesOf(RawResult copy, string artist)
    {
        var self = TextNormalizer.Normalize(artist);
        return [.. ResultNormalizer.Normalize(copy).Artists.Concat(CreditText.SplitGuests(copy.Title).Guests)
            .Where(name => TextNormalizer.Normalize(name) is { Length: > 0 } key && key != self).DistinctBy(TextNormalizer.Normalize, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The tracks of the excluded artists as a queue and an edition name them, also the ones they are only guests of.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The tracks with the time of the exclusion, Unix milliseconds; the ones outside the collection by their negative numbers.
    /// </returns>
    internal static Dictionary<long, long> Tracks(SqliteConnection connection)
    {
        var result = new Dictionary<long, long>();
        void Add(long track, long at) => result[track] = Math.Min(at, result.GetValueOrDefault(track, long.MaxValue));
        if (!Any(connection))
        {
            return result;
        }

        // What was said about a joint credit is about the tracks of that credit.
        foreach (var (track, at) in connection.Query(
            """
            WITH never AS (SELECT target_id AS artist, created_at_utc AS at FROM feedback WHERE target_type = 'artist' AND kind = 'never' AND target_id > 0)
            SELECT t.id, n.at FROM never n JOIN recording_artist ra ON ra.artist_id = n.artist JOIN track t ON t.recording_id = ra.recording_id
            UNION ALL SELECT t.id, n.at FROM never n JOIN recording_artist ra ON ra.credit_id = n.artist JOIN track t ON t.recording_id = ra.recording_id
            """, r => (r.GetInt64(0), r.GetInt64(1))))
        {
            Add(track, at);
        }

        // Most copies name the artist they were asked for and nobody else: they are not read, there may be thousands.
        var artists = Read(connection);
        foreach (var row in connection.Query(
            """
            SELECT -n.num, n.artist, na.mbid, CASE WHEN json_valid(n.copy_json) AND (json_array_length(n.copy_json, '$.Artists') > 1 OR json_extract(n.copy_json, '$.Artists[0]') IS NOT n.artist
                    OR json_extract(n.copy_json, '$.Title') LIKE '%f%t%' OR json_extract(n.copy_json, '$.Title') LIKE '% уч%') THEN n.copy_json END, n.owned_track_id, na.artist_id
            FROM network_track n JOIN network_artist na ON na.num = n.artist_num
            """,
            r => (Id: r.GetInt64(0), Artist: r.GetString(1), Mbid: r.GetStringOrNull(2), Copy: r.GetStringOrNull(3), Owned: r.GetInt64OrNull(4), Linked: r.GetInt64OrNull(5))))
        {
            // The number a downloaded track had outside the collection may still stand in a queue.
            if (row.Owned is { } owned)
            {
                if (result.TryGetValue(owned, out var at))
                {
                    Add(row.Id, at);
                }

                continue;
            }

            foreach (var artist in artists.OfTrack(row.Artist, row.Mbid, row.Linked, row.Copy is null ? null : NetworkTrackTable.ReadCopy(row.Copy)))
            {
                Add(row.Id, artist.At);
            }
        }

        return result;
    }

    /// <summary>
    /// The excluded artists of a track or a release outside the collection.
    /// </summary>
    /// <param name="artist">
    /// Its artist.
    /// </param>
    /// <param name="mbid">
    /// The identifier of the artist.
    /// </param>
    /// <param name="linked">
    /// The artist of the library it is linked to.
    /// </param>
    /// <param name="copy">
    /// The copy as the search found it.
    /// </param>
    /// <returns>
    /// The artists.
    /// </returns>
    internal IReadOnlyList<Exclusion> OfTrack(string artist, string? mbid, long? linked, RawResult? copy)
    {
        if (IsEmpty)
        {
            return [];
        }

        var own = linked is { } id ? _nodes.Values.Where(a => a.Id == id).Take(1) : [];
        return [.. own.Concat(InCredit(mbid, artist)).Concat(copy is null ? [] : OfCopy(copy, artist)).Distinct()];
    }

    /// <summary>
    /// The numbers of <see cref="Tracks"/> for a query, as a JSON array.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The array.
    /// </returns>
    internal static string TracksJson(SqliteConnection connection) =>
        JsonSerializer.Serialize(Tracks(connection).Keys.Where(NetworkTrackIds.IsNetwork).ToArray(), RecommendationJson.Default.Int64Array);

    private static bool Any(SqliteConnection connection) =>
        connection.Scalar<long>("SELECT EXISTS (SELECT 1 FROM feedback WHERE target_type = 'artist' AND kind = 'never') OR EXISTS (SELECT 1 FROM network_artist WHERE never_at IS NOT NULL)") != 0;

    // Splitting every credit is slow; most of them name no excluded artist at all.
    private bool Mentions(string text)
    {
        var padded = $" {text} ";
        return _names.Keys.Concat(_identified.Keys).Any(name => padded.Contains($" {name} ", StringComparison.Ordinal));
    }

    /// <summary>
    /// One excluded artist.
    /// </summary>
    /// <param name="Id">
    /// The target of the exclusion: an artist of the library, or a negative number.
    /// </param>
    /// <param name="Name">
    /// The name.
    /// </param>
    /// <param name="At">
    /// When it was said, Unix milliseconds.
    /// </param>
    internal sealed record Exclusion(long Id, string Name, long At)
    {
        internal NeverTarget Target => new(FeedbackTargetType.Artist, Id, Name);
    }
}
