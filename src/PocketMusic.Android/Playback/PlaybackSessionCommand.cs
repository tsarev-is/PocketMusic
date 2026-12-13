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
