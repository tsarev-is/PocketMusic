using PocketMusic.Core.Playback.Car;

namespace PocketMusic.Android.Playback;

internal enum PlaybackSessionCommand
{
    Restore, PlayContext, ReplaceQueue, PlayNext, AddToEnd, Remove, MoveUp, MoveDown, Move, Clear,
    JumpTo, SkipForReaction, Loudness, Sleep, OutputSwitcher, Undo, SavePlaylist, Rescan, Reset,
    Refill, Autoplay, StartPreview, ReplacePreview, EndPreview, WidgetPrevious, WidgetNext, StartEpisode, EpisodeSpeed, ResetEpisode, StartRadio, EndRadio, RadioNext, RadioPrevious,
#if DEBUG
    DebugTimer, DebugCapture, DebugRepeat, DebugJournalCheckPause
#endif
}

internal static class PlaybackSelections
{
    internal static CancellationToken BeginSelection(this PlaybackSessionCommand command, CarRequests requests)
    {
        if (command is PlaybackSessionCommand.PlayContext or PlaybackSessionCommand.ReplaceQueue or PlaybackSessionCommand.JumpTo
            or PlaybackSessionCommand.StartPreview or PlaybackSessionCommand.StartRadio or PlaybackSessionCommand.StartEpisode)
            return requests.Begin().Token;
        if (command == PlaybackSessionCommand.Reset)
            requests.Supersede();
        return default;
    }
}
