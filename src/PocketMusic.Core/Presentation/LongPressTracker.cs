namespace PocketMusic.Core.Presentation;

/// <summary>
/// Recognizes one stationary hold using elapsed time and pointer displacement.
/// </summary>
public sealed class LongPressTracker(TimeSpan timeout)
{
    private double startX, startY;
    private TimeSpan due;

    /// <summary>
    /// Indicates whether the current hold can still trigger.
    /// </summary>
    public bool Pending { get; private set; }

    /// <summary>
    /// Begins timing a hold at the supplied pointer coordinates.
    /// </summary>
    public void Start(double x, double y, TimeSpan now)
    {
        startX = x; startY = y; due = now + timeout; Pending = true;
    }

    /// <summary>
    /// Cancels recognition when movement exceeds the allowed displacement.
    /// </summary>
    public void Move(double x, double y)
    {
        if (Math.Pow(x - startX, 2) + Math.Pow(y - startY, 2) > 64) Cancel();
    }

    /// <summary>
    /// Returns true once when a stationary hold reaches the configured timeout.
    /// </summary>
    public bool Poll(TimeSpan now)
    {
        if (!Pending || now < due) return false;
        Cancel();
        return true;
    }

    /// <summary>
    /// Discards the current hold.
    /// </summary>
    public void Cancel() => Pending = false;
}
