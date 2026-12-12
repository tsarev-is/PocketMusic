using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Control;

/// <summary>
/// «Сбросить профиль»: signals from before this moment no longer count. The history, ♥, the playlists and «Никогда» stay, and so do
/// the current lists until their next update.
/// </summary>
public sealed class TasteReset(AffinityStore affinities, Graph.ArtistGraphStore graph)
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
    }
}
