namespace PocketMusic.Core.Recommendations.Graph;

/// <summary>
/// Why two artists are connected.
/// </summary>
public enum ArtistEdgeKind
{
    /// <summary>
    /// Listeners of one often listen to the other (ListenBrainz).
    /// </summary>
    Similar,

    /// <summary>
    /// The first is a member of the second (MusicBrainz).
    /// </summary>
    Member,

    /// <summary>
    /// They recorded together (MusicBrainz).
    /// </summary>
    Collaboration,

    /// <summary>
    /// The first produced the second (saved credits).
    /// </summary>
    Producer,

    /// <summary>
    /// They released on the same label.
    /// </summary>
    Label,

    /// <summary>
    /// They often stand side by side in the owner's playlists and sessions.
    /// </summary>
    OwnNeighbours,
}

/// <summary>
/// One connection, with the direction the relation has.
/// </summary>
/// <param name="A">
/// Node of the first artist.
/// </param>
/// <param name="B">
/// Node of the second artist.
/// </param>
/// <param name="Kind">
/// Why they are connected.
/// </param>
/// <param name="Weight">
/// The strength, from 0 to 1.
/// </param>
/// <param name="Evidence">
/// The name that stands behind the connection (the label), if any.
/// </param>
public sealed record ArtistEdge(string A, string B, ArtistEdgeKind Kind, double Weight, string? Evidence = null);

/// <summary>
/// A neighbour of an artist.
/// </summary>
/// <param name="Node">
/// The neighbour.
/// </param>
/// <param name="Strength">
/// The sum of the weights of all connections between the two.
/// </param>
/// <param name="Main">
/// The strongest connection.
/// </param>
public sealed record ArtistNeighbour(string Node, double Strength, ArtistEdge Main);

/// <summary>
/// The graph of artists in memory, with the personal PageRank over it.
/// </summary>
public sealed class ArtistGraph
{
    private const double Restart = 0.15;
    private const int Iterations = 20;

    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
    private readonly List<string> _nodes = [];
    private readonly List<Dictionary<int, (double Weight, ArtistEdge Main)>> _edges = [];

    /// <summary>
    /// Builds the graph. Every connection works in both directions.
    /// </summary>
    /// <param name="edges">
    /// The connections.
    /// </param>
    public ArtistGraph(IEnumerable<ArtistEdge> edges)
    {
        foreach (var edge in edges)
        {
            if (edge.Weight <= 0 || edge.A == edge.B)
            {
                continue;
            }

            var a = Index(edge.A);
            var b = Index(edge.B);
            Connect(a, b, edge);
            Connect(b, a, edge);
        }
    }

    /// <summary>
    /// The number of artists with a connection.
    /// </summary>
    public int Count => _nodes.Count;

    /// <summary>
    /// The node of an artist.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    /// <param name="mbid">
    /// The MusicBrainz ID, when it is known: artists with the same one are the same node.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static string Node(long artistId, string? mbid) => string.IsNullOrEmpty(mbid)
        ? "local:" + artistId.ToString(System.Globalization.CultureInfo.InvariantCulture) : Node(mbid);

    /// <summary>
    /// The node of an artist known to MusicBrainz.
    /// </summary>
    /// <param name="mbid">
    /// The MusicBrainz ID.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static string Node(string mbid) => "mbid:" + mbid;

    /// <summary>
    /// The neighbours of an artist, strongest first.
    /// </summary>
    /// <param name="node">
    /// The artist.
    /// </param>
    /// <returns>
    /// The neighbours; empty for an artist without connections.
    /// </returns>
    public IReadOnlyList<ArtistNeighbour> Neighbours(string node) => !_index.TryGetValue(node, out var index) ? []
        : _edges[index].Select(e => new ArtistNeighbour(_nodes[e.Key], e.Value.Weight, e.Value.Main))
            .OrderByDescending(n => n.Strength).ThenBy(n => n.Node, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Ranks the artists by a walk that keeps returning to the seeds.
    /// </summary>
    /// <param name="seeds">
    /// Where the walk starts and how often (only positive weights count).
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the walk.
    /// </param>
    /// <returns>
    /// The rank of every artist reached; a seed without connections keeps its own share. Empty without seeds.
    /// </returns>
    public IReadOnlyDictionary<string, double> Rank(IReadOnlyDictionary<string, double> seeds, CancellationToken cancellationToken = default)
    {
        var total = seeds.Values.Where(v => v > 0).Sum();
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (total <= 0)
        {
            return result;
        }

        var start = new double[_nodes.Count];
        foreach (var (node, weight) in seeds)
        {
            if (weight <= 0)
            {
                continue;
            }

            if (_index.TryGetValue(node, out var index))
            {
                start[index] += weight / total;
            }
            else
            {
                result[node] = weight / total;
            }
        }

        var rank = (double[])start.Clone();
        var mass = start.Sum();
        var outgoing = _edges.Select(e => e.Values.Sum(v => v.Weight)).ToArray();
        for (var iteration = 0; iteration < Iterations && mass > 0; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = new double[rank.Length];
            for (var i = 0; i < rank.Length; i++)
            {
                if (rank[i] <= 0)
                {
                    continue;
                }

                foreach (var (neighbour, edge) in _edges[i])
                {
                    next[neighbour] += (1 - Restart) * rank[i] * edge.Weight / outgoing[i];
                }
            }

            for (var i = 0; i < next.Length; i++)
            {
                next[i] += Restart * start[i];
            }

            rank = next;
        }

        for (var i = 0; i < rank.Length; i++)
        {
            if (rank[i] > 0)
            {
                result[_nodes[i]] = rank[i];
            }
        }

        return result;
    }

    private int Index(string node)
    {
        if (!_index.TryGetValue(node, out var index))
        {
            _index[node] = index = _nodes.Count;
            _nodes.Add(node);
            _edges.Add([]);
        }

        return index;
    }

    private void Connect(int from, int to, ArtistEdge edge)
    {
        ref var known = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_edges[from], to, out var exists);
        known = exists ? (known.Weight + edge.Weight, edge.Weight > known.Main.Weight ? edge : known.Main) : (edge.Weight, edge);
    }
}
