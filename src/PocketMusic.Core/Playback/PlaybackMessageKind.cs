namespace PocketMusic.Core.Playback;

/// <summary>
/// Identifies playback notices so the interface can localize them.
/// </summary>
public enum PlaybackMessageKind
{
    FileMissing, DecodeFailed, QueueFilesMissing, OutputSwitcherUnavailable, PlayNext, Added, Removed,
    Moved, Cleared, Replaced
}
