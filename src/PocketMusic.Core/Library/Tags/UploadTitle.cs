using System.Text.RegularExpressions;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// The title of an upload whose page names no artist. It is «Artist - Song» as a rule, but an album uploaded track by track is a numbered list:
/// «06. Artist - Song», and «01. Song - live», where no part is an artist.
/// </summary>
public static partial class UploadTitle
{
    /// <summary>
    /// Reads a title.
    /// </summary>
    /// <param name="title">
    /// The title of the upload.
    /// </param>
    /// <param name="split">
    /// Divides a text at its dash: «Artist - Song».
    /// </param>
    /// <returns>
    /// The song, and the artist when the title names one; otherwise the account of the upload is the artist.
    /// </returns>
    public static (string? Artist, string Title) Read(string title, Func<string, (string Left, string Right)?> split)
    {
        var (text, numbered) = WithoutNumber(title);
        if (split(text) is not var (left, right))
        {
            // «1. Allegro» is the name of a movement.
            return (null, numbered && title.TrimStart()[0] is '0' or '(' or '[' ? text : title);
        }

        return numbered && IsVersion(right) ? (null, text) : (left, right);
    }

    /// <summary>
    /// Takes the number of the track off the start of a title or of a name cut from one.
    /// </summary>
    /// <param name="text">
    /// The title.
    /// </param>
    /// <returns>
    /// The rest, and whether there was a number. «50 Cent», «03 Greedo», «2.0» and «7 rings» begin with a number of their own.
    /// </returns>
    public static (string Text, bool Numbered) WithoutNumber(string text) =>
        Number().Match(text) is { Success: true } match ? (text[match.Length..].Trim(), true) : (text, false);

    /// <summary>
    /// Whether a text only says which recording of a song it is: «live», «live (bonus)», «acoustic version», «remastered 2011». A song may be called
    /// «Radio», «Original» or «1999».
    /// </summary>
    /// <param name="text">
    /// The part of a title after its dash.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when nothing else is in it.
    /// </returns>
    public static bool IsVersion(string text)
    {
        // «1999 (Remastered 2019)» is a song and what is said of it.
        var name = Brackets().Replace(text, " ").Trim();
        return VersionWords().IsMatch(text) && Recording().IsMatch(name.Length == 0 ? text : name);
    }

    // «01. », «6. », «12) », «(03) », «01 - »: any other bare number may belong to the name («03 Greedo», «311 - Amber»).
    [GeneratedRegex(@"^\s*(?:(?:[\(\[]\d{1,3}[\)\]]\s*|\d{1,3}[.)]\s+)(?:[-–—]\s+)?|0\d\s+[-–—]\s+)(?=.*\p{L})(?=\S)")]
    private static partial Regex Number();

    [GeneratedRegex(@"[\(\[][^\(\)\[\]]*[\)\]]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"^[\s\(\[]*(?:(?:" + Recordings + @"|bonus|radio|extended|original|album|single|full|edit|mix|version|track|session|take|" +
        @"концерт|бонус|версия|запись|\d{1,4})\b[\s\(\)\[\],.\-–—]*)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionWords();

    // A word that names a recording by itself, or two words that end like «radio edit» and «original mix».
    [GeneratedRegex(@"\b(?:" + Recordings + @")\b|\w\W+(?:edit|mix|version|track|версия)\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Recording();

    private const string Recordings = "live|acoustic|unplugged|demo|instrumental|karaoke|a ?cappella|remaster(?:ed)?|" +
        "вживую|живь[её]м|концертная|акустика|акустическая|демо|инструментал";
}
