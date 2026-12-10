namespace PocketMusic.Core.Lyrics;

/// <summary>
/// A run of up to five neighbouring lyrics lines chosen to share: a long press starts it, touches extend or shrink it. The empty
/// lines between verses inside the run go along but are not counted: «Выбрано 3» is three lines of words.
/// </summary>
/// <param name="counts">
/// Tells whether a line counts (has words); every line counts when <see langword="null"/>.
/// </param>
public sealed class LyricsSelection(Func<int, bool>? counts = null)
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
    /// Gets the number of selected lines with words.
    /// </summary>
    public int Count => IsActive ? Counted(First, Last) : 0;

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
        if (Counted(first, last) > MaxLines)
        {
            return false;
        }

        First = first;
        Last = last;
        return true;
    }

    /// <summary>
    /// A touch on a line while lines are being selected: a line outside the run joins it (with the lines between), the first or the
    /// last line of the run leaves it, a line in the middle stays.
    /// </summary>
    /// <param name="index">
    /// Line index.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the line would make the run longer than <see cref="MaxLines"/>; nothing changes then.
    /// </returns>
    public bool Touch(int index)
    {
        if (!Contains(index))
        {
            return ExtendTo(index);
        }

        if (First == Last)
        {
            Clear();
        }
        else if (index == First)
        {
            // The edge moves past the empty lines it uncovers: a run never starts or ends on one.
            do
            {
                First++;
            }
            while (First < Last && !Counts(First));
        }
        else if (index == Last)
        {
            do
            {
                Last--;
            }
            while (Last > First && !Counts(Last));
        }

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

    private bool Counts(int index) => counts?.Invoke(index) ?? true;

    private int Counted(int first, int last)
    {
        var count = 0;
        for (var i = first; i <= last; i++)
        {
            if (Counts(i))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Ends the selection.
    /// </summary>
    public void Clear()
    {
        First = Last = -1;
    }
}
