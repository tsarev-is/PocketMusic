namespace PocketMusic.Core.Playback;

/// <summary>
/// The queue and position checkpoint restored after process restart.
/// </summary>
public sealed record PlaybackSnapshot(PlaybackQueue Queue, long PositionMs, bool Ended = false)
{
    public static PlaybackSnapshot Empty { get; } = new(PlaybackQueue.Empty, 0);
}
