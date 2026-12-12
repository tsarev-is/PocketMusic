using System.Globalization;
using PocketMusic.Core.Playback;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

public static class PlaybackTexts
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public static string Channel => Strings.PlaybackChannel;

    public static string Loudness(LoudnessInfo info) => info.Basis switch
    {
        LoudnessBasis.Album => Strings.PlaybackLoudnessAlbum,
        LoudnessBasis.Track => Strings.PlaybackLoudnessTrack,
        LoudnessBasis.Off => Strings.PlaybackLoudnessOff,
        LoudnessBasis.Unavailable => Strings.PlaybackLoudnessUnavailable,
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
        PlaybackMessageKind.EpisodeOffline => "Нет сети, попробуйте включить эпизод позже",
        PlaybackMessageKind.NetworkTracksOffline => NetworkTrackTexts.Offline,
        PlaybackMessageKind.EpisodeFailed => "Не удалось воспроизвести эпизод",
        PlaybackMessageKind.RadioConsentRequired => RadioTexts.ConsentRequired,
        _ => throw new ArgumentOutOfRangeException(nameof(message))
    };

    public static string? Action(PlaybackMessage message) => message.Kind switch
    {
        PlaybackMessageKind.QueueFilesMissing => Strings.PlaybackRescan,
        PlaybackMessageKind.FileMissing or PlaybackMessageKind.DecodeFailed => Strings.PlaybackDetails,
        _ => message.UndoToken.HasValue ? Strings.Undo : null
    };

    private static string Format(string format, object argument) => string.Format(Russian, format, argument);
}
