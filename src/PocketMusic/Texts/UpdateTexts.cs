using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the notification of a new version of the app.
/// </summary>
public static class UpdateTexts
{
    /// <summary>
    /// The title of the notification.
    /// </summary>
    public static string Title => Strings.Updates_Title;

    /// <summary>
    /// The name of the channel in the system settings.
    /// </summary>
    public static string Channel => Strings.Updates_Channel;

    /// <summary>
    /// The description of the channel.
    /// </summary>
    public static string ChannelDescription => Strings.Updates_ChannelDescription;

    /// <summary>
    /// The text of the notification.
    /// </summary>
    /// <param name="version">
    /// The downloaded version.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Downloaded(string version) => Loc.Format(Strings.Updates_NotificationText, version);
}
