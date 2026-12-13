namespace PocketMusic.Core.Recommendations.Graph;

/// <summary>
/// Finds artists that stand side by side in the owner's playlists and sessions more often than by chance (pointwise mutual information).
/// </summary>
internal static class OwnNeighbours
{
    /// <summary>
    /// Tracks this far apart still stand side by side.
    /// </summary>
    internal const int Window = 3;

    /// <summary>
    /// The pair must meet at least this often.
    /// </summary>
    internal const int MinMeetings = 2;

    private const double MaxWeight = 0.5;

    // Two artists that fill a playlist alone meet no more often than chance says, and still belong together.
    private const double MinShare = 0.2;

    /// <summary>
    /// Counts the neighbours in the lists.
    /// </summary>
    /// <param name="lists">
    /// The artists (nodes) of each playlist or session, in order.
    /// </param>
    /// <returns>
    /// The connections, each pair once.
    /// </returns>
    internal static IReadOnlyList<ArtistEdge> Find(IEnumerable<IReadOnlyList<string>> lists)
    {
        var pairs = new Dictionary<(string, string), int>();
        var meetings = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        foreach (var list in lists)
        {
            for (var i = 0; i < list.Count; i++)
            {
                for (var j = i + 1; j < list.Count && j <= i + Window; j++)
                {
                    var order = string.CompareOrdinal(list[i], list[j]);
                    if (order == 0)
                    {
                        continue;
                    }

                    var pair = order < 0 ? (list[i], list[j]) : (list[j], list[i]);
                    pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
                    meetings[list[i]] = meetings.GetValueOrDefault(list[i]) + 1;
                    meetings[list[j]] = meetings.GetValueOrDefault(list[j]) + 1;
                    total++;
                }
            }
        }

        var result = new List<ArtistEdge>();
        foreach (var ((a, b), count) in pairs.OrderBy(p => p.Key.Item1, StringComparer.Ordinal).ThenBy(p => p.Key.Item2, StringComparer.Ordinal))
        {
            if (count < MinMeetings)
            {
                continue;
            }

            double together = (double)count / total;
            var information = Math.Log(together / ((double)meetings[a] / (2 * total) * ((double)meetings[b] / (2 * total)) * 2));
            var share = together >= 1 ? 0 : information / -Math.Log(together);
            result.Add(new ArtistEdge(a, b, ArtistEdgeKind.OwnNeighbours, MaxWeight * Math.Clamp(share, MinShare, 1)));
        }

        return result;
    }
}
