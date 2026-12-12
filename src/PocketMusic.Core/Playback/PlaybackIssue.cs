namespace PocketMusic.Core.Playback;

/// <summary>
/// Why a particular queue entry cannot play.
/// </summary>
public enum PlaybackIssue
{
    FileMissing, DecodeFailed, StreamExpired, StreamRestricted,

    // The server of a station refused its stream (HTTP 4xx): reconnecting will not help.
    StationRefused,

    // The phone lost the network while a stream played.
    NetworkLost,
}
