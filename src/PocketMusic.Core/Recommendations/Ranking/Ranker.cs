using System.Text.Json;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// The parts of a score before their weights, saved with every shown recommendation.
/// </summary>
/// <param name="Graph">
/// The percentile of the artist's rank in the graph.
/// </param>
/// <param name="Style">
/// The percentile of the styles.
/// </param>
/// <param name="Affinity">
/// The affinity of the track.
/// </param>
/// <param name="Novelty">
/// 1 for a new artist, 0.5 for an unheard track of a known one, 0 for a heard track.
/// </param>
/// <param name="Fatigue">
/// How recently and how often the track sounded, at most 1.
/// </param>
/// <param name="ContextFit">
/// Whether the artist is listened to at this time and output, at most 1.
/// </param>
/// <param name="Content">
/// The percentile of the closeness of the sound to the taste; in a radio to its seed. Absent for a track that was not analysed.
/// </param>
/// <param name="Refused">
/// The percentile of the closeness of the sound to what the owner refused. Absent without refusals.
/// </param>
/// <param name="Shown">
/// How recently and how often the mixes of the last days held the track, at most 1. Absent for one they did not hold, and outside the mixes.
/// </param>
public sealed record ScoreParts(double Graph, double Style, double Affinity, double Novelty, double Fatigue, double ContextFit, double? Content = null, double? Refused = null,
    double? Shown = null)
{
    /// <summary>
    /// Writes the parts for <c>exposure.components_json</c>.
    /// </summary>
    /// <returns>
    /// JSON.
    /// </returns>
    public string ToJson() => JsonSerializer.Serialize(this, RecommendationJson.Default.ScoreParts);
}

/// <summary>
/// A candidate with its score and the reason the owner sees.
/// </summary>
/// <param name="Track">
/// The candidate.
/// </param>
/// <param name="Score">
/// The score.
/// </param>
/// <param name="Parts">
/// What the score is made of.
/// </param>
/// <param name="Reason">
/// The main reason.
/// </param>
public sealed record RankedTrack(TrackCandidate Track, double Score, ScoreParts Parts, Explanation Reason)
{
    /// <summary>
    /// The facet of the taste it belongs to, or <see langword="null"/> when it was not analysed or there are none.
    /// </summary>
    internal int? Facet { get; init; }
}

/// <summary>
/// What the ranking knows besides the candidates.
/// </summary>
internal sealed class RankingContext
{
    internal required TasteProfile Profile { get; init; }

    internal ArtistGraph Graph { get; init; } = new([]);

    /// <summary>
    /// The node of every artist.
    /// </summary>
    internal IReadOnlyDictionary<long, string> Nodes { get; init; } = new Dictionary<long, string>();

    /// <summary>
    /// The names of artists by node.
    /// </summary>
    internal IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The names of styles by their key.
    /// </summary>
    internal IReadOnlyDictionary<string, string> StyleNames { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The loved artists of a style, the most loved first: the evidence beside the style.
    /// </summary>
    internal IReadOnlyDictionary<string, IReadOnlyList<(string Node, string Name)>> StyleArtists { get; init; } =
        new Dictionary<string, IReadOnlyList<(string Node, string Name)>>();

    /// <summary>
    /// Artists the owner has heard.
    /// </summary>
    internal IReadOnlySet<long> HeardArtists { get; init; } = new HashSet<long>();

    /// <summary>
    /// How well an artist fits the moment, 0 to 1; an absent artist fits.
    /// </summary>
    internal IReadOnlyDictionary<long, double> ContextFit { get; init; } = new Dictionary<long, double>();

    /// <summary>
    /// The slider: 0 for the familiar, 1 for the new.
    /// </summary>
    internal double Novelty { get; init; } = 0.3;

    /// <summary>
    /// How much the styles of the last days count against the long-term ones.
    /// </summary>
    internal double RecentShare { get; init; }

    /// <summary>
    /// The taste by the sound, or <see langword="null"/> when nothing was analysed.
    /// </summary>
    internal SoundTaste? Sound { get; init; }
}

/// <summary>
/// The ranking: the sound, the graph of artists, the styles, the affinity, the new or the familiar by the
/// slider, less what sounds like a refusal, the fatigue and what does not fit the moment. The weight of the sound of a track that was not
/// analysed goes to the graph and the styles, as in v1; without facets of the taste that is every track. The same data always give the
/// same order.
/// </summary>
internal static class Ranker
{
    internal const double GraphWeight = 0.30;
    internal const double StyleWeight = 0.30;
    internal const double AffinityWeight = 0.20;
    internal const double SliderWeight = 0.15;
    internal const double FatigueWeight = 0.30;
    internal const double ContextWeight = 0.10;
    internal const double ContentWeight = 0.35;
    internal const double GraphBesideSound = 0.15;
    internal const double StyleBesideSound = 0.10;
    internal const double RefusedWeight = 0.25;

    private const double MaxSeedWeight = 10;

    // Keep the ranking within each group. A heart can let a short track into the list without making it the opener. A track that opened a recent edition
    // gives the place to another one, or a mix with one loved track would begin with it every day: to a loved one first, otherwise to the best of the rest.
    internal static void ChooseOpener(List<RankedTrack> ranked, TasteProfile profile, bool cold = false, IReadOnlySet<long>? recent = null)
    {
        var first = ranked.Where(r => !r.Track.Network && !r.Track.Filler).MaxBy(r =>
        {
            var known = r.Track.Heard && r.Parts.Affinity >= 0.7;
            var rested = recent?.Contains(r.Track.RecordingId) != true;
            return (rested && (r.Track.Liked || known), rested, r.Track.Liked, known,
                cold ? r.Track.ArtistIds.Select(id => profile.Artist(id).Value).DefaultIfEmpty(0.5).Max() : 0);
        });
        if (first is not null && first != ranked[0])
        {
            ranked.Remove(first);
            ranked.Insert(0, first);
        }
    }

    internal static List<RankedTrack> Rank(IReadOnlyList<TrackCandidate> tracks, RankingContext context, CancellationToken cancellationToken = default)
    {
        var seeds = Seeds(context);
        var rank = context.Graph.Rank(seeds, cancellationToken);
        var graph = Percentiles(tracks.Select(t => t.ArtistIds.Select(id => context.Nodes.TryGetValue(id, out var node) ? rank.GetValueOrDefault(node) : 0)
            .DefaultIfEmpty().Max()).ToArray());
        var style = Percentiles(tracks.Select(t => StyleScore(t, context)).ToArray());
        var sound = context.Sound is { } taste ? SoundParts.Of(tracks, taste, cancellationToken) : null;
        var explainer = new Explainer(context, seeds, rank);
        var result = new List<RankedTrack>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = tracks[i];
            var affinity = context.Profile.Track(track.RecordingId, track.ArtistIds).Value;
            var novelty = track.Network ? 1 : track.Heard ? track.LittleKnown ? 0.5 : 0 : track.ArtistIds.Any(context.HeardArtists.Contains) ? 0.5 : 1;
            var fit = track.ArtistIds.Count == 0 ? 1 : track.ArtistIds.Max(id => context.ContextFit.GetValueOrDefault(id, 1));
            var parts = new ScoreParts(graph[i], style[i], affinity, novelty, Math.Min(1, track.Fatigue), fit, sound?.Content[i], sound?.Refused[i]);
            var score = (parts.Content is { } content ? ContentWeight * content + GraphBesideSound * parts.Graph + StyleBesideSound * parts.Style
                    : GraphWeight * parts.Graph + StyleWeight * parts.Style) + AffinityWeight * affinity
                + SliderWeight * context.Novelty * novelty + SliderWeight * (1 - context.Novelty) * (track.Heard ? affinity : 0)
                - (sound?.Penalty(i) ?? 0) - FatigueWeight * parts.Fatigue - ContextWeight * (1 - fit);
            result.Add(new RankedTrack(track, score, parts, explainer.Explain(track, parts, sound?.Scores[i])) { Facet = sound?.Scores[i]?.Facet });
        }

        return result.OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId).ToList();
    }

    /// <summary>
    /// Where the walk over the graph starts: the artists the owner likes, the more the surer.
    /// </summary>
    internal static Dictionary<string, double> Seeds(RankingContext context)
    {
        var seeds = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var artist in context.Profile.Artists)
        {
            var affinity = context.Profile.Artist(artist);
            var weight = Math.Max(affinity.Value - 0.5, 0) * Math.Min(affinity.Weight, MaxSeedWeight);
            if (weight > 0 && context.Nodes.TryGetValue(artist, out var node))
            {
                seeds[node] = seeds.GetValueOrDefault(node) + weight;
            }
        }

        return seeds;
    }

    /// <summary>
    /// The share of the other candidates that stand lower, ties in the middle; 0.5 for a single candidate.
    /// </summary>
    internal static double[] Percentiles(double[] values)
    {
        if (values.Length < 2)
        {
            return values.Select(_ => 0.5).ToArray();
        }

        var sorted = values.Order().ToArray();
        return values.Select(value =>
        {
            var below = Bound(sorted, value, upper: false);
            var equal = Bound(sorted, value, upper: true) - below - 1;
            return (below + equal / 2.0) / (values.Length - 1);
        }).ToArray();
    }

    private static int Bound(double[] sorted, double value, bool upper)
    {
        int low = 0, high = sorted.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (sorted[middle] < value || upper && sorted[middle] == value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static double StyleScore(TrackCandidate track, RankingContext context) => track.Styles.Count == 0 ? 0 : track.Styles.Average(style =>
        (1 - context.RecentShare) * (context.Profile.Style(style).Value - 0.5) + context.RecentShare * (context.Profile.RecentStyle(style).Value - 0.5));
}

/// <summary>
/// The sound of every candidate of a pool beside the others.
/// </summary>
/// <param name="Scores">
/// What the sound says, or <see langword="null"/> for a track that was not analysed.
/// </param>
/// <param name="Content">
/// The percentiles of the closeness to the taste among the analysed tracks.
/// </param>
/// <param name="Refused">
/// The percentiles of the closeness to the refusals among the analysed tracks.
/// </param>
/// <param name="RefusedTrust">
/// How much the refusals count, 0 without any.
/// </param>
internal sealed record SoundParts(SoundScore?[] Scores, double?[] Content, double?[] Refused, double RefusedTrust)
{
    internal static SoundParts Of(IReadOnlyList<TrackCandidate> tracks, SoundTaste taste, CancellationToken cancellationToken)
    {
        var scores = taste.Score(tracks, cancellationToken);
        return new SoundParts(scores, Percentiles(scores.Select(s => s?.Content).ToArray()),
            taste.RefusedTrust > 0 ? Percentiles(scores.Select(s => s?.Refused).ToArray()) : new double?[scores.Length], taste.RefusedTrust);
    }

    /// <summary>
    /// What sounding like a refusal takes from the score. Nobody knows it of a track that was not analysed: it loses the middle of what the
    /// others lose, so that it stands neither before nor behind them for that.
    /// </summary>
    internal double Penalty(int index) => Refused[index] is { } refused ? Ranker.RefusedWeight * RefusedTrust * refused : 0;

    /// <summary>
    /// The percentiles of the values that are there.
    /// </summary>
    internal static double?[] Percentiles(double?[] values)
    {
        var known = Ranker.Percentiles(values.OfType<double>().ToArray());
        var next = 0;
        return values.Select(value => value is null ? null : (double?)known[next++]).ToArray();
    }
}

/// <summary>
/// Chooses the main reason: the part that gave the most to the score and has evidence to show.
/// </summary>
internal sealed class Explainer
{
    private readonly RankingContext _context;
    private readonly IReadOnlyDictionary<string, double> _seeds;
    private readonly IReadOnlyDictionary<string, double> _rank;
    private readonly Dictionary<string, Explanation?> _neighbours = new(StringComparer.Ordinal);

    internal Explainer(RankingContext context, IReadOnlyDictionary<string, double> seeds, IReadOnlyDictionary<string, double> rank)
    {
        _context = context;
        _seeds = seeds;
        _rank = rank;
    }

    internal Explanation Explain(TrackCandidate track, ScoreParts parts, SoundScore? sound = null)
    {
        var (graphWeight, styleWeight) = parts.Content is null ? (Ranker.GraphWeight, Ranker.StyleWeight) : (Ranker.GraphBesideSound, Ranker.StyleBesideSound);
        var node = track.ArtistIds.Count > 0 ? _context.Nodes.GetValueOrDefault(track.ArtistIds[0]) : null;
        var artist = node is null ? null : _context.Names.GetValueOrDefault(node);
        var loved = node is not null && _seeds.ContainsKey(node);
        var reasons = new List<(double Share, Explanation Reason)>();
        if (track.Heard && parts.Affinity > 0.5 && _context.Profile.Track(track.RecordingId, track.ArtistIds).Weight > 0)
        {
            // The affinity starts at neutral: only what is above it is a reason.
            reasons.Add((Ranker.AffinityWeight * 2 * (parts.Affinity - 0.5) + Ranker.SliderWeight * (1 - _context.Novelty) * parts.Affinity,
                new Explanation(ExplanationKind.FavoriteTrack, Artist: artist)));
        }

        if (node is not null && artist is not null)
        {
            if (loved)
            {
                reasons.Add((graphWeight * parts.Graph, new Explanation(ExplanationKind.FavoriteArtist, artist, artist)));
            }
            else if (Neighbour(node, artist) is { } neighbour)
            {
                reasons.Add((graphWeight * parts.Graph, neighbour));
            }
        }

        var best = track.Styles.Select(s => (Style: s, _context.Profile.Style(s).Value)).Where(s => s.Value > 0.5)
            .OrderByDescending(s => s.Value).ThenBy(s => s.Style, StringComparer.Ordinal).FirstOrDefault();
        if (best.Style is not null && !loved && StyleArtist(best.Style, node) is { } like)
        {
            reasons.Add((styleWeight * parts.Style,
                new Explanation(ExplanationKind.SimilarTo, like, artist, _context.StyleNames.GetValueOrDefault(best.Style, best.Style))));
        }

        if (parts.Content is { } content && sound is { } heard && Sounds(heard, artist) is { } alike)
        {
            reasons.Add((Ranker.ContentWeight * content, alike));
        }

        if (parts.Novelty > 0)
        {
            reasons.Add((Ranker.SliderWeight * _context.Novelty * parts.Novelty, new Explanation(ExplanationKind.Exploring, Artist: artist)));
        }

        return reasons.Where(r => r.Share > 0).OrderByDescending(r => r.Share).ThenBy(r => r.Reason.Kind).Select(r => r.Reason).FirstOrDefault()
            ?? new Explanation(ExplanationKind.OwnCollection, Artist: artist);
    }

    // A track the owner knows says more than the name of a style.
    private Explanation? Sounds(SoundScore sound, string? artist) =>
        sound.Like is { } like ? Alike(like, artist, _context)
            : _context.Sound?.LabelOf(sound.Facet) is { Length: > 0 } label ? new Explanation(ExplanationKind.TasteFacet, label, artist) : null;

    internal static Explanation Alike(TrackCandidate like, string? artist, RankingContext context) => new(ExplanationKind.SoundsLike, like.DisplayTitle, artist,
        like.ArtistIds.Count > 0 && context.Nodes.TryGetValue(like.ArtistIds[0], out var node) ? context.Names.GetValueOrDefault(node) : null, like.TrackId);

    private string? StyleArtist(string style, string? self) =>
        (_context.StyleArtists.TryGetValue(style, out var artists) ? artists : []).FirstOrDefault(a => a.Node != self).Name;

    // The same for every track of an artist; asked once, because the neighbours are sorted each time.
    private Explanation? Neighbour(string node, string artist) =>
        _neighbours.TryGetValue(node, out var known) ? known : _neighbours[node] = FindNeighbour(node, artist);

    // The connection through which most of the walk came.
    private Explanation? FindNeighbour(string node, string artist)
    {
        var from = _context.Graph.Neighbours(node)
            .Where(n => _seeds.ContainsKey(n.Node) && _context.Names.ContainsKey(n.Node))
            .OrderByDescending(n => n.Strength * _rank.GetValueOrDefault(n.Node)).ThenBy(n => n.Node, StringComparer.Ordinal).FirstOrDefault();
        if (from is null)
        {
            return null;
        }

        return Connection(from, node, _context.Names[from.Node], artist);
    }

    /// <summary>
    /// The reason a connection of the graph gives.
    /// </summary>
    internal static Explanation Connection(ArtistNeighbour from, string node, string subject, string artist) =>
        from.Main.Kind switch
        {
            ArtistEdgeKind.Similar => new Explanation(ExplanationKind.ListenersAlsoPlay, subject, artist),
            ArtistEdgeKind.Member => new Explanation(from.Main.A == node ? ExplanationKind.MemberOf : ExplanationKind.GroupWith, subject, artist),
            ArtistEdgeKind.Collaboration => new Explanation(ExplanationKind.WorkedWith, subject, artist),
            ArtistEdgeKind.Producer => new Explanation(ExplanationKind.Producer, subject, artist),
            ArtistEdgeKind.Label => new Explanation(ExplanationKind.SameLabel, subject, artist, from.Main.Evidence),
            _ => new Explanation(ExplanationKind.OwnNeighbour, subject, artist),
        };
}
