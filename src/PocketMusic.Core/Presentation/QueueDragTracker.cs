namespace PocketMusic.Core.Presentation;

/// <summary>
/// Follows a queue row dragged by its handle: which row it would land on, a tick for every neighbour it passes, and nothing on a
/// cancel.
/// </summary>
public sealed class QueueDragTracker
{
    private double startY, rowHeight;
    private int count;

    /// <summary>
    /// Gets the index the row started from, or -1 when no row is dragged.
    /// </summary>
    public int From { get; private set; } = -1;

    /// <summary>
    /// Gets the index the row would land on.
    /// </summary>
    public int Target { get; private set; } = -1;

    /// <summary>
    /// Gets whether a row is dragged.
    /// </summary>
    public bool Active => From >= 0;

    /// <summary>
    /// Gets the vertical offset of the dragged row, in dp.
    /// </summary>
    public double Offset { get; private set; }

    /// <summary>
    /// Picks a row up by its handle.
    /// </summary>
    /// <param name="index">
    /// Index of the row among the movable rows.
    /// </param>
    /// <param name="y">
    /// Pointer position, in dp.
    /// </param>
    /// <param name="height">
    /// Height of a row, in dp.
    /// </param>
    /// <param name="rows">
    /// Number of movable rows.
    /// </param>
    public void Start(int index, double y, double height, int rows)
    {
        From = Target = index;
        startY = y;
        rowHeight = Math.Max(1, height);
        count = rows;
        Offset = 0;
    }

    /// <summary>
    /// Follows the pointer.
    /// </summary>
    /// <param name="y">
    /// Pointer position, in dp.
    /// </param>
    /// <returns>
    /// The number of neighbours passed since the last call (each gets a tick).
    /// </returns>
    public int Move(double y)
    {
        if (!Active)
        {
            return 0;
        }

        Offset = y - startY;
        var target = Math.Clamp(From + (int)Math.Round(Offset / rowHeight, MidpointRounding.AwayFromZero), 0, count - 1);
        var passed = Math.Abs(target - Target);
        Target = target;
        return passed;
    }

    /// <summary>
    /// Shifts the drag by an auto-scroll of the list.
    /// </summary>
    /// <param name="delta">
    /// How far the list scrolled, in dp.
    /// </param>
    public void Scrolled(double delta)
    {
        startY -= delta;
    }

    /// <summary>
    /// Drops the row.
    /// </summary>
    /// <returns>
    /// The move, or <see langword="null"/> when the row is back where it was.
    /// </returns>
    public (int From, int To)? Release()
    {
        var result = Active && Target != From ? (From, Target) : ((int, int)?)null;
        Cancel();
        return result;
    }

    /// <summary>
    /// Drops the drag without a move (lost capture, a call).
    /// </summary>
    public void Cancel()
    {
        From = Target = -1;
        Offset = 0;
    }

    /// <summary>
    /// Speed of the auto-scroll near an edge of the list: it grows as the pointer comes closer to the edge.
    /// </summary>
    /// <param name="y">
    /// Pointer position in the list, in dp.
    /// </param>
    /// <param name="height">
    /// Height of the visible list, in dp.
    /// </param>
    /// <param name="edge">
    /// Height of the zone at each edge, in dp.
    /// </param>
    /// <param name="maxSpeed">
    /// Speed at the very edge, in dp per second.
    /// </param>
    /// <returns>
    /// Negative upwards, positive downwards, zero outside the zones.
    /// </returns>
    public static double AutoScrollSpeed(double y, double height, double edge = 64, double maxSpeed = 1200)
    {
        if (y < edge)
        {
            return -maxSpeed * Math.Clamp((edge - y) / edge, 0, 1);
        }

        if (y > height - edge)
        {
            return maxSpeed * Math.Clamp((y - (height - edge)) / edge, 0, 1);
        }

        return 0;
    }
}
