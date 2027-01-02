using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Graph;

/// <summary>
/// An artist close to another one.
/// </summary>
/// <param name="ArtistId">
/// <c>artist.id</c> when the collection has tracks of the artist, otherwise <see langword="null"/>.
/// </param>
/// <param name="Mbid">
/// The MusicBrainz ID, if known.
/// </param>
/// <param name="Name">
/// The name.
/// </param>
/// <param name="Kind">
/// The strongest connection.
/// </param>
/// <param name="Forward">
/// For a connection with a direction: the neighbour is its first side (the member, the producer).
/// </param>
public sealed record SimilarArtist(long? ArtistId, string? Mbid, string Name, ArtistEdgeKind Kind, bool Forward);

/// <summary>
/// The graph of artists in <c>artist_edge</c>: what the phone knows itself (labels, saved credits, the owner's playlists and
/// sessions) and what <see cref="ArtistGraphRefresh"/> brought from the open databases. Reading never asks the network.
/// </summary>
public sealed class ArtistGraphStore(LibraryDbWriter writer, ExternalServices services, TimeProvider clock)
{
    private const double LabelWeight = 0.1;
    private const double ProducerWeight = 0.4;

    // A label with hundreds of artists says nothing about any two of them.
    private const int MaxLabelArtists = 30;

    private static readonly ArtistEdgeKind[] Local = [ArtistEdgeKind.Label, ArtistEdgeKind.OwnNeighbours, ArtistEdgeKind.Producer];

    /// <summary>
    /// Loads the graph. With «Похожесть и новые релизы» switched off only the connections the phone found itself are in it.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The graph.
    /// </returns>
    public async Task<ArtistGraph> LoadAsync(CancellationToken cancellationToken = default)
    {
        await EnsureFreshAsync(cancellationToken).ConfigureAwait(false);
        var network = NetworkAllowed;
        return await writer.Database.ReadAsync(c => Load(c, network), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The artists close to one artist of the collection, strongest first, without the excluded ones.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    /// <param name="limit">
    /// How many at most.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The neighbours; empty when nothing is known.
    /// </returns>
    public async Task<IReadOnlyList<SimilarArtist>> SimilarAsync(long artistId, int limit = 12, CancellationToken cancellationToken = default)
    {
        await EnsureFreshAsync(cancellationToken).ConfigureAwait(false);
        var network = NetworkAllowed;
        return await writer.Database.ReadAsync<IReadOnlyList<SimilarArtist>>(c =>
        {
            var node = ArtistGraph.Node(artistId, c.Scalar<string>($"SELECT {ArtistIdentities.Of("a")} FROM artist a WHERE a.id = @id AND a.kind = 'normal'", ("@id", artistId)));
            var edges = c.Query(
                $"SELECT a, b, kind, weight, evidence FROM artist_edge WHERE (a = @node OR b = @node) AND {Kinds(network)}", ReadEdge, ("@node", node));
            var result = new List<SimilarArtist>();
            var excluded = Control.ExcludedArtists.Read(c);
            foreach (var neighbour in new ArtistGraph(edges).Neighbours(node))
            {
                if (Describe(c, neighbour, node) is { } artist && excluded.OfTrack(artist.Name, artist.Mbid, artist.ArtistId, null).Count == 0)
                {
                    result.Add(artist);
                }

                if (result.Count == limit)
                {
                    break;
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds again the connections the phone knows by itself.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes with the connections written.
    /// </returns>
    public async Task RebuildLocalAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var (version, edges) = await writer.Database.ReadAsync(
            c => (c.Scalar<long?>("SELECT version FROM graph_stale"), FindLocal(c)), cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await writer.ExecuteAsync(c =>
        {
            c.Execute($"DELETE FROM artist_edge WHERE kind IN ({string.Join(", ", Local.Select(k => $"'{Code(k)}'"))})");
            Write(c, edges, now);
            c.Execute("DELETE FROM graph_stale WHERE version = @version", ("@version", version));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the local connections again when the owner left a playlist out, took it back or reset the profile since they were found.
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the saved connections may be read.
    /// </returns>
    internal async Task EnsureFreshAsync(CancellationToken cancellationToken)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        while (await writer.Database.ReadAsync(c => c.Scalar<long>("SELECT count(*) FROM graph_stale"), cancellationToken).ConfigureAwait(false) > 0)
        {
            await RebuildLocalAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal bool NetworkAllowed => services.IsOperationEnabled(OutboundOperation.ArtistSimilarity);

    internal static ArtistGraph Load(SqliteConnection connection, bool network) => new(ReadEdges(connection, network));

    internal static List<ArtistEdge> ReadEdges(SqliteConnection connection, bool network) =>
        connection.Query($"SELECT a, b, kind, weight, evidence FROM artist_edge WHERE {Kinds(network)} ORDER BY a, b, kind", ReadEdge);

    /// <summary>
    /// The nodes of the artists of the collection.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The node of every artist that is a person or a group.
    /// </returns>
    internal static Dictionary<long, string> Nodes(SqliteConnection connection) => connection.Query(
        $"SELECT a.id, {ArtistIdentities.Of("a")} FROM artist a WHERE a.kind = 'normal'", r => (Id: r.GetInt64(0), Mbid: r.GetStringOrNull(1)))
        .ToDictionary(a => a.Id, a => ArtistGraph.Node(a.Id, a.Mbid));

    internal static void Write(SqliteConnection connection, IEnumerable<ArtistEdge> edges, long now)
    {
        foreach (var edge in edges)
        {
            connection.Execute(
                """
                INSERT INTO artist_edge (a, b, kind, weight, evidence, updated_at) VALUES (@a, @b, @kind, @weight, @evidence, @now)
                ON CONFLICT (a, b, kind) DO UPDATE SET weight = max(weight, excluded.weight), evidence = excluded.evidence, updated_at = excluded.updated_at
                """,
                ("@a", edge.A), ("@b", edge.B), ("@kind", Code(edge.Kind)), ("@weight", edge.Weight), ("@evidence", edge.Evidence), ("@now", now));
        }
    }

    internal static string Code(ArtistEdgeKind kind) => kind switch
    {
        ArtistEdgeKind.Similar => "lb_sim",
        ArtistEdgeKind.Member => "mb_member",
        ArtistEdgeKind.Collaboration => "mb_collab",
        ArtistEdgeKind.Producer => "mb_producer",
        ArtistEdgeKind.Label => "label",
        ArtistEdgeKind.OwnNeighbours => "cooc_own",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static ArtistEdge ReadEdge(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2) switch
    {
        "lb_sim" => ArtistEdgeKind.Similar,
        "mb_member" => ArtistEdgeKind.Member,
        "mb_collab" => ArtistEdgeKind.Collaboration,
        "mb_producer" => ArtistEdgeKind.Producer,
        "label" => ArtistEdgeKind.Label,
        _ => ArtistEdgeKind.OwnNeighbours,
    }, reader.GetDouble(3), reader.GetStringOrNull(4));

    private static string Kinds(bool network) => network ? "1" : "kind IN ('label', 'cooc_own', 'mb_producer')";

    private static SimilarArtist? Describe(SqliteConnection connection, ArtistNeighbour neighbour, string self)
    {
        var mbid = neighbour.Node.StartsWith("mbid:", StringComparison.Ordinal) ? neighbour.Node["mbid:".Length..] : null;
        var local = connection.Query(
            $"""
            SELECT a.id, a.name, EXISTS (SELECT 1 FROM recording_artist ra JOIN v_track_visible t ON t.recording_id = ra.recording_id WHERE ra.artist_id = a.id) own
            FROM artist a WHERE {(mbid is null ? "a.id = CAST(@key AS INTEGER)" : ArtistIdentities.Is("a", "@key"))} ORDER BY own DESC, a.id LIMIT 1
            """,
            r => (Id: r.GetInt64(0), Name: r.GetString(1), Own: r.GetBoolean(2)), ("@key", mbid ?? neighbour.Node["local:".Length..]))
            .Select(a => ((long Id, string Name, bool Own)?)a).FirstOrDefault();
        var forward = neighbour.Main.A != self;
        if (local is { Own: true } own)
        {
            return new SimilarArtist(own.Id, mbid, own.Name, neighbour.Main.Kind, forward);
        }

        // An artist outside the collection is shown only when its page can be opened by its MusicBrainz ID.
        var name = local?.Name ?? connection.Scalar<string>("SELECT name FROM graph_artist WHERE key = @key", ("@key", neighbour.Node));
        return mbid is null || name is null ? null : new SimilarArtist(null, mbid, name, neighbour.Main.Kind, forward);
    }

    private static List<ArtistEdge> FindLocal(SqliteConnection connection)
    {
        var nodes = Nodes(connection);
        var edges = new List<ArtistEdge>();
        foreach (var label in connection.Query(
            """
            SELECT DISTINCT r.label, a.id FROM release r LEFT JOIN credit_part p ON p.credit_id = r.album_artist_id JOIN artist a ON a.id = coalesce(p.artist_id, r.album_artist_id)
            WHERE r.label IS NOT NULL AND r.label <> '' AND a.kind = 'normal' ORDER BY r.label, a.id
            """,
            r => (Label: r.GetString(0), Artist: r.GetInt64(1))).GroupBy(r => r.Label.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var artists = label.Select(l => nodes[l.Artist]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (artists.Length <= MaxLabelArtists)
            {
                edges.AddRange(from a in artists from b in artists where string.CompareOrdinal(a, b) < 0
                    select new ArtistEdge(a, b, ArtistEdgeKind.Label, LabelWeight, label.Key));
            }
        }

        var main = connection.Query(
            "SELECT ra.recording_id, ra.artist_id FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id WHERE ra.role = 'primary' AND a.kind = 'normal' ORDER BY ra.recording_id, ra.position",
            r => (Recording: r.GetInt64(0), Artist: r.GetInt64(1))).GroupBy(r => r.Recording).ToDictionary(g => g.Key, g => g.Select(r => nodes[r.Artist]).ToArray());
        edges.AddRange(OwnNeighbours.Find(Lists(connection, main,
            """
            SELECT CAST(i.playlist_id AS TEXT), t.recording_id FROM playlist_item i JOIN playlist p ON p.id = i.playlist_id JOIN track t ON t.id = i.track_id
            WHERE p.kind IN ('manual', 'imported') AND p.exclude_from_recs = 0 ORDER BY i.playlist_id, i.pos
            """).Concat(Lists(connection, main,
            $"""
            SELECT e.session_id, e.recording_id FROM play_event e
            WHERE e.outcome IN ('finished', 'late_skip', 'repeat') AND e.started_at_utc >= {AffinityStore.ResetAt(connection)} AND {TasteEvents.CountedListen}
            ORDER BY e.session_id, e.id
            """))));
        edges.AddRange(Producers(connection, nodes));
        return edges;
    }

    // The producers come from the credits the library already has («О треке»): no request is made for them.
    private static IEnumerable<ArtistEdge> Producers(SqliteConnection connection, Dictionary<long, string> nodes)
    {
        var known = nodes.Values.ToHashSet(StringComparer.Ordinal);
        return connection.Query(
            """
            SELECT m.payload, ra.artist_id FROM metadata_cache m JOIN recording r ON r.mbid = m.key
            JOIN recording_artist ra ON ra.recording_id = r.id AND ra.role = 'primary' JOIN artist a ON a.id = ra.artist_id AND a.kind = 'normal'
            WHERE m.provider = @provider
            """,
            r => (Payload: r.GetString(0), Artist: r.GetInt64(1)), ("@provider", MusicBrainzClient.CreditsProvider))
            .SelectMany(row => MusicBrainzCreditsParser.Parse(row.Payload).Credits
                .Where(credit => credit.Group == CreditGroup.Producers && credit.ArtistMbid is not null)
                .Select(credit => new ArtistEdge(ArtistGraph.Node(credit.ArtistMbid!), nodes[row.Artist], ArtistEdgeKind.Producer, ProducerWeight)))
            .Where(edge => edge.A != edge.B && known.Contains(edge.A)).Distinct().ToArray();
    }

    private static IEnumerable<IReadOnlyList<string>> Lists(SqliteConnection connection, Dictionary<long, string[]> artists, string sql) =>
        connection.Query(sql, r => (List: r.GetString(0), Recording: r.GetInt64(1))).GroupBy(r => r.List, StringComparer.Ordinal)
            .Select(g => g.SelectMany(r => artists.GetValueOrDefault(r.Recording) ?? []).ToArray());
}
