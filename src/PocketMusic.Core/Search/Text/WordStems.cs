using System.Text;
using PocketMusic.Core.Search.Stemming;

namespace PocketMusic.Core.Search.Text;

/// <summary>
/// Stems of the words of a normalised text: Russian for Cyrillic words, Porter for Latin ones.
/// </summary>
public static class WordStems
{
    /// <summary>
    /// Shortest word that is stemmed.
    /// </summary>
    public const int MinimumWordLength = 3;

    /// <summary>
    /// Stems one word.
    /// </summary>
    /// <param name="word">
    /// A normalised word.
    /// </param>
    /// <returns>
    /// The stem; the word itself when it is short or in another alphabet.
    /// </returns>
    public static string Stem(string word)
    {
        if (word.Length < MinimumWordLength)
        {
            return word;
        }

        if (word.All(c => c is >= 'а' and <= 'я' or 'ё'))
        {
            return RussianStemmer.Stem(word);
        }

        return word.All(c => c is >= 'a' and <= 'z') ? PorterStemmer.Stem(word) : word;
    }

    /// <summary>
    /// Stems all words of a normalised text.
    /// </summary>
    /// <param name="normalized">
    /// A text returned by <see cref="TextNormalizer.Normalize"/>.
    /// </param>
    /// <returns>
    /// The stems separated by spaces.
    /// </returns>
    public static string StemText(string normalized)
    {
        var builder = new StringBuilder(normalized.Length);
        foreach (var word in TextNormalizer.Words(normalized))
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(Stem(word));
        }

        return builder.ToString();
    }
}
