namespace PocketMusic.Core.Playback;

/// <summary>
/// A queue occurrence together with the media data sent to the player.
/// </summary>
public sealed record WindowItem(QueueEntry Entry, PlaybackTrack Track);
