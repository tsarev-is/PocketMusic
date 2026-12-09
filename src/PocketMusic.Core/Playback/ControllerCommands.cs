namespace PocketMusic.Core.Playback;

/// <summary>
/// Groups of playback commands granted to media controllers.
/// </summary>
[Flags]
public enum ControllerCommands
{
    Read = 1, Transport = 2, ShuffleAndRepeat = 4, EditQueue = 8, AppCommands = 16
}
