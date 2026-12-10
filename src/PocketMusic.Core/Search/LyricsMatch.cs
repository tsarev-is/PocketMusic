namespace PocketMusic.Core.Search;

/// <summary>
/// Finds the matched words of a line of lyrics in the line as it is written. The index holds the normalised line;
/// <c>highlight()</c> marks the matched words there, and the marks are carried over to the written line word by word.
/// </summary>
internal static class LyricsMatch
{
    /// <summary>
    /// The character <c>highlight()</c> puts before a match.
    /// </summary>
    public const char Open = '\u0001';

    /// <summary>
    /// The character <c>highlight()</c> puts after a match.
    /// </summary>
    public const char Close = '\u0002';

    /// <summary>
    /// Carries the marks of a normalised line over to the line as it is written.
    /// </summary>
    /// <param name="written">
    /// The line of the lyrics as the lyrics screen shows it.
    /// </param>
    /// <param name="marked">
    /// The same line as the index holds it, with the matches marked.
    /// </param>
    /// <returns>
    /// The matched parts of <paramref name="written"/>; empty when the two lines do not split into the same words.
    /// </returns>
    public static IReadOnlyList<TextRange> Ranges(string written, string marked) => Ranges(written, MatchedWords(marked));

    // The numbers of the words of a normalised line that stand inside the marks.
    private static List<int> MatchedWords(string line)
    {
        var matched = new List<int>();
        var word = -1;
        var inWord = false;
        var inside = false;
        foreach (var c in line)
        {
            switch (c)
            {
                case Open:
                    inside = true;
                    break;
                case Close:
                    inside = false;
                    break;
                case ' ':
                    inWord = false;
                    break;
                default:
                    if (!inWord)
                    {
                        inWord = true;
                        word++;
                        if (inside)
                        {
                            matched.Add(word);
                        }
                    }

                    break;
            }
        }

        return matched;
    }

    // The same words in the written line: letters and digits make a word, an apostrophe between letters and a quotation mark stay
    // inside it, everything else parts words, as in TextNormalizer.
    private static IReadOnlyList<TextRange> Ranges(string text, List<int> matched)
    {
        if (matched.Count == 0)
        {
            return [];
        }

        var words = new List<(int Start, int End)>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var inWord = i < text.Length && (char.IsLetterOrDigit(text[i]) || IsMark(text[i])
                || (start >= 0 && IsJoiner(text[i]) && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1])));
            if (inWord && start < 0)
            {
                start = i;
            }
            else if (!inWord && start >= 0)
            {
                words.Add((start, i));
                start = -1;
            }
        }

        if (matched[^1] >= words.Count)
        {
            // The written line does not split the way the normalised one does: the line is shown without marks.
            return [];
        }

        var ranges = new List<TextRange>();
        foreach (var index in matched)
        {
            var (from, to) = words[index];
            if (ranges.Count > 0 && matched.Contains(index - 1) && ranges[^1] is var last)
            {
                // Neighbouring words make one run, with the space between them.
                ranges[^1] = new TextRange(last.Start, to - last.Start);
            }
            else
            {
                ranges.Add(new TextRange(from, to - from));
            }
        }

        return ranges;
    }

    private static bool IsJoiner(char c) => c is '\'' or '’' or '‘' or '`' or '´' or '"' or '«' or '»' or '“' or '”' or '„';

    private static bool IsMark(char c) =>
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark;
}
