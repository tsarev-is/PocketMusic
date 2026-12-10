using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Search;

/// <summary>
/// The way a query variant was derived.
/// </summary>
public enum VariantKind
{
    /// <summary>
    /// The query as typed.
    /// </summary>
    Original,

    /// <summary>
    /// The transliteration key of the query.
    /// </summary>
    Translit,

    /// <summary>
    /// The stems of the words of the query.
    /// </summary>
    Stems,

    /// <summary>
    /// The query read in the other keyboard layout.
    /// </summary>
    Layout,
}

/// <summary>
/// One way of matching a query.
/// </summary>
/// <param name="Kind">
/// How the variant was derived.
/// </param>
/// <param name="Weight">
/// Weight of its matches in the ranking.
/// </param>
/// <param name="Tokens">
/// Words of the variant; the last one is matched as a prefix.
/// </param>
/// <param name="Text">
/// The variant as a normalised text.
/// </param>
public sealed record SearchVariant(VariantKind Kind, double Weight, IReadOnlyList<string> Tokens, string Text);

/// <summary>
/// A planned query: its variants, the substring phrase and the texts for typo matching.
/// </summary>
public sealed class QueryPlan
{
    internal QueryPlan(string normalized, bool isShort, IReadOnlyList<SearchVariant> variants, string? substring, IReadOnlyList<string> typoTexts)
    {
        Normalized = normalized;
        IsShort = isShort;
        Variants = variants;
        Substring = substring;
        TypoTexts = typoTexts;
    }

    /// <summary>
    /// The normalised query.
    /// </summary>
    public string Normalized { get; }

    /// <summary>
    /// <see langword="true"/> for a query of one or two characters, which only matches the start of words in names.
    /// </summary>
    public bool IsShort { get; }

    /// <summary>
    /// The variants, original first.
    /// </summary>
    public IReadOnlyList<SearchVariant> Variants { get; }

    /// <summary>
    /// The phrase for the trigram index, or <see langword="null"/> for a short query.
    /// </summary>
    public string? Substring { get; }

    /// <summary>
    /// Texts that are compared with artist and album names for typos; empty for a query shorter than four characters.
    /// </summary>
    public IReadOnlyList<string> TypoTexts { get; }

    /// <summary>
    /// <see langword="true"/> when there is nothing to search for.
    /// </summary>
    public bool IsEmpty => Variants.Count == 0;

    /// <summary>
    /// Builds the FTS5 <c>MATCH</c> expression of a variant for the table of a kind of object.
    /// </summary>
    /// <param name="variant">
    /// The variant.
    /// </param>
    /// <param name="kind">
    /// The kind of object whose table is searched.
    /// </param>
    /// <param name="anchored">
    /// <see langword="true"/> to match only names whose first word starts with the query (the FTS5 <c>^</c> anchor).
    /// </param>
    /// <param name="wholeWords">
    /// <see langword="true"/> to match the last word whole instead of as a prefix.
    /// </param>
    /// <returns>
    /// The expression: a column filter and the quoted words, the last one as a prefix.
    /// </returns>
    public string Match(SearchVariant variant, SearchKind kind, bool anchored = false, bool wholeWords = false)
    {
        var columns = variant.Kind switch
        {
            VariantKind.Translit => "translit",
            VariantKind.Stems => "stems",
            _ => NameColumns(kind, IsShort),
        };
        var words = variant.Tokens.Select((token, index) => Quote(token) + (index == variant.Tokens.Count - 1 && !wholeWords ? "*" : ""));
        return "{" + columns + "} : (" + (anchored ? "^" : "") + string.Join(' ', words) + ")";
    }

    /// <summary>
    /// The plan of the query as typed only: no transliteration, stems, layout, substrings or typos.
    /// </summary>
    /// <returns>
    /// A plan with the original variant.
    /// </returns>
    public QueryPlan OriginalOnly() => IsEmpty ? this : new QueryPlan(Normalized, IsShort, [Variants[0]], null, []);

    /// <summary>
    /// Builds the expression that finds names that start with the query, or are exactly the query. Only the display name is looked
    /// at (the title of a track, not its artist), and the words must follow each other.
    /// </summary>
    /// <param name="kind">
    /// The kind of object whose table is searched.
    /// </param>
    /// <param name="exact">
    /// <see langword="true"/> to require all words whole (the caller then compares the whole name); otherwise the last word is a prefix.
    /// </param>
    /// <returns>
    /// The expression.
    /// </returns>
    public string NameMatch(SearchKind kind, bool exact)
    {
        var phrase = Quote(string.Join(' ', Variants[0].Tokens));
        return "{" + NameColumns(kind, true) + "} : ^" + phrase + (exact ? "" : " *");
    }

    /// <summary>
    /// Builds the expressions that find a line of lyrics, best first: the words of the query one after another (the last one may be
    /// unfinished), the same in the other keyboard layout, then the words close to each other in any order.
    /// </summary>
    /// <returns>
    /// The expressions; empty for a query of one or two characters, which only matches the start of names.
    /// </returns>
    public IReadOnlyList<string> LyricsMatches()
    {
        if (IsEmpty || IsShort)
        {
            return [];
        }

        var matches = new List<string>();
        foreach (var variant in Variants.Where(v => v.Kind is VariantKind.Original or VariantKind.Layout))
        {
            matches.Add("{line} : " + Quote(string.Join(' ', variant.Tokens.Select(LyricsWord))) + " *");
        }

        var words = Variants[0].Tokens;
        if (words.Count > 1)
        {
            matches.Add("{line} : NEAR(" + string.Join(' ', words.Select((word, index) => Quote(LyricsWord(word)) + (index == words.Count - 1 ? " *" : ""))) + ", " +
                SearchTuning.LyricsNearDistance.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
        }

        return matches;
    }

    /// <summary>
    /// Builds the phrase for the trigram index.
    /// </summary>
    /// <returns>
    /// The quoted phrase, or <see langword="null"/> when substrings are not searched.
    /// </returns>
    public string? SubstringMatch() => Substring is null ? null : Quote(Substring);

    private static string NameColumns(SearchKind kind, bool isShort) => kind switch
    {
        // The lyrics are searched apart (LyricsMatch): a line of a song never lifts a track among the matches of names.
        SearchKind.Track => isShort ? "title" : "title artist album aliases tags",
        SearchKind.Artist => isShort ? "name" : "name aliases",
        SearchKind.Album => isShort ? "title" : "title artist",
        _ => "name",
    };

    // A word of lyrics as the index holds it.
    private static string LyricsWord(string token) => SearchSchema.LyricsWordMark + token;

    // Quoting makes AND, OR, NOT, NEAR and the special characters ordinary text.
    private static string Quote(string token) => "\"" + token.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}

/// <summary>
/// Turns what the owner typed into the variants that are matched against the index.
/// </summary>
public static class QueryPlanner
{
    /// <summary>
    /// Plans a query.
    /// </summary>
    /// <param name="query">
    /// The text of the search field.
    /// </param>
    /// <returns>
    /// The plan; empty for a blank query.
    /// </returns>
    public static QueryPlan Plan(string? query)
    {
        var normalized = TextNormalizer.Normalize(query);
        var tokens = TextNormalizer.Words(normalized);
        if (tokens.Length == 0)
        {
            return new QueryPlan("", false, [], null, []);
        }

        var variants = new List<SearchVariant> { new(VariantKind.Original, SearchTuning.OriginalWeight, tokens, normalized) };

        // The keystrokes decide: «;er» is three letters of the Russian layout («жук») though punctuation removal leaves two.
        var layout = KeyboardLayout.TryConvert(query, out var converted);
        if (normalized.Length < SearchTuning.VariantMinLength && !layout)
        {
            return new QueryPlan(normalized, true, variants, null, []);
        }

        var typoTexts = new List<string>();
        var translit = TranslitKey.Compute(normalized);
        var translitTokens = TextNormalizer.Words(translit);
        if (translitTokens.Length > 0)
        {
            variants.Add(new SearchVariant(VariantKind.Translit, SearchTuning.TranslitWeight, translitTokens, translit));
        }

        var stems = tokens.Select(WordStems.Stem).ToArray();
        variants.Add(new SearchVariant(VariantKind.Stems, SearchTuning.StemWeight, stems, string.Join(' ', stems)));
        if (layout)
        {
            var convertedNormalized = TextNormalizer.Normalize(converted);
            var convertedTokens = TextNormalizer.Words(convertedNormalized);
            if (convertedTokens.Length > 0)
            {
                variants.Add(new SearchVariant(VariantKind.Layout, SearchTuning.LayoutWeight, convertedTokens, convertedNormalized));
                if (convertedNormalized.Length >= SearchTuning.TypoMinLength)
                {
                    typoTexts.Add(convertedNormalized);
                }
            }
        }

        if (normalized.Length >= SearchTuning.TypoMinLength)
        {
            typoTexts.Insert(0, normalized);
        }

        return new QueryPlan(normalized, false, variants, normalized, typoTexts);
    }
}
