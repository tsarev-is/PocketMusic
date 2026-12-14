using Avalonia.Controls;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// The areas at the edges of the window that belong to the gestures of the system. A swipe asks with a point of the window, not of its row.
/// </summary>
/// <param name="control">
/// Any control of the window.
/// </param>
/// <param name="insets">
/// The sizes of the areas.
/// </param>
internal sealed class WindowGestureZone(Control control, ISystemGestureInsets insets) : IGestureExclusion
{
    private readonly SystemGestureExclusion _zone = new(insets, () => TopLevel.GetTopLevel(control) is { } window
        ? (window.ClientSize.Width, window.ClientSize.Height) : (control.Bounds.Width, control.Bounds.Height));

    /// <summary>
    /// Creates the zone when the host knows the areas of the system.
    /// </summary>
    internal static WindowGestureZone? Of(Control control) =>
        Ui.Service<ISystemGestureInsets>() is { } insets ? new(control, insets) : null;

    /// <inheritdoc />
    public bool Contains(double x, double y) => _zone.Contains(x, y);
}
