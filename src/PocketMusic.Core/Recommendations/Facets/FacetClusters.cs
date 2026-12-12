using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// Spherical k-means over vectors of length 1. The same vectors always give the same groups.
/// </summary>
internal static class FacetClusters
{
    private const int Starts = 4;
    private const int MaxRounds = 25;

    // The groups of yesterday stay while they are almost as good as the best ones found today: the mixes keep their faces.
    private const double KeepShare = 1.03;

    /// <summary>
    /// The number of groups for so many liked recordings, or 0 when they are too few for the smallest number.
    /// </summary>
    internal static int Count(int liked)
    {
        var count = (int)Math.Sqrt(liked / 2.0);
        return count < FacetTuning.Fewest ? 0 : Math.Min(count, FacetTuning.Most);
    }

    /// <summary>
    /// Divides the vectors.
    /// </summary>
    /// <param name="vectors">
    /// The vectors.
    /// </param>
    /// <param name="count">
    /// How many groups.
    /// </param>
    /// <param name="previous">
    /// The middles found the last time, or none.
    /// </param>
    /// <param name="token">
    /// Stops the search.
    /// </param>
    /// <returns>
    /// The middles, and the number of the group of each vector.
    /// </returns>
    internal static (float[][] Centers, int[] Groups) Find(IReadOnlyList<float[]> vectors, int count, IReadOnlyList<float[]> previous, CancellationToken token)
    {
        (float[][] Centers, int[] Groups, double Loss)? best = null;
        for (var start = 0; start < Starts; start++)
        {
            var found = Run(vectors, Scatter(vectors, count, [], new Random(start + 1)), token);
            if (best is null || found.Loss < best.Value.Loss)
            {
                best = found;
            }
        }

        if (previous.Count > 0)
        {
            var kept = Run(vectors, Scatter(vectors, count, previous.Take(count), new Random(1)), token);
            if (kept.Loss <= best!.Value.Loss * KeepShare + 1e-9)
            {
                best = kept;
            }
        }

        return (best!.Value.Centers, best.Value.Groups);
    }

    // The first middles stand far from each other (k-means++).
    private static float[][] Scatter(IReadOnlyList<float[]> vectors, int count, IEnumerable<float[]> given, Random random)
    {
        var centers = given.Select(c => (float[])c.Clone()).ToList();
        if (centers.Count == 0)
        {
            centers.Add((float[])vectors[random.Next(vectors.Count)].Clone());
        }

        var far = vectors.Select(v => centers.Min(c => Distance(v, c))).ToArray();
        while (centers.Count < count)
        {
            var left = random.NextDouble() * far.Sum();
            var chosen = 0;
            while (chosen < far.Length - 1 && (left -= far[chosen]) > 0)
            {
                chosen++;
            }

            var center = (float[])vectors[chosen].Clone();
            centers.Add(center);
            for (var i = 0; i < far.Length; i++)
            {
                far[i] = Math.Min(far[i], Distance(vectors[i], center));
            }
        }

        return [.. centers];
    }

    private static (float[][] Centers, int[] Groups, double Loss) Run(IReadOnlyList<float[]> vectors, float[][] centers, CancellationToken token)
    {
        var groups = new int[vectors.Count];
        Array.Fill(groups, -1);
        var distances = new double[vectors.Count];
        for (var round = 0; ; round++)
        {
            token.ThrowIfCancellationRequested();
            var moved = false;
            for (var i = 0; i < vectors.Count; i++)
            {
                var (group, cosine) = Nearest(vectors[i], centers);
                moved |= groups[i] != group;
                (groups[i], distances[i]) = (group, 1 - cosine);
            }

            // A group that lost everything starts again at the vector that fits its own one least.
            var sizes = new int[centers.Length];
            foreach (var group in groups)
            {
                sizes[group]++;
            }

            for (var empty = 0; empty < sizes.Length; empty++)
            {
                if (sizes[empty] > 0)
                {
                    continue;
                }

                var loneliest = Enumerable.Range(0, vectors.Count).Where(i => sizes[groups[i]] > 1).OrderByDescending(i => distances[i]).ThenBy(i => i).FirstOrDefault(-1);
                if (loneliest >= 0)
                {
                    sizes[groups[loneliest]]--;
                    (groups[loneliest], distances[loneliest], sizes[empty], moved) = (empty, 0, 1, true);
                }
            }

            if (!moved || round == MaxRounds)
            {
                return (centers, groups, distances.Sum());
            }

            centers = [.. centers.Select((center, group) => SoundSpace.Middle(vectors.Where((_, i) => groups[i] == group)) ?? center)];
        }
    }

    internal static (int Group, double Cosine) Nearest(float[] vector, IReadOnlyList<float[]> centers)
    {
        var (best, cosine) = (0, double.NegativeInfinity);
        for (var i = 0; i < centers.Count; i++)
        {
            var value = SoundMath.Dot(vector, centers[i]);
            if (value > cosine)
            {
                (best, cosine) = (i, value);
            }
        }

        return (best, cosine);
    }

    private static double Distance(float[] a, float[] b)
    {
        var distance = Math.Max(0, 1 - SoundMath.Dot(a, b));
        return distance * distance;
    }
}
