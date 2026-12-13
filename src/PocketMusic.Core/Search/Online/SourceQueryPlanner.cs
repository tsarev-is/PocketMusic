using System.Text;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// Gives every source its own variants of the owner's query: Soulseek gets key words only; a Cyrillic query
/// also goes as its Latin spelling and with the Latin name of its artist the phone knows (Сплин -> Splean). The text of the field does not
/// change; the results of the variants meet in one list, without doubles.
/// </summary>
public static class SourceQueryPlanner
{
    /// <summary>
    /// The shortest word a key-word query keeps; numbers are kept at any length.
    /// </summary>
    public const int ShortestWord = 3;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "feat", "featuring", "with", "для", "или", "при", "участии",
    };

    /// <summary>
    /// Gets the variants of a query for one source.
    /// </summary>
    /// <param name="query">
    /// The owner's text.
    /// </param>
    /// <param name="style">
    /// How the source wants its query.
    /// </param>
    /// <param name="ownVariants">
    /// Whether the source sends the Latin spelling itself (SoundCloud): it then gets only the text and the variant with the alias.
    /// </param>
    /// <param name="names">
    /// The names of the artists the phone knows, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The variants, the owner's text (in the style of the source) first, without doubles and empty ones.
    /// </returns>
    public static IReadOnlyList<string> Variants(string query, SourceQueryStyle style, bool ownVariants, ArtistNames? names)
    {
        var text = query.Trim();
        var variants = new List<string> { text };
        if (TranslitKey.HasCyrillic(text))
        {
            if (!ownVariants)
                variants.Add(TranslitKey.Romanize(text));
            if (names is not null && Alias(text, names) is { } alias)
                variants.Add(alias);
        }

        return variants.Select(v => style == SourceQueryStyle.Keywords ? Keywords(v) : v)
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Makes a key-word query: punctuation inside a word joins it (AC/DC -> ACDC), other punctuation separates words; words shorter than
    /// three letters and stop words go, numbers stay.
    /// </summary>
    /// <param name="query">
    /// The text.
    /// </param>
    /// <returns>
    /// The key words separated by single spaces; the text without punctuation when no key word is left.
    /// </returns>
    public static string Keywords(string query)
    {
        query = Matching.RecordingMatcher.CleanEdition(query);
        var builder = new StringBuilder(query.Length);
        for (var i = 0; i < query.Length; i++)
        {
            var c = query[i];
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
                continue;
            }

            var joins = !char.IsWhiteSpace(c) && i > 0 && i + 1 < query.Length && char.IsLetterOrDigit(query[i - 1]) && char.IsLetterOrDigit(query[i + 1]);
            if (!joins)
                builder.Append(' ');
        }

        var words = builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = words.Where(w => (w.Length >= ShortestWord || w.All(char.IsDigit)) && !StopWords.Contains(w)).ToList();
        return string.Join(" ", kept.Count > 0 ? kept : (IEnumerable<string>)words);
    }

    // The query with the words of an artist the phone knows replaced by a Latin name of that artist: the longest run of words first.
    private static string? Alias(string query, ArtistNames names)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var length = Math.Min(4, words.Length); length >= 1; length--)
        {
            for (var start = 0; start + length <= words.Length; start++)
            {
                var name = string.Join(' ', words, start, length);
                var latin = names.Of([name]).FirstOrDefault(n => !TranslitKey.HasCyrillic(n) && n.Any(char.IsLetter) &&
                    !string.Equals(n, TranslitKey.Romanize(name), StringComparison.OrdinalIgnoreCase));
                if (latin is not null)
                    return string.Join(' ', words.Take(start).Append(latin).Concat(words.Skip(start + length)));
            }
        }

        return null;
    }
}
