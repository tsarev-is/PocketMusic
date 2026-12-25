using Avalonia.Input;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Tells the gestures of a finger from the work of a mouse.
/// </summary>
internal static class Touch
{
    /// <summary>
    /// Whether swipes and long presses belong to this pointer. On a computer a mouse has its wheel, its right button and the
    /// buttons under it: a drag of it is no swipe. A touch screen of a computer keeps the gestures.
    /// </summary>
    /// <param name="e">
    /// The event of the pointer.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it does.
    /// </returns>
    internal static bool Is(PointerEventArgs e) => HostFeatures.Current.IsPhone || e.Pointer.Type != PointerType.Mouse;
}
