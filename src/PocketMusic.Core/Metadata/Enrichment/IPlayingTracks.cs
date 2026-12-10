using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// Tells which track is loaded into the player: its file is not replaced until the track changes.
/// </summary>
public interface IPlayingTracks
{
    /// <summary>
    /// Raised when the track of the player changes.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Tells whether the player holds the track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the track is the current one of the queue (playing or paused).
    /// </returns>
    bool IsInUse(long trackId);

    /// <summary>
    /// The actively playing track. Network verification can resume when playback pauses.
    /// </summary>
    long? PlayingTrackId { get; }
}

/// <summary>
/// <see cref="IPlayingTracks"/> over the playback service.
/// </summary>
public sealed class PlaybackInUse : IPlayingTracks, IDisposable
{
    private readonly IPlaybackService _playback;
    private long? _last;

    /// <summary>
    /// Creates the adapter.
    /// </summary>
    /// <param name="playback">
    /// The playback service.
    /// </param>
    public PlaybackInUse(IPlaybackService playback)
    {
        _playback = playback;
        _last = Current;
        playback.StateChanged += OnStateChanged;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool IsInUse(long trackId) => Current == trackId;

    /// <inheritdoc />
    public void Dispose() => _playback.StateChanged -= OnStateChanged;

    /// <inheritdoc />
    public long? PlayingTrackId => _playback.State.IsPlaying ? Current : null;

    private long? Current => _playback.State.Queue.Current?.TrackId;

    private void OnStateChanged(object? sender, PlaybackState state)
    {
        var current = state.Queue.Current?.TrackId;
        if (current != _last)
        {
            _last = current;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
