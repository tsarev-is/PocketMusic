using PocketMusic.Core.Playback;
using PocketMusic.Core.Sync;
using PocketMusic.Player;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The player the keys, the slider of the volume and the media controls of the desktop belong to: the one of this computer, or the one of the phone that was chosen.
/// </summary>
internal sealed class ChosenPlayer : IPlayerVolume
{
    private readonly DesktopPlaybackService _here;
    private readonly RemotePlayback _remote;

    /// <summary>
    /// Creates the player.
    /// </summary>
    /// <param name="here">
    /// The player of this computer.
    /// </param>
    /// <param name="remote">
    /// The one of the chosen device.
    /// </param>
    public ChosenPlayer(DesktopPlaybackService here, RemotePlayback remote)
    {
        (_here, _remote) = (here, remote);
        remote.Changed += () => VolumeChanged?.Invoke();
        remote.Sought += position => Sought?.Invoke(position);
        here.VolumeChanged += () =>
        {
            if (IsHere)
                VolumeChanged?.Invoke();
        };
        here.Sought += position =>
        {
            if (IsHere)
                Sought?.Invoke(position);
        };
    }

    /// <inheritdoc />
    public event Action? VolumeChanged;

    /// <summary>
    /// Raised with the new position after a jump.
    /// </summary>
    public event Action<long>? Sought;

    /// <summary>
    /// The ID of the device that was chosen, or <see langword="null"/> for this computer.
    /// </summary>
    public string? Device => _remote.Chosen?.Id;

    private bool IsHere => _remote.Chosen is null;

    /// <inheritdoc />
    public double Volume
    {
        get => IsHere ? _here.Volume : _remote.Volume;
        set
        {
            if (IsHere)
                _here.Volume = value;
            else if (Math.Abs(_remote.Volume - value) > 0.0001)
                _ = _remote.SetVolumeAsync(value);
        }
    }

    /// <summary>
    /// The position in milliseconds.
    /// </summary>
    public long PositionMs => _remote.PositionMs;

    /// <summary>
    /// Plays.
    /// </summary>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    public Task Play() => _remote.Play();

    /// <summary>
    /// Pauses.
    /// </summary>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    public Task Pause() => _remote.Pause();

    /// <summary>
    /// Jumps to a position.
    /// </summary>
    /// <param name="positionMs">
    /// The position.
    /// </param>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    public Task SeekTo(long positionMs) => _remote.SeekTo(positionMs);

    /// <summary>
    /// Turns the shuffle on or off.
    /// </summary>
    /// <param name="enabled">
    /// Whether it is on.
    /// </param>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    public Task SetShuffle(bool enabled) => _remote.SetShuffle(enabled);

    /// <summary>
    /// Sets the repeat.
    /// </summary>
    /// <param name="mode">
    /// What is repeated.
    /// </param>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    public Task SetRepeat(RepeatMode mode) => IsHere ? _here.SetRepeat(mode) : _remote.SetRepeatAsync(mode);
}
