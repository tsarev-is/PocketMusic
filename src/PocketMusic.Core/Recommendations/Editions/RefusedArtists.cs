using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The artists outside the collection the owner excluded from their page of the network: no list offers their releases.
/// </summary>
internal sealed class RefusedArtists
{
    private readonly HashSet<string> _nodes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unidentified = new(StringComparer.Ordinal);
    private readonly HashSet<string> _all = new(StringComparer.Ordinal);

    /// <summary>
    /// The normalized names of all of them.
    /// </summary>
    internal IReadOnlySet<string> All => _all;

    /// <summary>
    /// Reads them.
    /// </summary>
    internal static RefusedArtists Read(SqliteConnection connection)
    {
        var result = new RefusedArtists();
        foreach (var (artist, mbid) in connection.Query("SELECT name, mbid FROM network_artist WHERE never_at IS NOT NULL", r => (r.GetString(0), r.GetStringOrNull(1))))
        {
            var name = TextNormalizer.Normalize(artist);
            result._all.Add(name);
            _ = mbid is null ? result._unidentified.Add(name) : result._nodes.Add(ArtistGraph.Node(mbid));
        }

        return result;
    }

    /// <summary>
    /// Whether an artist of MusicBrainz is one of them by the identifier, which says it whatever else the library knows of the artist.
    /// </summary>
    internal bool Has(string node) => _nodes.Contains(node);

    /// <summary>
    /// Whether an artist of MusicBrainz outside the library is one of them. The name decides only for an artist that was excluded without an identifier: another one may have
    /// the same name.
    /// </summary>
    internal bool Has(string node, string name) => Has(node) || _unidentified.Contains(TextNormalizer.Normalize(name));
}
