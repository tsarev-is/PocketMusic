using System.Text.RegularExpressions;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// Reads a credit as people write it: «A feat. B», «A, B &amp; C». Only the mark of a guest tells by itself that several artists are
/// meant; a comma or an ampersand stands in the names of groups too, so the parts between them are only what the credit may hold.
/// </summary>
internal static partial class CreditText
{
    // A longer list is a list of names, not a name with a comma in it: the combinations of its parts are not looked up.
    private const int MaxParts = 8;

    /// <summary>
    /// Splits the guests off a credit.
    /// </summary>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// The credit without its guests, and the text of every group of guests; no groups when it names none.
    /// </returns>
    internal static (string Main, IReadOnlyList<string> Guests) SplitGuests(string credit)
    {
        var guests = new List<string>();
        var main = BracketedGuests().Replace(credit, match =>
        {
            guests.AddRange(GuestMark().Split(match.Groups["names"].Value));
            return " ";
        });
        var parts = GuestMark().Split(main);
        guests.InsertRange(0, parts.Skip(1));
        guests = guests.Select(Trim).Where(IsName).ToList();
        main = Trim(parts[0]);
        return guests.Count > 0 && IsName(main) ? (main, guests) : (credit.Trim(), []);
    }

    /// <summary>
    /// The names a credit without guests may hold, in their order.
    /// </summary>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// The parts with their places in the text; one part when nothing separates it.
    /// </returns>
    internal static IReadOnlyList<(string Name, int Start, int End)> Parts(string credit)
    {
        var parts = new List<(string Name, int Start, int End)>();
        var start = 0;
        void Add(int end)
        {
            var name = credit[start..end].Trim();
            if (IsName(name))
            {
                parts.Add((name, start, end));
            }
        }

        foreach (Match separator in Separator().Matches(credit))
        {
            Add(separator.Index);
            start = separator.Index + separator.Length;
        }

        Add(credit.Length);
        return parts;
    }

    /// <summary>
    /// The names of a credit that is known to be a joint one, guests included.
    /// </summary>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// The names.
    /// </returns>
    internal static IReadOnlyList<string> Names(string credit)
    {
        var (main, guests) = SplitGuests(credit);
        return guests.Prepend(main).SelectMany(Parts).Select(part => part.Name).ToList();
    }

    /// <summary>
    /// Every name a credit may hold: its parts and the parts side by side («Tyler», «The Creator» and «Tyler, The Creator»).
    /// </summary>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// The names; empty when the credit can only be one artist.
    /// </returns>
    internal static IReadOnlyList<string> PossibleNames(string credit)
    {
        var names = new List<string>();
        var (main, guests) = SplitGuests(credit);
        foreach (var segment in guests.Prepend(main))
        {
            var parts = Parts(segment);
            for (var length = 1; length <= (parts.Count > MaxParts ? 1 : parts.Count); length++)
            {
                for (var first = 0; first + length <= parts.Count; first++)
                {
                    names.Add(segment[parts[first].Start..parts[first + length - 1].End].Trim());
                }
            }
        }

        if (Numbered(credit) is { } numbered)
        {
            names.Add(numbered.Name);
        }

        names.RemoveAll(name => name == credit.Trim());
        return names.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether a credit may name several artists, or an artist behind the number of a track.
    /// </summary>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the evidence has to decide.
    /// </returns>
    internal static bool MayBeJoint(string credit) => PossibleNames(credit).Count > 0;

    /// <summary>
    /// The artist of a credit that begins with the number of a track: «6. Artist».
    /// </summary>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// The number, the name, and whether a dot or a bracket stands between them as in a list; or <see langword="null"/>.
    /// </returns>
    internal static (int Number, string Name, bool Listed)? Numbered(string credit) =>
        LeadingNumber().Match(credit) is { Success: true } match
            ? (int.Parse(match.Groups["number"].Value, System.Globalization.CultureInfo.InvariantCulture), match.Groups["name"].Value.Trim(), match.Groups["listed"].Success) : null;

    /// <summary>
    /// Whether a part stands for nobody in particular: «Artist &amp; Friends» is one credit.
    /// </summary>
    /// <param name="name">
    /// The part.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a word that is no artist by itself.
    /// </returns>
    internal static bool IsCompany(string name) => Company().IsMatch(name);

    private static string Trim(string text) => text.Trim().Trim(',', ';', '/', '&').Trim();

    private static bool IsName(string text) => text.Any(char.IsLetterOrDigit);

    // «Little Feat» is a group: the mark needs a name behind it.
    private const string Mark = @"(?:feat|ft|featuring|при\s+уч|при\s+участии)\b\.?\s*(?=[\w""«“'’(])";

    [GeneratedRegex(@"\s+" + Mark, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuestMark();

    [GeneratedRegex(@"\s*[\(\[]\s*" + Mark + @"(?<names>[^\)\]]+)[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketedGuests();

    // «10,000 Maniacs» has no separator. The cross between two names is written small; the X of a name is not.
    [GeneratedRegex(@"\s*(?:(?<!\d),|,(?!\d)|;|/)\s*(?:(?:&|[aA]nd|и)\s+)?|\s+(?:&|[aA][nN][dD]|[иИ]|x|х|×)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Separator();

    [GeneratedRegex(@"^\s*(?<number>[0-9]{1,3})(?:(?<listed>[.)])\s*|\s*[-_]\s+)(?<name>\S.*)$")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"^\s*(?:(?:his|her|the|его|её|ее)\s+)?(?:friends|others|co\.?|company|band|orchestra|друзья|друзей|др\.?|другие|компания|оркестр)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Company();
}
