using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// Keeps the app's horizontal swipes out of the system gesture areas: a swipe that starts there belongs to the system.
/// </summary>
/// <param name="insets">
/// The system gesture areas.
/// </param>
/// <param name="window">
/// The size of the window, in device-independent pixels.
/// </param>
public sealed class SystemGestureExclusion(ISystemGestureInsets insets, Func<(double Width, double Height)> window) : IGestureExclusion
{
    /// <inheritdoc />
    public bool Contains(double x, double y)
    {
        var areas = insets.Current;
        var (width, height) = window();
        return x < areas.Left || x > width - areas.Right || y < areas.Top || y > height - areas.Bottom;
    }
}
