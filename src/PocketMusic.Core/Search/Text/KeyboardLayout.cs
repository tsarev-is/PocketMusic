namespace PocketMusic.Core.Search.Text;

/// <summary>
/// Layout correction ЙЦУКЕН ↔ QWERTY for queries typed with the wrong layout active.
/// </summary>
public static class KeyboardLayout
{
    private const string Russian = "ёйцукенгшщзхъфывапролджэячсмитьбю";
    private const string English = "`qwertyuiop[]asdfghjkl;'zxcvbnm,.";

    /// <summary>
    /// Shortest query (without spaces) that is corrected.
    /// </summary>
    public const int MinimumLength = 3;

    /// <summary>
    /// Tries to read a query in the other layout.
    /// </summary>
    /// <param name="query">
    /// The query as typed.
    /// </param>
    /// <param name="converted">
    /// The query as it would read in the other layout, lower case, when the method returns <see langword="true"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the whole query is in one alphabet and consists of letters after the replacement.
    /// </returns>
    public static bool TryConvert(string? query, out string converted)
    {
        converted = "";
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        var lower = query.Trim().ToLowerInvariant();
        string from;
        string to;
        var letters = 0;
        var first = lower.FirstOrDefault(c => c != ' ');
        if (Russian.Contains(first))
        {
            (from, to) = (Russian, English);
        }
        else if (English.Contains(first))
        {
            (from, to) = (English, Russian);
        }
        else
        {
            return false;
        }

        var result = new char[lower.Length];
        for (var i = 0; i < lower.Length; i++)
        {
            var c = lower[i];
            if (c == ' ')
            {
                result[i] = c;
                continue;
            }

            var index = from.IndexOf(c);
            if (index < 0 || !char.IsLetter(to[index]))
            {
                return false;
            }

            result[i] = to[index];
            letters++;
        }

        if (letters < MinimumLength)
        {
            return false;
        }

        converted = new string(result);
        return true;
    }
}
