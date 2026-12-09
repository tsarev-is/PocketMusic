namespace PocketMusic.Core.Playback;

/// <summary>
/// Grants transport to controllers and queue editing to the owner app.
/// </summary>
public static class ControllerPolicy
{
    public static ControllerCommands For(bool ownApp) => ControllerCommands.Read | ControllerCommands.Transport |
        ControllerCommands.ShuffleAndRepeat | (ownApp ? ControllerCommands.EditQueue | ControllerCommands.AppCommands : 0);
}
