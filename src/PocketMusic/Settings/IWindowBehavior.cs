namespace PocketMusic.Settings;

/// <summary>
/// What the window of a computer does when it is closed, and whether the app starts with the system.
/// </summary>
public interface IWindowBehavior
{
    /// <summary>
    /// Gets or sets a value indicating whether a closed window leaves the app running in the tray.
    /// </summary>
    bool StaysInTray { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the icon in the tray has one color, as those of the system, instead of the colors of the app.
    /// </summary>
    bool HasPlainTrayIcon { get; set; }

    /// <summary>
    /// Gets a value indicating whether the app starts in the tray when the owner signs in.
    /// </summary>
    bool StartsWithSystem { get; }

    /// <summary>
    /// Lets the app start with the system, or not any more.
    /// </summary>
    /// <param name="starts">
    /// Whether it starts.
    /// </param>
    /// <returns>
    /// Whether the system took it.
    /// </returns>
    bool StartWithSystem(bool starts);
}
