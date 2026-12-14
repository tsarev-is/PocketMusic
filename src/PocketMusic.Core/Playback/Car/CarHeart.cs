using PocketMusic.Core.Library.Favorites;

namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// What the buttons beside the transport show.
/// </summary>
/// <param name="CanLike">
/// Whether the ♥ can be pressed.
/// </param>
/// <param name="Liked">
/// Whether the current track is in «Любимое».
/// </param>
/// <param name="Shuffle">
/// Whether the queue is shuffled.
/// </param>
/// <param name="Repeat">
/// The repeat mode.
/// </param>
/// <param name="CanChangeModes">
/// Whether the shuffle and repeat buttons are available.
/// </param>
public sealed record CarButtons(bool CanLike, bool Liked, bool Shuffle, RepeatMode Repeat, bool CanChangeModes = true);

/// <summary>
/// The ♥ of the car. Until «Любимое» is read it cannot be pressed: it would show a liked track as not liked, and a press would remove it.
/// </summary>
/// <param name="favorites">
/// «Любимое», the same as in the app.
/// </param>
public sealed class CarHeart(IFavoritesService favorites)
{
    private volatile bool _known;

    /// <summary>
    /// Whether «Любимое» was read.
    /// </summary>
    public bool IsKnown => _known;

    /// <summary>
    /// Reads «Любимое».
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops waiting.
    /// </param>
    /// <returns>
    /// A task that completes when the ♥ can be pressed.
    /// </returns>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await favorites.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        _known = true;
    }

    /// <summary>
    /// What the buttons show for a state of the player.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// The buttons.
    /// </returns>
    public CarButtons Show(PlaybackState state)
    {
        if (!state.IsQueueActive)
            return new CarButtons(false, false, false, RepeatMode.Off, CanChangeModes: false);
        var track = _known ? state.Queue.Current?.TrackId : null;
        return new CarButtons(track is not null, track is { } id && favorites.IsTrackFavorite(id), state.Queue.Shuffle, state.Queue.Repeat);
    }

    /// <summary>
    /// Presses the ♥.
    /// </summary>
    /// <param name="state">
    /// The state of the player.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the library.
    /// </param>
    /// <returns>
    /// A task that completes when the change is saved; nothing happens while the ♥ cannot be pressed.
    /// </returns>
    public async Task PressAsync(PlaybackState state, CancellationToken cancellationToken = default)
    {
        if (Show(state).CanLike)
        {
            await favorites.ToggleAsync(state.Queue.Current!.TrackId, PlaybackSurfaces.NowPlaying, cancellationToken).ConfigureAwait(false);
        }
    }
}
