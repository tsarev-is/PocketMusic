using System.Globalization;
using System.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Search.Text;

/// <summary>
/// Normal form of text for search, shared by the index, the query and the list filters.
/// </summary>
/// <remarks>
/// Builds on <see cref="NameNormalizer"/> (NFKC, lower case, «ё» -> «е», one dash and one kind of quotes) and adds the rules that
/// only matter for matching: diacritics are removed from Latin letters only (the Cyrillic «й» stays «й»), quotes and apostrophes
/// inside words disappear, and all other punctuation becomes a space.
/// </remarks>
public static class TextNormalizer
{
    /// <summary>
    /// Normalises a text.
    /// </summary>
    /// <param name="value">
    /// The text as written in tags or typed by the owner.
    /// </param>
    /// <returns>
    /// Words separated by single spaces; empty for <see langword="null"/> or blank input.
    /// </returns>
    public static string Normalize(string? value)
    {
        var text = NameNormalizer.Normalize(value);
        if (text.Length == 0)
        {
            return "";
        }

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                continue;
            }

            if (c == '\'')
            {
                // An apostrophe between two letters joins them ("don't" -> "dont"); elsewhere it is punctuation.
                if (builder.Length > 0 && !pendingSpace && char.IsLetterOrDigit(builder[^1]) && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]))
                {
                    continue;
                }

                pendingSpace = builder.Length > 0;
                continue;
            }

            if (IsMark(c) && builder.Length > 0 && builder[^1] is >= 'a' and <= 'z')
            {
                // A mark that NFKC could not compose with its Latin letter is a diacritic of that letter: it goes, as in «é».
                continue;
            }

            if (char.IsLetterOrDigit(c) || IsMark(c))
            {
                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }

                if (c >= 'À' && TryStripLatinDiacritic(c, out var plain))
                {
                    builder.Append(plain);
                }
                else
                {
                    builder.Append(c);
                }

                continue;
            }

            pendingSpace = builder.Length > 0;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Splits a normalised text into words.
    /// </summary>
    /// <param name="normalized">
    /// A text returned by <see cref="Normalize"/>.
    /// </param>
    /// <returns>
    /// The words.
    /// </returns>
    public static string[] Words(string normalized)
    {
        return normalized.Length == 0 ? [] : normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool IsMark(char c)
    {
        var category = char.GetUnicodeCategory(c);
        return category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }

    // «é» -> «e» but «й» stays: only decompositions whose base is an ASCII letter lose their marks.
    private static bool TryStripLatinDiacritic(char c, out char plain)
    {
        plain = c;
        if (!char.IsLetter(c))
        {
            return false;
        }

        var decomposed = c.ToString().Normalize(NormalizationForm.FormD);
        if (decomposed.Length < 2 || decomposed[0] is < 'a' or > 'z')
        {
            return false;
        }

        for (var i = 1; i < decomposed.Length; i++)
        {
            if (char.GetUnicodeCategory(decomposed[i]) != UnicodeCategory.NonSpacingMark)
            {
                return false;
            }
        }

        plain = decomposed[0];
        return true;
    }
}
