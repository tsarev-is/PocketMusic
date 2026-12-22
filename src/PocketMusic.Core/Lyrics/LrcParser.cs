using System.Globalization;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Lyrics;

/// <summary>
/// A line of synchronized lyrics.
/// </summary>
/// <param name="Time">
/// When the line starts, with the file's offset applied.
/// </param>
/// <param name="Text">
/// The words of the line.
/// </param>
public sealed record LrcLine(TimeSpan Time, string Text);

/// <summary>
/// Parses LRC lyrics: <c>[mm:ss.xx]</c> marks, several marks on one line, <c>[offset:±ms]</c>; lines it cannot read are skipped.
/// </summary>
public static partial class LrcParser
{
    /// <summary>
    /// Reads the timed lines of an LRC text in time order.
    /// </summary>
    /// <param name="text">
    /// LRC text.
    /// </param>
    /// <returns>
    /// The timed lines; empty when the text holds none.
    /// </returns>
    public static IReadOnlyList<LrcLine> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var offset = TimeSpan.Zero;
        var lines = new List<LrcLine>();
        foreach (var raw in text.Split('\n'))
        {
            // A byte order mark that a UTF-16 tag left in front of a line is not a word of the song (nor whitespace to .NET).
            var line = raw.Replace("\uFEFF", string.Empty, StringComparison.Ordinal).TrimEnd('\r').Trim();
            if (OffsetTag().Match(line) is { Success: true } offsetMatch)
            {
                if (int.TryParse(offsetMatch.Groups["ms"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms))
                {
                    offset = TimeSpan.FromMilliseconds(ms);
                }

                continue;
            }

            var times = new List<TimeSpan>();
            var rest = line;
            while (TimeTag().Match(rest) is { Success: true } match)
            {
                if (TryTime(match, out var time))
                {
                    times.Add(time);
                }

                rest = rest[match.Length..];
            }

            if (times.Count == 0)
            {
                continue;
            }

            // The enhanced format marks the time of every word too; the marks are not words of the song. A space on either side of one still parts the words.
            var words = WordTags().Replace(rest, marks => marks.Value.Any(char.IsWhiteSpace) ? " " : string.Empty).Trim();
            lines.AddRange(times.Select(time => new LrcLine(time, words)));
        }

        // A positive offset shows the lyrics earlier.
        return lines
            .Select(line => line with { Time = line.Time - offset < TimeSpan.Zero ? TimeSpan.Zero : line.Time - offset })
            .OrderBy(line => line.Time)
            .ToList();
    }

    /// <summary>
    /// Tells whether a text is synchronized LRC (at least one timed line).
    /// </summary>
    /// <param name="text">
    /// Lyrics text.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for LRC.
    /// </returns>
    public static bool IsSynced(string? text)
    {
        return Parse(text).Count > 0;
    }

    /// <summary>
    /// Finds the line that sounds at a position.
    /// </summary>
    /// <param name="lines">
    /// Lines in time order.
    /// </param>
    /// <param name="position">
    /// Playback position.
    /// </param>
    /// <returns>
    /// Index of the current line, or -1 before the first one.
    /// </returns>
    public static int CurrentIndex(IReadOnlyList<LrcLine> lines, TimeSpan position)
    {
        var current = -1;
        for (var i = 0; i < lines.Count && lines[i].Time <= position; i++)
        {
            current = i;
        }

        return current;
    }

    private static bool TryTime(Match match, out TimeSpan time)
    {
        time = default;
        if (!int.TryParse(match.Groups["m"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || !int.TryParse(match.Groups["s"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds >= 60)
        {
            return false;
        }

        var fraction = match.Groups["f"].Success ? match.Groups["f"].Value : string.Empty;
        var ms = fraction.Length == 0 ? 0 : int.Parse(fraction.PadRight(3, '0')[..3], CultureInfo.InvariantCulture);
        time = new TimeSpan(0, 0, minutes, seconds, ms);
        return true;
    }

    [GeneratedRegex(@"^\s*\[(?<m>\d{1,3}):(?<s>\d{1,2})(?:[.:](?<f>\d{1,3}))?\]")]
    private static partial Regex TimeTag();

    [GeneratedRegex(@"\s*(?:<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>\s*)+")]
    private static partial Regex WordTags();

    [GeneratedRegex(@"^\[offset:\s*(?<ms>[+-]?\d+)\s*\]$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetTag();
}
