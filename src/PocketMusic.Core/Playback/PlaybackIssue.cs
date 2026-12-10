namespace PocketMusic.Core.Playback;

/// <summary>
/// Why a particular queue entry cannot play.
/// </summary>
public enum PlaybackIssue { FileMissing, DecodeFailed, StreamExpired, StreamRestricted }
