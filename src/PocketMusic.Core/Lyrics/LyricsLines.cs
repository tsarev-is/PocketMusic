using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Lyrics;

/// <summary>
/// A line of lyrics as the lyrics screen and the search show it.
/// </summary>
/// <param name="Time">
/// When the line starts; <see langword="null"/> for a line of plain lyrics.
/// </param>
/// <param name="Text">
/// The words of the line.
/// </param>
public sealed record LyricsLine(TimeSpan? Time, string Text);

/// <summary>
/// Splits lyrics into lines. The lyrics screen and the search index split the same way, so the number of a line found by the search
/// is the number of the line on the screen, and its time mark is the place «Играть с этой строки» starts from.
/// </summary>
public static class LyricsLines
{
    /// <summary>
    /// Splits lyrics into lines: the timed lines of synchronized lyrics, or the lines of the plain text.
    /// </summary>
    /// <param name="text">
    /// The lyrics.
    /// </param>
    /// <returns>
    /// The lines in order; empty without lyrics.
    /// </returns>
    public static IReadOnlyList<LyricsLine> From(LyricsText? text)
    {
        if (text is null || !text.Exists)
        {
            return [];
        }

        if (text.IsSynced && LrcParser.Parse(text.SyncedLrc) is { Count: > 0 } timed)
        {
            return timed.Select(line => new LyricsLine(line.Time, line.Text)).ToList();
        }

        // Synchronized lyrics without one readable mark are shown as they are, like a plain text.
        var plain = string.IsNullOrWhiteSpace(text.Plain) ? text.SyncedLrc : text.Plain;
        return (plain ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim('\n')
            .Split('\n').Select(line => new LyricsLine(null, line.Replace("\uFEFF", string.Empty, StringComparison.Ordinal).Trim())).ToList();
    }

    /// <summary>
    /// Builds the entries of the search index: the normalised text of every line of <see cref="From"/>, in the same order. Each
    /// line is indexed on its own, so a match never runs over two lines.
    /// </summary>
    /// <param name="text">
    /// The lyrics.
    /// </param>
    /// <returns>
    /// One text per line (empty for a line without words); empty without lyrics.
    /// </returns>
    public static IReadOnlyList<string> SearchLines(LyricsText? text)
    {
        return From(text).Select(line => TextNormalizer.Normalize(line.Text)).ToList();
    }
}
