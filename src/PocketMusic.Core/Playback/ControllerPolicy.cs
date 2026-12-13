namespace PocketMusic.Core.Playback;

/// <summary>
/// Grants transport to every controller, the tree of the collection to Android Auto and the system, and queue editing to the owner app.
/// </summary>
public static class ControllerPolicy
{
    /// <summary>
    /// The package of Android Auto.
    /// </summary>
    public const string AndroidAutoPackage = "com.google.android.projection.gearhead";

    /// <summary>
    /// Tells who a controller is.
    /// </summary>
    /// <param name="ownApp">
    /// Whether it has the package and the UID of this app.
    /// </param>
    /// <param name="notification">
    /// Whether it is the controller of the media notification.
    /// </param>
    /// <param name="package">
    /// Its package.
    /// </param>
    /// <param name="packageVerified">
    /// Whether the system confirmed the package; otherwise any app could name itself Android Auto.
    /// </param>
    /// <param name="trusted">
    /// Whether Android trusts it with media control. That alone also covers any app the owner gave access to the notifications.
    /// </param>
    /// <param name="system">
    /// Whether it holds a permission that only parts of the system get.
    /// </param>
    /// <returns>
    /// The kind.
    /// </returns>
    public static ControllerKind Identify(bool ownApp, bool notification, string? package, bool packageVerified, bool trusted, bool system) =>
        notification ? ControllerKind.Notification
        : ownApp ? ControllerKind.OwnApp
        : package == AndroidAutoPackage && packageVerified ? ControllerKind.AndroidAuto
        : trusted && system && packageVerified ? ControllerKind.System
        : ControllerKind.Stranger;

    /// <summary>
    /// What a controller may do.
    /// </summary>
    /// <param name="kind">
    /// The controller.
    /// </param>
    /// <returns>
    /// The commands.
    /// </returns>
    public static ControllerCommands For(ControllerKind kind)
    {
        const ControllerCommands transport = ControllerCommands.Read | ControllerCommands.Transport | ControllerCommands.ShuffleAndRepeat;
        const ControllerCommands car = transport | ControllerCommands.Browse | ControllerCommands.PlayItems | ControllerCommands.Favorite;
        return kind switch
        {
            ControllerKind.OwnApp => car | ControllerCommands.EditQueue | ControllerCommands.AppCommands,
            ControllerKind.AndroidAuto or ControllerKind.System => car,
            ControllerKind.Notification => transport | ControllerCommands.PlayItems | ControllerCommands.Favorite,
            _ => transport,
        };
    }
}
