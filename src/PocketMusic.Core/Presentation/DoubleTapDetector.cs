namespace PocketMusic.Core.Presentation;

/// <summary>
/// Recognizes a double tap by the interval and the distance between two taps. A single tap is never delayed: the detector only
/// reports the second tap of a pair.
/// </summary>
/// <param name="interval">
/// The longest pause between the two taps (the system double-tap timeout).
/// </param>
/// <param name="slop">
/// The largest distance between the two taps in dp.
/// </param>
public sealed class DoubleTapDetector(TimeSpan interval, double slop = 24)
{
    private TimeSpan? lastTime;
    private double lastX, lastY;

    /// <summary>
    /// Registers a tap and reports whether it completes a double tap.
    /// </summary>
    /// <param name="x">
    /// Horizontal position of the tap in dp.
    /// </param>
    /// <param name="y">
    /// Vertical position of the tap in dp.
    /// </param>
    /// <param name="now">
    /// Time of the tap.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the second tap of a pair; the next tap then starts a new pair.
    /// </returns>
    public bool Tap(double x, double y, TimeSpan now)
    {
        if (lastTime is { } previous && now - previous <= interval && Math.Pow(x - lastX, 2) + Math.Pow(y - lastY, 2) <= slop * slop)
        {
            lastTime = null;
            return true;
        }

        lastTime = now;
        lastX = x;
        lastY = y;
        return false;
    }

    /// <summary>
    /// Forgets the pending first tap.
    /// </summary>
    public void Reset()
    {
        lastTime = null;
    }
}
