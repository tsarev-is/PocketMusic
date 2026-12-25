namespace PocketMusic.Core.Playback;

/// <summary>
/// Identifies playback notices so the interface can localize them.
/// </summary>
public enum PlaybackMessageKind
{
    FileMissing, DecodeFailed, QueueFilesMissing, OutputSwitcherUnavailable, PlayNext, Added, Removed,
    Moved, Cleared, Replaced,
    // The address of the preview stream stopped answering (HTTP 403 or expiry): the caller may resolve it once more.
    PreviewStreamExpired,
    // The preview cannot play: the queue before it is restored.
    PreviewFailed,
    // The source denied the selected preview.
    PreviewRestricted,
    // A station cannot play without the consent «Интернет-радио».
    RadioConsentRequired,
    EpisodeOffline, EpisodeFailed,
    // «Нет сети. Играем из коллекции»: the radio or a mix goes on without its network tracks.
    NetworkTracksOffline,
    // A video among the podcasts, and why YouTube does not give its audio; the last one: YouTube is switched off.
    VideoGone, VideoPrivate, VideoAgeRestricted, VideoRegionRestricted, VideoMembersOnly, VideoNotOver, VideoRefused, VideosOff,
    // The computer that plays does not answer; it gets the music from the phone first; it does not have the music; it could not do it.
    RemoteLost, RemoteReceives, RemoteLacks, RemoteFailed,
    // What the other device plays is not here, so the music stays there.
    RemoteOnly,
}
