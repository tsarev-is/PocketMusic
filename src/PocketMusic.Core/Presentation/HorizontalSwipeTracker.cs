using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// Locks the gesture direction and recognizes a swipe to the sides the row has an action for.
/// </summary>
public sealed class HorizontalSwipeTracker
{
    private enum Phase { Idle, Pending, Horizontal }
    private Phase phase;
    private double startX, startY, width;
    private bool confirmed, right, left;

    /// <summary>
    /// Gets the horizontal reveal distance in device-independent pixels, negative for a swipe to the left.
    /// </summary>
    public double Offset { get; private set; }

    /// <summary>
    /// Indicates whether pointer movement has locked to a horizontal swipe.
    /// </summary>
    public bool Horizontal => phase == Phase.Horizontal;

    /// <summary>
    /// Indicates whether release at this point would run the action of that side.
    /// </summary>
    public bool BeyondThreshold => Horizontal && Math.Abs(Offset) >= .35 * width;

    /// <summary>
    /// Begins tracking unless the row is empty or the pointer is in an excluded area.
    /// </summary>
    /// <param name="x">
    /// Where the finger came down.
    /// </param>
    /// <param name="y">
    /// Where the finger came down.
    /// </param>
    /// <param name="rowWidth">
    /// The width of the row.
    /// </param>
    /// <param name="excluded">
    /// The areas a swipe does not begin in.
    /// </param>
    /// <param name="toRight">
    /// Whether the row has an action for a swipe to the right.
    /// </param>
    /// <param name="toLeft">
    /// Whether the row has an action for a swipe to the left.
    /// </param>
    public void Start(double x, double y, double rowWidth, IGestureExclusion? excluded = null, bool toRight = true, bool toLeft = false)
    {
        Cancel();
        right = toRight;
        left = toLeft;
        if (rowWidth <= 0 || excluded?.Contains(x, y) == true) return;
        startX = x; startY = y; width = rowWidth;
        phase = Phase.Pending;
    }

    /// <summary>
    /// Returns true on the first crossing of the threshold.
    /// </summary>
    public bool Move(double x, double y)
    {
        double dx = x - startX, dy = y - startY;
        if (phase == Phase.Pending && dx * dx + dy * dy >= 256)
        {
            // The side is locked with the direction: a finger that goes back only closes the hint.
            right &= dx > 0;
            left &= dx < 0;
            phase = (right || left) && Math.Abs(dx) >= 2 * Math.Abs(dy) ? Phase.Horizontal : Phase.Idle;
        }

        if (!Horizontal) return false;
        Offset = Math.Clamp(dx, left ? -width : 0, right ? width : 0);
        if (!BeyondThreshold || confirmed) return false;
        confirmed = true;
        return true;
    }

    /// <summary>
    /// Ends tracking and reports whether the release commits the action.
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
