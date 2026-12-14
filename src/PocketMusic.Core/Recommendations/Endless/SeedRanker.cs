using Microsoft.Data.Sqlite;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Ranking;

namespace PocketMusic.Core.Recommendations.Endless;

/// <summary>
/// The tracks a radio, the smart shuffle or «Автопродолжение» looks for something similar to.
/// </summary>
/// <param name="TrackIds">
/// The tracks.
/// </param>
/// <param name="Artists">
/// The artists with their share in them.
/// </param>
/// <param name="Name">
/// What the reason names: the track, the artist, the list.
/// </param>
internal sealed record SeedTracks(IReadOnlySet<long> TrackIds, IReadOnlyDictionary<long, double> Artists, string? Name)
{
    /// <summary>
    /// The recordings of the tracks: another edition of one of them is the same music.
    /// </summary>
    internal IReadOnlySet<long> RecordingIds { get; private init; } = new HashSet<long>();

    internal static SeedTracks Read(SqliteConnection connection, RadioSeed seed)
    {
        var id = ("@id", (object?)seed.Id);
        var (tracks, name) = seed.Kind switch
        {
            RadioSeedKind.Track => ("SELECT id, recording_id FROM track WHERE id = @id",
                "SELECT coalesce(t.title_override, r.title) FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @id"),
            RadioSeedKind.Artist => ("SELECT t.id, t.recording_id FROM v_track_visible t JOIN recording_artist a ON a.recording_id = t.recording_id WHERE a.artist_id = @id AND a.role = 'primary'",
                "SELECT name FROM artist WHERE id = @id"),
            RadioSeedKind.Album => ("SELECT id, recording_id FROM v_track_visible WHERE release_id = @id", "SELECT title FROM release WHERE id = @id"),
            _ => ("SELECT t.id, t.recording_id FROM playlist_item i JOIN v_track_visible t ON t.id = i.track_id WHERE i.playlist_id = @id", "SELECT name FROM playlist WHERE id = @id"),
        };
        var rows = connection.Query(tracks, r => (Track: r.GetInt64(0), Recording: r.GetInt64(1)), id);
        var result = Of(connection, rows, connection.Scalar<string>(name, id));
        return seed.Kind == RadioSeedKind.Artist ? result with { Artists = new Dictionary<long, double> { [seed.Id] = 1 } } : result;
    }

    internal static SeedTracks Read(SqliteConnection connection, IReadOnlyCollection<long> trackIds, string? name)
    {
        var (list, parameters) = Sql.InList(trackIds.Distinct().ToArray());
        return Of(connection, connection.Query($"SELECT id, recording_id FROM track WHERE id IN {list}", r => (r.GetInt64(0), r.GetInt64(1)), parameters), name);
    }

    private static SeedTracks Of(SqliteConnection connection, IReadOnlyList<(long Track, long Recording)> rows, string? name)
    {
        var artists = new Dictionary<long, double>();
        foreach (var chunk in rows.Select(r => r.Recording).Distinct().Chunk(500))
        {
            var (list, parameters) = Sql.InList(chunk);
            foreach (var artist in connection.Query(
                $"SELECT a.artist_id FROM recording_artist a JOIN artist n ON n.id = a.artist_id WHERE a.role = 'primary' AND n.kind = 'normal' AND a.recording_id IN {list}", r => r.GetInt64(0), parameters))
            {
                artists[artist] = artists.GetValueOrDefault(artist) + 1;
            }
        }

        return new SeedTracks(rows.Select(r => r.Track).ToHashSet(), artists, name) { RecordingIds = rows.Select(r => r.Recording).ToHashSet() };
    }
}

/// <summary>
/// Ranks the collection by how close it is to a seed instead of the taste: the sound of the seed, the walk over
/// the graph of artists from it, the taste, the affinity, less what sounds like a refusal and the fatigue. A track that was not analysed, and
/// every track when the seed was not, is ranked by the graph, the styles of the seed and the affinity, as in v1. Only what is connected with the
/// seed or sounds like it takes part.
/// </summary>
internal static class SeedRanker
{
    private const double GraphWeight = 0.45;
    private const double StyleWeight = 0.25;
    private const double AffinityWeight = 0.15;
    private const double FatigueWeight = 0.30;
    private const double SoundWeight = 0.45;
    private const double GraphBesideSound = 0.15;
    private const double ContentWeight = 0.15;
    private const int ComparedSeeds = 50;

    // A walk reaches everything in the end. What gets less than this share of the closest neighbour is not similar any more.
    private const double ReachShare = 0.01;

    internal static List<RankedTrack> Rank(IReadOnlyList<TrackCandidate> pool, IReadOnlyCollection<TrackCandidate> library, SeedTracks seed, RankingContext context, CancellationToken cancellationToken,
        float[]? sound = null)
    {
        var seeds = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (artist, share) in seed.Artists)
        {
            if (context.Nodes.TryGetValue(artist, out var node))
            {
                seeds[node] = seeds.GetValueOrDefault(node) + share;
            }
        }

        var walk = context.Graph.Rank(seeds, cancellationToken);
        var reach = walk.Where(p => !seeds.ContainsKey(p.Key)).Select(p => p.Value).DefaultIfEmpty().Max() * ReachShare;
        var own = library.Where(t => seed.TrackIds.Contains(t.TrackId)).ToArray();
        var styles = own.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (double)g.Count() / own.Length, StringComparer.Ordinal);
        var related = pool.Select(t => (Track: t, Own: t.ArtistIds.Any(seed.Artists.ContainsKey),
                Graph: t.ArtistIds.Select(id => context.Nodes.TryGetValue(id, out var node) ? walk.GetValueOrDefault(node) : 0).DefaultIfEmpty().Max(),
                Style: t.Styles.Count == 0 ? 0 : t.Styles.Sum(s => styles.GetValueOrDefault(s)) / t.Styles.Count,
                Sound: sound is not null && t.Sound is { } own ? SoundMath.Dot(own.Vector, sound) : (double?)null))
            .Where(t => t.Own || t.Graph > reach || t.Style > 0 || t.Sound >= FacetTuning.Related).ToArray();
        var graph = Ranker.Percentiles(related.Select(t => t.Graph).ToArray());
        var style = Ranker.Percentiles(related.Select(t => t.Style).ToArray());
        var alike = SoundParts.Percentiles(related.Select(t => t.Sound).ToArray());
        var taste = sound is not null && context.Sound is { } known ? SoundParts.Of(related.Select(t => t.Track).ToArray(), known, cancellationToken) : null;

        // The tracks of the seed a reason can name.
        var named = own.Where(t => t.Sound is not null).Take(ComparedSeeds).ToArray();
        return related.Select((t, i) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = new ScoreParts(graph[i], style[i], context.Profile.Track(t.Track.RecordingId, t.Track.ArtistIds).Value, t.Track.IsNew ? 1 : 0, Math.Min(1, t.Track.Fatigue), 1,
                alike[i], taste?.Refused[i]);
            var score = (parts.Content is { } content
                    ? SoundWeight * content + GraphBesideSound * parts.Graph + ContentWeight * (taste?.Content[i] ?? 0.5)
                    : GraphWeight * parts.Graph + StyleWeight * parts.Style)
                + AffinityWeight * parts.Affinity - (taste?.Penalty(i) ?? 0) - FatigueWeight * parts.Fatigue;
            var bySound = t.Sound >= FacetTuning.Alike && SoundWeight * parts.Content > GraphBesideSound * parts.Graph;
            return new RankedTrack(t.Track, score, parts, bySound ? Alike(t.Track, named, seed, context) : Why(t.Track, t.Own, t.Graph > reach, seed, seeds, styles, context));
        }).OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId).ToList();
    }

    // The track of the seed it sounds most like; the seed as a whole when it is near only to its middle.
    private static Explanation Alike(TrackCandidate track, IReadOnlyList<TrackCandidate> own, SeedTracks seed, RankingContext context)
    {
        var node = track.ArtistIds.Count > 0 ? context.Nodes.GetValueOrDefault(track.ArtistIds[0]) : null;
        var artist = node is null ? null : context.Names.GetValueOrDefault(node);
        var (like, cosine) = own.Where(t => t.RecordingId != track.RecordingId).Select(t => (Track: t, Cosine: SoundMath.Dot(t.Sound!.Vector, track.Sound!.Vector)))
            .OrderByDescending(t => t.Cosine).ThenBy(t => t.Track.TrackId).FirstOrDefault();
        return like is not null && (cosine >= FacetTuning.Alike || seed.Name is null) ? Explainer.Alike(like, artist, context) : new Explanation(ExplanationKind.SoundsLike, seed.Name ?? artist, artist);
    }

    /// <summary>
    /// Whether the collection holds anything similar besides the music of the seed itself; another album of its artist is something.
    /// </summary>
    internal static bool HasOthers(IEnumerable<RankedTrack> ranked, SeedTracks seed) =>
        ranked.Any(r => !seed.TrackIds.Contains(r.Track.TrackId) && !seed.RecordingIds.Contains(r.Track.RecordingId));

    private static Explanation Why(TrackCandidate track, bool own, bool reached, SeedTracks seed, Dictionary<string, double> seeds, Dictionary<string, double> styles, RankingContext context)
    {
        var node = track.ArtistIds.Count > 0 ? context.Nodes.GetValueOrDefault(track.ArtistIds[0]) : null;
        var artist = node is null ? null : context.Names.GetValueOrDefault(node);
        if (!own && reached && node is not null && artist is not null &&
            context.Graph.Neighbours(node).Where(n => seeds.ContainsKey(n.Node) && context.Names.ContainsKey(n.Node)).OrderByDescending(n => n.Strength * seeds[n.Node]).FirstOrDefault() is { } from &&
            Explainer.Connection(from, node, context.Names[from.Node], artist) is { } reason)
        {
            return reason;
        }

        var shared = track.Styles.Where(styles.ContainsKey).OrderByDescending(s => styles[s]).ThenBy(s => s, StringComparer.Ordinal).FirstOrDefault();
        return new Explanation(ExplanationKind.SimilarTo, seed.Name ?? artist, artist, shared is null || own ? null : context.StyleNames.GetValueOrDefault(shared, shared));
    }
}
