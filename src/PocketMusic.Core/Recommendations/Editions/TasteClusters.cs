using PocketMusic.Core.Recommendations.Graph;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// An artist of the collection as the clusters see it.
/// </summary>
/// <param name="Id">
/// <c>artist.id</c>.
/// </param>
/// <param name="Node">
/// Its node of the graph.
/// </param>
/// <param name="Weight">
/// How much of the taste it carries.
/// </param>
/// <param name="Styles">
/// Its styles with the share of its tracks.
/// </param>
internal sealed record ClusterArtist(long Id, string Node, double Weight, IReadOnlyDictionary<string, double> Styles);

/// <summary>
/// The groups of artists the mixes are made of: the communities (Louvain) of the graph of artists, where a shared style is one more
/// connection. The same data always give the same groups.
/// </summary>
internal static class TasteClusters
{
    private const double StyleWeight = 0.3;
    private const int MaxPasses = 20;

    /// <summary>
    /// Finds the groups.
    /// </summary>
    /// <param name="artists">
    /// The artists of the collection.
    /// </param>
    /// <param name="graph">
    /// The connections between them.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the search.
    /// </param>
    /// <returns>
    /// The groups, the one with most of the taste first.
    /// </returns>
    internal static List<IReadOnlyList<ClusterArtist>> Find(IReadOnlyList<ClusterArtist> artists, ArtistGraph graph, CancellationToken cancellationToken)
    {
        if (artists.Count == 0)
        {
            return [];
        }

        var nodes = artists.DistinctBy(a => a.Node).OrderBy(a => a.Node, StringComparer.Ordinal).ToList();
        var index = nodes.Select((a, i) => (a.Node, i)).ToDictionary(p => p.Node, p => p.i, StringComparer.Ordinal);
        var heaviest = Math.Max(nodes.Max(a => a.Weight), double.Epsilon);
        double Loved(int i) => Preference(nodes[i].Weight, heaviest);
        var edges = nodes.Select(_ => new Dictionary<int, double>()).ToList();
        void Connect(int a, int b, double weight)
        {
            edges[a][b] = edges[a].GetValueOrDefault(b) + weight;
            edges[b][a] = edges[b].GetValueOrDefault(a) + weight;
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            foreach (var neighbour in graph.Neighbours(nodes[i].Node))
            {
                if (index.TryGetValue(neighbour.Node, out var other) && other > i)
                {
                    Connect(i, other, GraphEdge(neighbour.Strength, Loved(i), Loved(other)));
                }
            }
        }

        // A style is a node of its own that its artists hang on.
        foreach (var style in nodes.SelectMany(a => a.Styles.Keys).Distinct().Order(StringComparer.Ordinal).ToList())
        {
            var node = edges.Count;
            edges.Add([]);
            for (var i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].Styles.TryGetValue(style, out var share))
                {
                    Connect(i, node, StyleEdge(share, Loved(i)));
                }
            }
        }

        var community = Louvain(edges, cancellationToken);
        var groups = new Dictionary<int, List<ClusterArtist>>();
        foreach (var artist in artists)
        {
            var key = community[index[artist.Node]];
            if (!groups.TryGetValue(key, out var members))
            {
                groups[key] = members = [];
            }

            members.Add(artist);
        }

        return groups.Values.Select(g => (IReadOnlyList<ClusterArtist>)g.OrderByDescending(a => a.Weight).ThenBy(a => a.Id).ToArray())
            .OrderByDescending(g => g.Sum(a => a.Weight)).ThenBy(g => g[0].Id).ToList();
    }

    /// <summary>
    /// Joins every group that cannot make a mix of its own to the suitable group it is most connected with, by the same connections the groups were
    /// found by: the graph and the shared styles, weighed by how much of the taste the artists carry. A joined group may connect the one it joined to more groups, so the search goes on until nothing
    /// joins any more; a group with no connection to a suitable one is left out.
    /// </summary>
    /// <param name="groups">
    /// The groups of <see cref="Find"/>.
    /// </param>
    /// <param name="suitable">
    /// Whether a group can make a mix of its own; one that took in another stays suitable.
    /// </param>
    /// <param name="graph">
    /// The connections between the artists.
    /// </param>
    /// <returns>
    /// The suitable groups, the one with most of the taste first, each with its artists the heaviest first.
    /// </returns>
    internal static List<IReadOnlyList<ClusterArtist>> Gather(IReadOnlyList<IReadOnlyList<ClusterArtist>> groups, Func<IReadOnlyList<ClusterArtist>, bool> suitable, ArtistGraph graph)
    {
        var kept = groups.Where(suitable).Select(g => g.ToList()).ToList();
        var waiting = groups.Where(g => g.Count > 0 && !suitable(g)).OrderByDescending(g => g.Sum(a => a.Weight)).ThenBy(g => g.Min(a => a.Id)).ToList();
        var heaviest = Math.Max(groups.SelectMany(g => g).Select(a => a.Weight).DefaultIfEmpty(0).Max(), double.Epsilon);
        var homes = new Dictionary<string, (int Group, double Loved)>(StringComparer.Ordinal);
        var styles = kept.Select(_ => new Dictionary<string, double>(StringComparer.Ordinal)).ToList();
        for (var i = 0; i < kept.Count; i++)
        {
            Settle(i, kept[i]);
        }

        for (var joined = true; joined && kept.Count > 0;)
        {
            joined = false;
            foreach (var group in waiting.ToArray())
            {
                var links = new double[kept.Count];
                foreach (var artist in group)
                {
                    var loved = Preference(artist.Weight, heaviest);
                    foreach (var neighbour in graph.Neighbours(artist.Node))
                    {
                        if (homes.TryGetValue(neighbour.Node, out var home))
                        {
                            links[home.Group] += GraphEdge(neighbour.Strength, loved, home.Loved);
                        }
                    }

                    // Two artists meet in a style as far as both hang on it.
                    for (var i = 0; i < kept.Count; i++)
                    {
                        links[i] += artist.Styles.Sum(s => StyleEdge(s.Value, loved) * styles[i].GetValueOrDefault(s.Key));
                    }
                }

                // The first of the most connected: the heavier one at a tie.
                var best = Array.IndexOf(links, links.Max());
                if (links[best] <= 0)
                {
                    continue;
                }

                kept[best].AddRange(group);
                Settle(best, group);
                waiting.Remove(group);
                joined = true;
            }
        }

        return kept.Select(g => (IReadOnlyList<ClusterArtist>)g.OrderByDescending(a => a.Weight).ThenBy(a => a.Id).ToArray())
            .OrderByDescending(g => g.Sum(a => a.Weight)).ThenBy(g => g[0].Id).ToList();

        void Settle(int index, IEnumerable<ClusterArtist> artists)
        {
            foreach (var artist in artists)
            {
                var loved = Preference(artist.Weight, heaviest);
                homes.TryAdd(artist.Node, (index, loved));
                foreach (var (style, share) in artist.Styles)
                {
                    styles[index][style] = styles[index].GetValueOrDefault(style) + share * loved;
                }
            }
        }
    }

    // The connections of the groups, the same in the search and in the joining: an artist that carries more of the taste holds on more strongly.
    private static double Preference(double weight, double heaviest) => 0.5 + 0.5 * weight / heaviest;

    private static double GraphEdge(double strength, double one, double other) => strength * Math.Sqrt(one * other);

    private static double StyleEdge(double share, double preference) => StyleWeight * share * preference;

    private static int[] Louvain(List<Dictionary<int, double>> edges, CancellationToken cancellationToken)
    {
        var result = Enumerable.Range(0, edges.Count).ToArray();
        var loops = new double[edges.Count];
        while (true)
        {
            var (level, changed) = Move(edges, loops, cancellationToken);
            if (!changed)
            {
                return result;
            }

            // The communities become the nodes of the next level.
            var names = level.Distinct().Order().Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i);
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = names[level[result[i]]];
            }

            var next = names.Select(_ => new Dictionary<int, double>()).ToList();
            var nextLoops = new double[names.Count];
            for (var i = 0; i < edges.Count; i++)
            {
                var from = names[level[i]];
                nextLoops[from] += loops[i];
                foreach (var (j, weight) in edges[i])
                {
                    var to = names[level[j]];
                    if (from == to)
                    {
                        nextLoops[from] += weight;
                    }
                    else
                    {
                        next[from][to] = next[from].GetValueOrDefault(to) + weight;
                    }
                }
            }

            (edges, loops) = (next, nextLoops);
        }
    }

    private static (int[] Community, bool Changed) Move(List<Dictionary<int, double>> edges, double[] loops, CancellationToken cancellationToken)
    {
        var community = Enumerable.Range(0, edges.Count).ToArray();
        var degree = edges.Select((e, i) => e.Values.Sum() + loops[i]).ToArray();
        var total = (double[])degree.Clone();
        var all = degree.Sum();
        if (all <= 0)
        {
            return (community, false);
        }

        var any = false;
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var moved = false;
            for (var i = 0; i < edges.Count; i++)
            {
                var own = community[i];
                total[own] -= degree[i];
                var links = new SortedDictionary<int, double> { [own] = 0 };
                foreach (var (j, weight) in edges[i])
                {
                    links[community[j]] = links.GetValueOrDefault(community[j]) + weight;
                }

                var best = own;
                var gain = links[own] - total[own] * degree[i] / all;
                foreach (var (candidate, weight) in links)
                {
                    var value = weight - total[candidate] * degree[i] / all;
                    if (value > gain + 1e-12)
                    {
                        (best, gain) = (candidate, value);
                    }
                }

                community[i] = best;
                total[best] += degree[i];
                moved |= best != own;
            }

            any |= moved;
            if (!moved)
            {
                break;
            }
        }

        return (community, any);
    }
}
