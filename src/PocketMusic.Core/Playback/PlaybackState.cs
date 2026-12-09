using System.Collections.Immutable;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The state shared by app screens and the media session.
/// </summary>
public sealed record PlaybackState(
    PlaybackQueue Queue, bool IsPlaying, long PositionMs, bool QueueFilesMissing,
    ImmutableDictionary<long, PlaybackIssue> Unavailable, SleepState Sleep,
    LoudnessMode LoudnessMode, LoudnessInfo Loudness, OutputDevice Output, Guid? UndoToken)
{
    public static PlaybackState Empty { get; } = new(PlaybackQueue.Empty, false, 0, false,
        ImmutableDictionary<long, PlaybackIssue>.Empty, SleepState.Off, LoudnessMode.Auto,
        new(LoudnessBasis.NoData), new(OutputKind.Speaker), null);
}
