using System.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Ui;

internal static class LibrarySearch
{
    private const string RussianKeys = "ёйцукенгшщзхъфывапролджэячсмитьбю";
    private const string EnglishKeys = "`qwertyuiop[]asdfghjkl;'zxcvbnm,.";
    private static readonly string[] Latin = ["shch", "sch", "zh", "kh", "ts", "ch", "sh", "yu", "ya", "yo", "ye", "a", "b", "v", "g", "d", "e", "z", "i", "j", "k", "l", "m", "n", "o", "p", "r", "s", "t", "u", "f", "h", "y"];
    private static readonly string[] Cyrillic = ["щ", "щ", "ж", "х", "ц", "ч", "ш", "ю", "я", "е", "е", "а", "б", "в", "г", "д", "е", "з", "и", "й", "к", "л", "м", "н", "о", "п", "р", "с", "т", "у", "ф", "х", "ы"];

    public static IReadOnlyCollection<string> Terms(string input, bool followingWord)
    {
        var normalized = NameNormalizer.Normalize(input);
        if (normalized.Length == 0) return [];
        var result = new HashSet<string> { normalized };
        bool russian = normalized.Any(c => c is >= 'а' and <= 'я');
        var from = russian ? RussianKeys : EnglishKeys;
        var to = russian ? EnglishKeys : RussianKeys;
        var layout = new string(normalized.Select(c => from.IndexOf(c) is var i && i >= 0 ? to[i] : c).ToArray());
        result.Add(layout);
        // Keep the first word exact. A mistyped vowel in the following word of a layout-corrected
        // artist name (for example "Pearl Jum") should still find the artist.
        if (russian && followingWord && layout.Length is >= 3 and <= 11)
        {
            const string vowels = "aeiou";
            for (var index = 0; index < layout.Length; index++)
                if (vowels.Contains(layout[index]))
                    foreach (var vowel in vowels) result.Add(layout[..index] + vowel + layout[(index + 1)..]);
        }
        var source = russian ? Cyrillic : Latin;
        var dest = russian ? Latin : Cyrillic;
        var output = new StringBuilder();
        for (int i = 0; i < normalized.Length;)
        {
            var match = Array.FindIndex(source, token => normalized.AsSpan(i).StartsWith(token, StringComparison.Ordinal));
            if (match < 0) output.Append(normalized[i++]);
            else
            {
                output.Append(dest[match]);
                i += source[match].Length;
            }
        }
        result.Add(output.ToString());
        return result;
    }
}
