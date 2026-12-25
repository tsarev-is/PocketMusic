using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Playback;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// Tells the rest of the app which track the player holds. The player itself is made of services that ask this, so it is attached
/// after it has been created. Until then nothing plays.
/// </summary>
internal sealed class PlayerInUse : IPlayingTracks, IDisposable
{
    private volatile PlaybackInUse? _player;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public long? PlayingTrackId => _player?.PlayingTrackId;

    /// <inheritdoc />
    public bool IsPlaying => _player?.IsPlaying ?? false;

    /// <inheritdoc />
    public bool IsInUse(long trackId) => _player?.IsInUse(trackId) ?? false;

    /// <summary>
    /// Connects the player.
    /// </summary>
    /// <param name="playback">
    /// The player.
    /// </param>
    public void Attach(IPlaybackService playback)
    {
        if (_player is not null)
            throw new InvalidOperationException("The player is already attached.");
        var player = new PlaybackInUse(playback);
        player.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        _player = player;
    }

    /// <inheritdoc />
    public void Dispose() => _player?.Dispose();
}
