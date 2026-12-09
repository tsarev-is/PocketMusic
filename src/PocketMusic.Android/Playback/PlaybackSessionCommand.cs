namespace PocketMusic.Android.Playback;

internal enum PlaybackSessionCommand
{
    Restore, PlayContext, ReplaceQueue, PlayNext, AddToEnd, Remove, MoveUp, MoveDown, Move, Clear,
    JumpTo, Loudness, Sleep, OutputSwitcher, Undo, SavePlaylist, Rescan, Reset,
#if DEBUG
    DebugTimer, DebugCapture, DebugRepeat, DebugJournalCheckPause
#endif
}
