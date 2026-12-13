using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// What the sound of a candidate says.
/// </summary>
/// <param name="Content">
/// How close it is to the taste.
/// </param>
/// <param name="Refused">
/// How close it is to what the owner refused.
/// </param>
/// <param name="Facet">
/// The facet it belongs to.
/// </param>
/// <param name="Like">
/// The loved track it sounds most like, if any does.
/// </param>
internal readonly record struct SoundScore(double Content, double Refused, int Facet, TrackCandidate? Like);

/// <summary>
/// The taste by the sound: the facets of this moment, the rated tracks and the refused ones. There is none until facets are found. A track that
/// was not analysed has no score here and is ranked by the rules of v1.
/// </summary>
internal sealed class SoundTaste
{
    private readonly SoundSpace _space;
    private readonly IReadOnlyList<TasteFacet> _facets;
    private readonly float[][] _centers;
    private readonly double[] _roots;
    private readonly int? _only;
    private readonly (TrackCandidate Track, float[] Vector, double Opinion, bool Loved)[] _rated;
    private readonly float[][] _refused;

    /// <summary>
    /// Gathers what the ranking compares the candidates with.
    /// </summary>
    /// <param name="space">
    /// The sounds.
    /// </param>
    /// <param name="facets">
    /// The facets.
    /// </param>
    /// <param name="shares">
    /// Their shares in this moment.
    /// </param>
    /// <param name="library">
    /// The tracks that can play: the rated ones are looked for among them.
    /// </param>
    /// <param name="profile">
    /// The affinities.
    /// </param>
    /// <param name="refused">
    /// The refused recordings, the latest first.
    /// </param>
    /// <param name="only">
    /// The one facet a mix is made of, or <see langword="null"/> for the whole taste.
    /// </param>
    internal SoundTaste(SoundSpace space, IReadOnlyList<TasteFacet> facets, IReadOnlyList<double> shares, IReadOnlyCollection<TrackCandidate> library, TasteProfile profile,
        IEnumerable<long> refused, int? only = null)
    {
        (_space, _facets, _only, Shares) = (space, facets, only, shares);
        _centers = facets.Select(f => f.Center).ToArray();
        _roots = shares.Select(Math.Sqrt).ToArray();
        _rated = library.Where(t => t.Sound is not null).DistinctBy(t => t.RecordingId)
            .Select(t => (Track: t, Own: profile.Evidence(t.RecordingId))).Where(t => t.Own.Weight > 0).Select(t => (t.Track, t.Own, profile.Track(t.Track.RecordingId, t.Track.ArtistIds).Value))
            .Select(t => (t.Track, t.Track.Sound!.Vector, 2 * t.Value - 1, t.Own.Reward > 0 && t.Value >= FacetTuning.LovedAffinity)).ToArray();
        _refused = refused.Where(space.Tracks.ContainsKey).Take(FacetTuning.MostRefused).Select(id => space.Tracks[id].Vector).ToArray();
    }

    /// <summary>
    /// The shares of the facets in this moment.
    /// </summary>
    internal IReadOnlyList<double> Shares { get; }

    /// <summary>
    /// How much the refused recordings count: a single one is no kind of sound yet.
    /// </summary>
    internal double RefusedTrust => Math.Min(1, _refused.Length / (double)FacetTuning.RefusedNeighbours);

    internal string LabelOf(int facet) => _facets[facet].Label;

    /// <summary>
    /// The facet a recording sounds like, or <see langword="null"/> when it was not analysed.
    /// </summary>
    internal int? FacetOf(long recordingId) =>
        _space.Tracks.TryGetValue(recordingId, out var sound) ? FacetClusters.Nearest(sound.Vector, _centers).Group : null;

    /// <summary>
    /// Scores the candidates, each by the same rules: its rated neighbours are the nearest of all, however far from the facets it stands.
    /// </summary>
    /// <param name="tracks">
    /// The candidates.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the calculation.
    /// </param>
    /// <returns>
    /// The scores, <see langword="null"/> for a track that was not analysed.
    /// </returns>
    internal SoundScore?[] Score(IReadOnlyList<TrackCandidate> tracks, CancellationToken cancellationToken)
    {
        // Thousands of candidates beside thousands of rated tracks: two cores, as for the basis of the vectors, and the rest stays for the music.
        var scores = new SoundScore?[tracks.Count];
        Parallel.For(0, scores.Length, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken }, i =>
        {
            if (tracks[i].Sound is { } sound)
            {
                var (facet, fit) = Fit(sound.Vector);
                var (opinion, like) = Neighbours(tracks[i], sound.Vector);
                scores[i] = new SoundScore(0.5 * fit + 0.5 * opinion, Refused(sound.Vector), facet, like);
            }
        });

        return scores;
    }

    // The facet it belongs to, and how close it is to the taste of the moment: to a heavy facet rather than to a light one.
    private (int Facet, double Fit) Fit(float[] vector)
    {
        if (_only is { } only)
        {
            return (only, SoundMath.Dot(vector, _centers[only]));
        }

        var (facet, nearest, fit) = (0, double.NegativeInfinity, double.NegativeInfinity);
        for (var i = 0; i < _centers.Length; i++)
        {
            var cosine = SoundMath.Dot(vector, _centers[i]);
            (facet, nearest) = cosine > nearest ? (i, cosine) : (facet, nearest);
            fit = Math.Max(fit, _roots[i] * cosine);
        }

        return (facet, fit);
    }

    // The mean opinion about the rated tracks nearest to it, the nearer the more, and the loved track that is nearest of all.
    private (double Opinion, TrackCandidate? Like) Neighbours(TrackCandidate track, float[] vector)
    {
        Span<(double Cosine, double Opinion)> near = stackalloc (double, double)[FacetTuning.Neighbours];
        var count = 0;
        TrackCandidate? like = null;
        var closest = FacetTuning.Alike;
        foreach (var rated in _rated)
        {
            if (rated.Track.RecordingId == track.RecordingId)
            {
                continue;
            }

            var cosine = SoundMath.Dot(vector, rated.Vector);
            if (rated.Loved && cosine >= closest)
            {
                (like, closest) = (rated.Track, cosine);
            }

            Insert(near, ref count, cosine, rated.Opinion);
        }

        var (sum, weight) = (0.0, 0.0);
        foreach (var (cosine, opinion) in near[..count])
        {
            sum += Math.Max(0, cosine) * opinion;
            weight += Math.Max(0, cosine);
        }

        return (weight > 0 ? sum / weight : 0, like);
    }

    private double Refused(float[] vector)
    {
        if (_refused.Length == 0)
        {
            return 0;
        }

        Span<(double Cosine, double Opinion)> near = stackalloc (double, double)[FacetTuning.RefusedNeighbours];
        var count = 0;
        foreach (var refused in _refused)
        {
            Insert(near, ref count, SoundMath.Dot(vector, refused), 0);
        }

        var sum = 0.0;
        foreach (var (cosine, _) in near[..count])
        {
            sum += cosine;
        }

        return sum / count;
    }

    // Keeps the highest ones, in descending order.
    private static void Insert(Span<(double Cosine, double Opinion)> near, ref int count, double cosine, double opinion)
    {
        if (count == near.Length && cosine <= near[^1].Cosine)
        {
            return;
        }

        var at = count < near.Length ? count++ : near.Length - 1;
        while (at > 0 && near[at - 1].Cosine < cosine)
        {
            near[at] = near[at - 1];
            at--;
        }

        near[at] = (cosine, opinion);
    }
}
