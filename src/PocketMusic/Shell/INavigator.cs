namespace PocketMusic.Shell;

/// <summary>
/// Opens screens of objects in the stack of the current tab. A transition from «Сейчас играет» closes it first.
/// </summary>
public interface INavigator
{
    /// <summary>
    /// Tells whether a screen for the target exists (its change registered a page factory).
    /// </summary>
    /// <param name="target">
    /// The screen to open.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when <see cref="Open"/> would open a screen.
    /// </returns>
    bool CanOpen(NavRef target);

    /// <summary>
    /// Opens the screen in the stack of the current tab.
    /// </summary>
    /// <param name="target">
    /// The screen to open.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a screen was opened.
    /// </returns>
    bool Open(NavRef target);
}
