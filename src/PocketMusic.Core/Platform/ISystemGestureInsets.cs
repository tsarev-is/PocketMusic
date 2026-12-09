namespace PocketMusic.Core.Platform;

/// <summary>
/// Widths of the system gesture areas at the window edges, in device-independent pixels.
/// </summary>
/// <param name="Left">
/// The back gesture at the left edge.
/// </param>
/// <param name="Top">
/// The notification shade.
/// </param>
/// <param name="Right">
/// The back gesture at the right edge.
/// </param>
/// <param name="Bottom">
/// The home gesture.
/// </param>
public readonly record struct GestureInsets(double Left, double Top, double Right, double Bottom);

/// <summary>
/// Reads the system gesture areas (<c>WindowInsets.Type.systemGestures()</c> and <c>mandatorySystemGestures()</c>), which
/// Avalonia's <c>IInsetsManager</c> does not report.
/// </summary>
public interface ISystemGestureInsets
{
    /// <summary>
    /// Gets the current areas.
    /// </summary>
    GestureInsets Current { get; }

    /// <summary>
    /// Raised when the navigation mode, the back gesture sensitivity or the orientation changes the areas.
    /// </summary>
    event EventHandler? Changed;
}
