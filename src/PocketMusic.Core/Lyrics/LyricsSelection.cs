namespace PocketMusic.Core.Lyrics;

/// <summary>
/// A run of up to five neighbouring lyrics lines chosen to share: a long press starts it, touches extend or shrink it.
/// </summary>
public sealed class LyricsSelection
{
    /// <summary>
    /// The most lines one selection holds.
    /// </summary>
    public const int MaxLines = 5;

    /// <summary>
    /// Gets the first selected line, or -1 when nothing is selected.
    /// </summary>
    public int First { get; private set; } = -1;

    /// <summary>
    /// Gets the last selected line, or -1 when nothing is selected.
    /// </summary>
    public int Last { get; private set; } = -1;

    /// <summary>
    /// Gets whether a selection is active.
    /// </summary>
    public bool IsActive => First >= 0;

    /// <summary>
    /// Gets the number of selected lines.
    /// </summary>
    public int Count => IsActive ? Last - First + 1 : 0;

    /// <summary>
    /// Starts a selection at a line (a long press).
    /// </summary>
    /// <param name="index">
    /// Line index.
    /// </param>
    public void Start(int index)
    {
        First = Last = index;
    }

    /// <summary>
    /// Extends the selection to a line, if the result stays within <see cref="MaxLines"/>.
    /// </summary>
    /// <param name="index">
    /// Line index.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the line is now selected.
    /// </returns>
    public bool ExtendTo(int index)
    {
        if (!IsActive)
        {
            Start(index);
            return true;
        }

        var first = Math.Min(First, index);
        var last = Math.Max(Last, index);
        if (last - first + 1 > MaxLines)
        {
            return false;
        }

        First = first;
        Last = last;
        return true;
    }

    /// <summary>
    /// Tells whether a line is selected.
    /// </summary>
    /// <param name="index">
    /// Line index.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a selected line.
    /// </returns>
    public bool Contains(int index)
    {
        return IsActive && index >= First && index <= Last;
    }

    /// <summary>
    /// Ends the selection.
    /// </summary>
    public void Clear()
    {
        First = Last = -1;
    }
}
