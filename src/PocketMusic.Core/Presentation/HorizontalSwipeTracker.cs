using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// Locks the gesture direction and recognizes a rightward queue gesture.
/// </summary>
public sealed class HorizontalSwipeTracker
{
    private enum Phase { Idle, Pending, Horizontal }
    private Phase phase;
    private double startX, startY, width;
    private bool confirmed;

    /// <summary>
    /// Gets the horizontal reveal distance in device-independent pixels.
    /// </summary>
    public double Offset { get; private set; }

    /// <summary>
    /// Indicates whether pointer movement has locked to a horizontal swipe.
    /// </summary>
    public bool Horizontal => phase == Phase.Horizontal;

    /// <summary>
    /// Indicates whether release at this point would enqueue the track.
    /// </summary>
    public bool BeyondThreshold => Horizontal && Offset >= .35 * width;

    /// <summary>
    /// Begins tracking unless the row is empty or the pointer is in an excluded area.
    /// </summary>
    public void Start(double x, double y, double rowWidth, IGestureExclusion? excluded = null)
    {
        Cancel();
        if (rowWidth <= 0 || excluded?.Contains(x, y) == true) return;
        startX = x; startY = y; width = rowWidth;
        phase = Phase.Pending;
    }

    /// <summary>
    /// Returns true on the first crossing of the queue threshold.
    /// </summary>
    public bool Move(double x, double y)
    {
        double dx = x - startX, dy = y - startY;
        if (phase == Phase.Pending && dx * dx + dy * dy >= 256)
            phase = dx > 0 && dx >= 2 * Math.Abs(dy) ? Phase.Horizontal : Phase.Idle;
        if (!Horizontal) return false;
        Offset = Math.Clamp(dx, 0, width);
        if (!BeyondThreshold || confirmed) return false;
        confirmed = true;
        return true;
    }

    /// <summary>
    /// Ends tracking and reports whether the release commits the queue action.
    /// </summary>
    public bool Release()
    {
        bool trigger = BeyondThreshold;
        Cancel();
        return trigger;
    }

    /// <summary>
    /// Clears the reveal and discards the gesture.
    /// </summary>
    public void Cancel() { phase = Phase.Idle; confirmed = false; Offset = 0; }
}
