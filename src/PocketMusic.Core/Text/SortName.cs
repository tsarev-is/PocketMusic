namespace PocketMusic.Core.Text;

/// <summary>
/// Sort key of names: Cyrillic first, then Latin, then digits and symbols; leading English articles are ignored.
/// Compared ordinally (SQLite <c>BINARY</c> gives the same order).
/// </summary>
public static class SortName
{
    private static readonly string[] Articles = ["the ", "a ", "an "];

    /// <summary>
    /// Computes the sort key of a name.
    /// </summary>
    /// <param name="name">
    /// The name as shown.
    /// </param>
    /// <returns>
    /// A key whose first character is the script class (<c>0</c> Cyrillic, <c>1</c> Latin, <c>2</c> other) followed by the
    /// normalised name without a leading article.
    /// </returns>
    public static string Compute(string? name)
    {
        var normalized = NameNormalizer.Normalize(name);
        foreach (var article in Articles)
        {
            if (normalized.Length > article.Length && normalized.StartsWith(article, StringComparison.Ordinal))
            {
                normalized = normalized[article.Length..];
                break;
            }
        }

        return ScriptClass(normalized) + normalized;
    }

    private static char ScriptClass(string normalized)
    {
        foreach (var c in normalized)
        {
            if (!char.IsLetterOrDigit(c))
            {
                continue;
            }

            if (c is >= 'Ѐ' and <= 'ԯ')
            {
                return '0';
            }

            if (char.IsLetter(c) && c <= 'ɏ')
            {
                return '1';
            }

            return '2';
        }

        return '2';
    }
}
