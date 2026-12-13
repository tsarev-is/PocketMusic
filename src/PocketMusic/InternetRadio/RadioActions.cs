using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Core.InternetRadio;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;

namespace PocketMusic.InternetRadio;

/// <summary>
/// What the player and the section «Радио» do with a station: play it, put its song on air into «Желаемое», answer its state.
/// </summary>
/// <param name="playback">
/// The player of the stations.
/// </param>
/// <param name="wishlist">
/// «Желаемое».
/// </param>
/// <param name="messages">
/// The snackbars.
/// </param>
public sealed class RadioActions(IRadioPlayback playback, WishlistStore wishlist, SnackbarQueue? messages = null)
{
    /// <summary>
    /// The origin of a wish that came from a station.
    /// </summary>
    public const string WishlistOrigin = "radio";

    /// <summary>
    /// Plays a station in the main player.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    public Task PlayAsync(RadioStation station) => playback.StartRadio(station);

    /// <summary>
    /// «В желаемое» of the song on air: the artist and the title go into «Желаемое» with «из радио»; nothing is sent anywhere.
    /// </summary>
    /// <param name="song">
    /// The song the station announced.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it was added, <see langword="false"/> when it was already there.
    /// </returns>
    public async Task<bool> AddSongAsync(IcyTitle song)
    {
        var added = await wishlist.AddHeardAsync(song.Artist, song.Title, WishlistOrigin).ConfigureAwait(true);
        messages?.Show(new SnackbarMessage(added ? RadioTexts.AddedToWishlist : RadioTexts.AlreadyInWishlist));
        return added;
    }
}
