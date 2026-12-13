namespace PocketMusic.Core.Playback;

/// <summary>
/// Who controls the playback.
/// </summary>
public enum ControllerKind
{
    /// <summary>
    /// Any other app.
    /// </summary>
    Stranger,

    /// <summary>
    /// The interface of this app.
    /// </summary>
    OwnApp,

    /// <summary>
    /// The media notification. Its commands are also the ones the platform session announces to the system and to Android Auto.
    /// </summary>
    Notification,

    /// <summary>
    /// Android Auto on the phone.
    /// </summary>
    AndroidAuto,

    /// <summary>
    /// A part of the system that controls media. An app with access to the notifications is trusted too, but stays a <see cref="Stranger"/>.
    /// </summary>
    System,
}
