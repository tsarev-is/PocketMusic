using System.Text;

namespace PocketMusic.Core.Search.Text;

/// <summary>
/// Transliteration key: Cyrillic and Latin spellings of one name get the same key («Ляпис Трубецкой» and «Lyapis Trubetskoy»).
/// </summary>
/// <remarks>
/// One function serves the index and the query, so both sides always fold the same way (research/03 §5.1).
/// </remarks>
public static class TranslitKey
{
    // Cyrillic letters become the usual Latin spelling first; the same folding pass then runs over the whole text, so a name written in
    // Cyrillic and the same name written in Latin fold alike («Отставка» and «Otstavka»).
    private static readonly Dictionary<char, string> Map = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "yo", ['ж'] = "zh", ['з'] = "z",
        ['и'] = "i", ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r",
        ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts", ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch",
        ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu", ['я'] = "ya",
        ['і'] = "i", ['ї'] = "i", ['є'] = "e", ['ґ'] = "g", ['ў'] = "u",
    };

    // Folded in one left-to-right pass, longest pattern first.
    private static readonly (string From, string To)[] Folds =
    [
        ("shch", "sh"), ("sch", "sh"), ("kh", "h"), ("ts", "c"), ("tz", "c"), ("ja", "ia"), ("ya", "ia"), ("ju", "iu"),
        ("yu", "iu"), ("jo", "e"), ("yo", "e"), ("ck", "k"), ("y", "i"), ("j", "i"), ("x", "ks"), ("w", "v"), ("q", "k"),
    ];

    /// <summary>
    /// Computes the key of a text.
    /// </summary>
    /// <param name="text">
    /// A name or a query in any case; it is normalised first.
    /// </param>
    /// <returns>
    /// The key: Latin letters, digits and single spaces.
    /// </returns>
    public static string Compute(string? text)
    {
        var normalized = TextNormalizer.Normalize(text);
        if (normalized.Length == 0)
        {
            return "";
        }

        var latin = new StringBuilder(normalized.Length + 8);
        foreach (var c in normalized)
        {
            latin.Append(Map.TryGetValue(c, out var letters) ? letters : c.ToString());
        }

        var spelled = latin.ToString();
        var builder = new StringBuilder(spelled.Length + 4);
        for (var i = 0; i < spelled.Length;)
        {
            var folded = false;
            foreach (var (from, to) in Folds)
            {
                if (string.CompareOrdinal(spelled, i, from, 0, from.Length) == 0)
                {
                    builder.Append(to);
                    i += from.Length;
                    folded = true;
                    break;
                }
            }

            if (!folded)
            {
                builder.Append(spelled[i++]);
            }
        }

        return Collapse(builder.ToString());
    }

    private static string Collapse(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (builder.Length > 0 && builder[^1] == c && char.IsLetter(c))
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}
