using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

public static class PlaybackTexts
{
    public static string Channel => Strings.PlaybackChannel;

    public static string Loudness(LoudnessInfo info) => info.Basis switch
    {
        LoudnessBasis.Album => Strings.PlaybackLoudnessAlbum,
        LoudnessBasis.Track => Strings.PlaybackLoudnessTrack,
        LoudnessBasis.Off => Strings.PlaybackLoudnessOff,
        LoudnessBasis.Unavailable => Strings.PlaybackLoudnessUnavailable,
        LoudnessBasis.Estimated => Strings.PlaybackLoudnessEstimated,
        _ => Strings.PlaybackLoudnessNoData
    };

    public static string AppliedGain(LoudnessInfo info) => Format(Strings.PlaybackGainApplied, info.DisplayGainDb).Replace('-', '−');

    public static string Timer(SleepState state) => state.Choice switch
    {
        SleepChoice.Off => Strings.PlaybackTimer,
        SleepChoice.EndOfTrack => Strings.PlaybackTimerTrack,
        _ => Format(Strings.PlaybackTimerMinutes, Math.Ceiling(state.Remaining.GetValueOrDefault().TotalMinutes))
    };

    public static string Notice(PlaybackMessage message) => message.Kind switch
    {
        PlaybackMessageKind.FileMissing when message.Title is { } title => Format(Strings.PlaybackFileMissing, title),
        PlaybackMessageKind.FileMissing => Strings.FileMissing,
        PlaybackMessageKind.DecodeFailed when !string.IsNullOrWhiteSpace(message.Title) =>
            Format(Strings.PlaybackDecodeFailed, message.Title),
        PlaybackMessageKind.DecodeFailed => Strings.PlaybackDecodeFailedUntitled,
        PlaybackMessageKind.QueueFilesMissing => Strings.PlaybackQueueFilesMissing,
        PlaybackMessageKind.OutputSwitcherUnavailable => Strings.PlaybackOutputUnavailable,
        PlaybackMessageKind.PlayNext when message.Title is { } title => Format(Strings.PlaybackNext, title),
        PlaybackMessageKind.PlayNext or PlaybackMessageKind.Added => Strings.PlaybackAdded,
        PlaybackMessageKind.Removed => Strings.PlaybackRemoved,
        PlaybackMessageKind.Moved => Strings.PlaybackMoved,
        PlaybackMessageKind.Cleared => Strings.PlaybackCleared,
        PlaybackMessageKind.Replaced => Strings.PlaybackReplaced,
        PlaybackMessageKind.EpisodeOffline => Strings.Playback_EpisodeOffline,
        PlaybackMessageKind.NetworkTracksOffline => NetworkTrackTexts.Offline,
        PlaybackMessageKind.EpisodeFailed => Strings.Playback_EpisodeFailed,
        PlaybackMessageKind.VideoGone => VideoTexts.Failure(VideoFailure.Gone),
        PlaybackMessageKind.VideoPrivate => VideoTexts.Failure(VideoFailure.Private),
        PlaybackMessageKind.VideoAgeRestricted => VideoTexts.Failure(VideoFailure.AgeRestricted),
        PlaybackMessageKind.VideoRegionRestricted => VideoTexts.Failure(VideoFailure.RegionRestricted),
        PlaybackMessageKind.VideoMembersOnly => VideoTexts.Failure(VideoFailure.MembersOnly),
        PlaybackMessageKind.VideoNotOver => VideoTexts.Failure(VideoFailure.NotOver),
        PlaybackMessageKind.VideoRefused => VideoTexts.Failure(VideoFailure.Refused),
        PlaybackMessageKind.VideosOff => Strings.Playback_VideosOff,
        PlaybackMessageKind.RemoteLost => Format(Strings.Playback_RemoteLost, message.Title ?? ""),
        PlaybackMessageKind.RemoteReceives => Format(Strings.Playback_RemoteReceives, message.Title ?? ""),
        PlaybackMessageKind.RemoteLacks => Format(Strings.Playback_RemoteLacks, message.Title ?? ""),
        PlaybackMessageKind.RemoteFailed => Format(Strings.Playback_RemoteFailed, message.Title ?? ""),
        PlaybackMessageKind.RemoteOnly => Format(Strings.Playback_RemoteOnly, message.Title ?? ""),
        PlaybackMessageKind.RadioConsentRequired => RadioTexts.ConsentRequired,
        _ => throw new ArgumentOutOfRangeException(nameof(message))
    };

    public static string? Action(PlaybackMessage message) => message.Kind switch
    {
        PlaybackMessageKind.QueueFilesMissing => Strings.PlaybackRescan,
        PlaybackMessageKind.FileMissing or PlaybackMessageKind.DecodeFailed => Strings.PlaybackDetails,
        _ => message.UndoToken.HasValue ? Strings.Undo : null
    };

    private static string Format(string format, object argument) => Loc.Format(format, argument);
}
