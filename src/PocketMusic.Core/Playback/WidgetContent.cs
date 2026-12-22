using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Reads widget content without starting playback and applies favorite actions to the shared library.
/// </summary>
/// <param name="store">
/// The last saved queue and position.
/// </param>
/// <param name="catalogue">
/// Library metadata for tracks outside the native player window.
/// </param>
/// <param name="favorites">
/// The same favorites service used by the app and the media session.
/// </param>
/// <param name="storage">
/// Indicates when an upgrade still needs a collection grant.
/// </param>
public sealed class WidgetContent(IPlaybackSnapshotStore store, IPlaybackCatalogue catalogue, IFavoritesService favorites,
    IStorageAccess? storage = null)
{
    /// <summary>
    /// Fills in missing metadata and reads the current heart.
    /// </summary>
    /// <param name="live">
    /// The live selection, or null to read the saved queue paused.
    /// </param>
    /// <returns>
    /// The widget state ready for display.
    /// </returns>
    public async Task<WidgetState> ReadAsync(WidgetState? live = null)
    {
        if (live is null)
        {
            var snapshot = await store.ReadAsync().ConfigureAwait(false);
            live = WidgetState.From(PlaybackState.Empty with { Queue = snapshot.Queue, PassedOver = snapshot.Queue.PassedOver(catalogue.DislikedTracks) }, null, null);
        }

        if (live.TrackId is not { } id)
            return live;

        // The native window can be empty while storage is unavailable. The library still has the tags.
        if (string.IsNullOrEmpty(live.Title) && catalogue.GetTracks([id]).TryGetValue(id, out var track))
            live = live with { Title = track.Title, Artist = track.Artist, ArtworkHash = track.ArtworkHash,
                ReleaseId = track.ReleaseId };

        if (storage?.AwaitingUpgradeGrant == true)
            return live with { Liked = null };
        await favorites.EnsureLoadedAsync().ConfigureAwait(false);
        return live with { Liked = favorites.IsTrackFavorite(id) };
    }

    /// <summary>
    /// Applies the action shown by the launcher even if another surface has already made the change.
    /// </summary>
    /// <param name="trackId">
    /// The track displayed when the owner tapped the heart.
    /// </param>
    /// <param name="liked">
    /// Whether the track should be in favorites after the tap.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the wait for the library.
    /// </param>
    /// <returns>
    /// A task that completes once the requested state is stored.
    /// </returns>
    public async Task SetFavoriteAsync(long trackId, bool liked, CancellationToken cancellationToken = default)
    {
        // A missing widget extra is zero. Network tracks have negative IDs.
        if (trackId == 0)
            return;

        await favorites.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (favorites.IsTrackFavorite(trackId) == liked)
            return;

        // The writer also checks the requested state atomically if two presses race.
        if (liked)
            await favorites.AddAsync(trackId, PlaybackSurfaces.Widget, cancellationToken).ConfigureAwait(false);
        else
            await favorites.RemoveAsync(trackId, cancellationToken).ConfigureAwait(false);
    }
}
