namespace PocketMusic.Core.Presentation;

/// <summary>
/// The direction selected by the first deliberate movement of a swipe.
/// </summary>
public enum SwipeDirection
{
    /// <summary>
    /// The pointer has yet to travel far enough to choose a direction.
    /// </summary>
    Pending,

    /// <summary>
    /// The movement is predominantly horizontal.
    /// </summary>
    Horizontal,

    /// <summary>
    /// The movement is predominantly downward.
    /// </summary>
    Down,

    /// <summary>
    /// The movement is upward or diagonal.
    /// </summary>
    Other,
}

/// <summary>
/// Chooses the direction shared by horizontal and downward player gestures.
/// </summary>
public static class SwipeDirectionLock
{
    /// <summary>
    /// The distance in device-independent units at which the direction is chosen.
    /// </summary>
    public const int Distance = 16;

    /// <summary>
    /// Classifies the displacement from the starting point.
    /// </summary>
    /// <param name="x">
    /// The horizontal displacement.
    /// </param>
    /// <param name="y">
    /// The vertical displacement, positive downward.
    /// </param>
    /// <returns>
    /// The direction or <see cref="SwipeDirection.Pending"/> within the threshold.
    /// </returns>
    public static SwipeDirection Decide(double x, double y)
    {
        if (x * x + y * y < Distance * Distance) return SwipeDirection.Pending;
        if (Math.Abs(x) >= 2 * Math.Abs(y)) return SwipeDirection.Horizontal;
        return y >= 2 * Math.Abs(x) ? SwipeDirection.Down : SwipeDirection.Other;
    }
}
