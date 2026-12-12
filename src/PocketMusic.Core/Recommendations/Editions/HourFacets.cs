using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The kinds of sound the owner listens to, and how much each of them belongs to one time of one kind of day. The listens of every hour make the kinds;
/// the share of a kind at the asked hour is smoothed with its share of all listens, so that a few listens do not decide alone.
/// </summary>
internal sealed class HourFacets
{
    /// <summary>
    /// The fewest and the most kinds.
    /// </summary>
    internal const int Fewest = 4, Most = 24;

    // So many of the most played recordings make the kinds: the work does not grow with the history.
    private const int MostRecordings = 400;
    private const int Rounds = 20;

    // So many listens the usual share of a kind is worth.
    private const double Smoothing = 5;

    private readonly float[][] _centres;
    private readonly double[] _roots;

    private HourFacets(float[][] centres, double[] shares) => (_centres, _roots, Shares) = (centres, [.. shares.Select(Math.Sqrt)], shares);

    /// <summary>
    /// The share of every kind at this hour.
    /// </summary>
    internal IReadOnlyList<double> Shares { get; }

    /// <summary>
    /// Finds the kinds.
    /// </summary>
    /// <param name="listens">
    /// The recordings of the last weeks, with whether each listen belongs to the hour.
    /// </param>
    /// <param name="sound">
    /// How the recordings sound.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The kinds, or <see langword="null"/> when no listen of the hour has a description.
    /// </returns>
    internal static HourFacets? Find(IEnumerable<(long Recording, bool Here)> listens, IReadOnlyDictionary<long, SoundTraits> sound, CancellationToken token)
    {
        var recordings = listens.Where(l => sound.ContainsKey(l.Recording)).GroupBy(l => l.Recording)
            .Select(g => (Recording: g.Key, All: g.Count(), Here: g.Count(l => l.Here))).OrderByDescending(r => r.Here).ThenByDescending(r => r.All).ThenBy(r => r.Recording).ToArray();
        if (recordings.Length == 0 || recordings[0].Here == 0)
        {
            return null;
        }

        // Half of the places at most go to the hour itself: the others show what it is not.
        var here = recordings.Where(r => r.Here > 0).Take(MostRecordings / 2);
        recordings = [.. here.Concat(recordings.OrderByDescending(r => r.All).ThenBy(r => r.Recording)).DistinctBy(r => r.Recording).Take(MostRecordings)];
        var vectors = recordings.Select(r => sound[r.Recording].Vector).ToArray();
        var count = Math.Min(vectors.Length, Math.Clamp((int)Math.Sqrt(vectors.Length / 2.0), Fewest, Most));
        var (centres, groups) = Divide(vectors, count, token);
        var (all, hour) = (new double[centres.Length], new double[centres.Length]);
        for (var i = 0; i < recordings.Length; i++)
        {
            all[groups[i]] += recordings[i].All;
            hour[groups[i]] += recordings[i].Here;
        }

        var (sumAll, sumHour) = (all.Sum(), hour.Sum());
        return new HourFacets(centres, [.. hour.Select((n, k) => (n + Smoothing * all[k] / sumAll) / (sumHour + Smoothing))]);
    }

    /// <summary>
    /// How well a sound fits the hour: close to a kind that belongs to it.
    /// </summary>
    /// <param name="vector">
    /// A vector with the length 1.
    /// </param>
    /// <returns>
    /// From 0 to 1.
    /// </returns>
    internal double Fit(float[] vector)
    {
        var best = 0.0;
        for (var k = 0; k < _centres.Length; k++)
        {
            best = Math.Max(best, _roots[k] * SoundMath.Dot(vector, _centres[k]));
        }

        return best;
    }

    // Spherical k-means. The first middle is the first recording, each next one the farthest from those before: the same listens always give the same kinds.
    private static (float[][] Centres, int[] Groups) Divide(float[][] vectors, int count, CancellationToken token)
    {
        var centres = new List<float[]> { vectors[0] };
        var near = vectors.Select(v => SoundMath.Dot(v, vectors[0])).ToArray();
        while (centres.Count < count)
        {
            token.ThrowIfCancellationRequested();
            var next = Array.IndexOf(near, near.Min());
            if (near[next] > 1 - 1e-6)
            {
                break;
            }

            centres.Add(vectors[next]);
            for (var i = 0; i < near.Length; i++)
            {
                near[i] = Math.Max(near[i], SoundMath.Dot(vectors[i], vectors[next]));
            }
        }

        var groups = new int[vectors.Length];
        for (var round = 0; ; round++)
        {
            token.ThrowIfCancellationRequested();
            var moved = round == 0;
            for (var i = 0; i < vectors.Length; i++)
            {
                var group = Enumerable.Range(0, centres.Count).MaxBy(k => SoundMath.Dot(vectors[i], centres[k]));
                moved |= group != groups[i];
                groups[i] = group;
            }

            if (!moved || round == Rounds)
            {
                return ([.. centres], groups);
            }

            foreach (var group in Enumerable.Range(0, vectors.Length).GroupBy(i => groups[i]))
            {
                centres[group.Key] = SoundTaste.Centre(group.Select(i => (vectors[i], 1.0)));
            }
        }
    }
}
