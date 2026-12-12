using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Control;

/// <summary>
/// «Сбросить профиль»: signals from before this moment no longer count. The history, ♥, the playlists and «Никогда» stay, and so do
/// the current lists until their next update.
/// </summary>
/// <param name="affinities">
/// The taste.
/// </param>
/// <param name="graph">
/// The graph of artists.
/// </param>
/// <param name="facets">
/// The facets of the taste, found again in what still counts.
/// </param>
public sealed class TasteReset(AffinityStore affinities, Graph.ArtistGraphStore graph, Facets.FacetStore? facets = null)
{
    /// <summary>
    /// Forgets the taste up to now.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the calculation.
    /// </param>
    /// <returns>
    /// A task that completes with the profile computed again.
    /// </returns>
    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await affinities.ResetAsync(cancellationToken).ConfigureAwait(false);
        await graph.RebuildLocalAsync(cancellationToken).ConfigureAwait(false);
        if (facets is not null)
        {
            await facets.RebuildAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
