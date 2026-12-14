namespace PocketMusic.Core.Search.Text;

/// <summary>
/// Counts the typing errors between two words: a missing, extra or wrong letter and two letters in the wrong order are one each.
/// </summary>
public static class EditDistance
{
    /// <summary>
    /// Tells whether two words are at most so many typing errors apart.
    /// </summary>
    /// <param name="a">
    /// The first word.
    /// </param>
    /// <param name="b">
    /// The second word.
    /// </param>
    /// <param name="errors">
    /// The most errors.
    /// </param>
    /// <returns>
    /// Whether the words are that close.
    /// </returns>
    public static bool IsWithin(string a, string b, int errors)
    {
        if (Math.Abs(a.Length - b.Length) > errors)
        {
            return false;
        }

        // The three last rows of the table: two letters in the wrong order look two rows back.
        var width = b.Length + 1;
        Span<int> cells = width <= 64 ? stackalloc int[3 * width] : new int[3 * width];
        var before = cells[..width];
        var previous = cells.Slice(width, width);
        var current = cells.Slice(2 * width, width);
        for (var j = 0; j < width; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var least = i;
            for (var j = 1; j < width; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                var value = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    value = Math.Min(value, before[j - 2] + 1);
                }

                current[j] = value;
                least = Math.Min(least, value);
            }

            if (least > errors)
            {
                return false;
            }

            var oldest = before;
            before = previous;
            previous = current;
            current = oldest;
        }

        return previous[b.Length] <= errors;
    }
}
