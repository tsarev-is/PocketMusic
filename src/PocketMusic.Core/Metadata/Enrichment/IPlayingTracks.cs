using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// Tells which track is loaded into the player and whether it sounds: its file is not replaced until the track changes, and
/// nothing is asked about lyrics and credits on its own while music plays.
/// </summary>
public interface IPlayingTracks
{
    /// <summary>
    /// Raised when the track of the player changes, and when playback starts or stops.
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

    /// <summary>
    /// Gets whether a track sounds right now (not paused, not stopped). The lyrics and credits steps of the enrichment make no
    /// request meanwhile, so that the time of a request never tells what is being listened to.
    /// </summary>
    bool IsPlaying => PlayingTrackId is not null;
}

/// <summary>
/// <see cref="IPlayingTracks"/> over the playback service.
/// </summary>
public sealed class PlaybackInUse : IPlayingTracks, IDisposable
{
    private readonly IPlaybackService _playback;
    private long? _last;
    private bool _wasPlaying;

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
        _wasPlaying = playback.State.IsPlaying;
        playback.StateChanged += OnStateChanged;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool IsInUse(long trackId) => Current == trackId;

    /// <inheritdoc />
    public bool IsPlaying => _playback.State.IsPlaying;

    /// <inheritdoc />
    public void Dispose() => _playback.StateChanged -= OnStateChanged;

    /// <inheritdoc />
    public long? PlayingTrackId => _playback.State.IsPlaying ? Current : null;

    private long? Current => _playback.State.Queue.Current?.TrackId;

    private void OnStateChanged(object? sender, PlaybackState state)
    {
        var current = state.Queue.Current?.TrackId;
        if (current != _last || state.IsPlaying != _wasPlaying)
        {
            _last = current;
            _wasPlaying = state.IsPlaying;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
