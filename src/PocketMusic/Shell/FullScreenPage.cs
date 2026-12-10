using Avalonia;
using Avalonia.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// Marks a page of a tab that takes the whole screen (the lyrics of a track opened from its menu or from a search result): while
/// it is on top, the shell hides the mini player and the tab bar, lets the page reach under the system bars and gives it the safe
/// area to keep its content in.
/// </summary>
public static class FullScreenPage
{
    /// <summary>
    /// Whether the page takes the whole screen.
    /// </summary>
    public static readonly AttachedProperty<bool> IsFullScreenProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsFullScreen", typeof(FullScreenPage));

    /// <summary>
    /// The safe area the shell gives a full-screen page on top; empty while the page is not on top.
    /// </summary>
    public static readonly AttachedProperty<Thickness> InsetsProperty =
        AvaloniaProperty.RegisterAttached<Control, Thickness>("Insets", typeof(FullScreenPage));

    /// <summary>
    /// Gets whether a page takes the whole screen.
    /// </summary>
    /// <param name="page">
    /// The page.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a full-screen page.
    /// </returns>
    public static bool GetIsFullScreen(Control page) => page.GetValue(IsFullScreenProperty);

    /// <summary>
    /// Sets whether a page takes the whole screen.
    /// </summary>
    /// <param name="page">
    /// The page.
    /// </param>
    /// <param name="value">
    /// Whether it does.
    /// </param>
    public static void SetIsFullScreen(Control page, bool value) => page.SetValue(IsFullScreenProperty, value);

    /// <summary>
    /// Gets the safe area of a full-screen page.
    /// </summary>
    /// <param name="page">
    /// The page.
    /// </param>
    /// <returns>
    /// The safe area.
    /// </returns>
    public static Thickness GetInsets(Control page) => page.GetValue(InsetsProperty);

    /// <summary>
    /// Sets the safe area of a full-screen page.
    /// </summary>
    /// <param name="page">
    /// The page.
    /// </param>
    /// <param name="value">
    /// The safe area.
    /// </param>
    public static void SetInsets(Control page, Thickness value) => page.SetValue(InsetsProperty, value);
}
