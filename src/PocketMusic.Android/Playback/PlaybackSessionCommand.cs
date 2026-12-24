using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;

namespace PocketMusic.Android.Playback;

internal enum PlaybackSessionCommand
{
    Restore, PlayContext, ReplaceQueue, PlayNext, AddToEnd, Remove, MoveUp, MoveDown, Move, Clear,
    JumpTo, SkipForReaction, Loudness, Sleep, OutputSwitcher, Undo, SavePlaylist, Rescan, Reset, TakeOver,
    Refill, Autoplay, StartPreview, ReplacePreview, EndPreview, WidgetPrevious, WidgetNext, StartEpisode, EpisodeSpeed, ResetEpisode, StartRadio, EndRadio, RadioNext, RadioPrevious, GoOn, Rest,
#if DEBUG
    DebugTimer, DebugCapture, DebugRepeat, DebugJournalCheckPause
#endif
}

internal static class PlaybackSelections
{
    internal static CancellationToken BeginSelection(this PlaybackSessionCommand command, CarRequests requests)
    {
        if (command == PlaybackSessionCommand.StartPreview || IsStart(command))
            return requests.Begin().Token;
        if (command is PlaybackSessionCommand.Reset or PlaybackSessionCommand.GoOn)
            requests.Supersede();
        return default;
    }

    // Called at the press, before the command is on its way. A preview takes its number itself, and so does a queue whose list is read first.
    internal static void Choose(this PlaybackSessionCommand command, PlaybackChoices choices, long? choice = null)
    {
        if (choice is null && (IsStart(command) || command is PlaybackSessionCommand.Reset or PlaybackSessionCommand.GoOn))
            choices.Take();
    }

    private static bool IsStart(PlaybackSessionCommand command) => command is PlaybackSessionCommand.PlayContext or PlaybackSessionCommand.ReplaceQueue
        or PlaybackSessionCommand.JumpTo or PlaybackSessionCommand.StartRadio or PlaybackSessionCommand.StartEpisode;
}
