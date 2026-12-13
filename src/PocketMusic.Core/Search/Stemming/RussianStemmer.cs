namespace PocketMusic.Core.Search.Stemming;

/// <summary>
/// Port of the Snowball Russian stemmer (<c>russian.sbl</c>, BSD-3-Clause, see <c>THIRD-PARTY-NOTICES.md</c>).
/// </summary>
/// <remarks>
/// The input is a lower-case word; «ё» is treated as «е». The method is allocation-light and has no shared state.
/// </remarks>
public static class RussianStemmer
{
    private const string Vowels = "аеиоуыэюя";

    private static readonly string[] PerfectiveA = ["в", "вши", "вшись"];
    private static readonly string[] PerfectiveB = ["ив", "ивши", "ившись", "ыв", "ывши", "ывшись"];

    private static readonly string[] Adjective =
    [
        "ее", "ие", "ые", "ое", "ими", "ыми", "ей", "ий", "ый", "ой", "ем", "им", "ым", "ом", "его", "ого", "ему",
        "ому", "их", "ых", "ую", "юю", "ая", "яя", "ою", "ею",
    ];

    private static readonly string[] ParticipleA = ["ем", "нн", "вш", "ющ", "щ"];
    private static readonly string[] ParticipleB = ["ивш", "ывш", "ующ"];

    private static readonly string[] Participles = [.. ParticipleA, .. ParticipleB];

    private static readonly string[] Reflexive = ["ся", "сь"];

    private static readonly string[] VerbA =
    [
        "ла", "на", "ете", "йте", "ли", "й", "л", "ем", "н", "ло", "но", "ет", "ют", "ны", "ть", "ешь", "нно",
    ];

    private static readonly string[] VerbB =
    [
        "ила", "ыла", "ена", "ейте", "уйте", "ите", "или", "ыли", "ей", "уй", "ил", "ыл", "им", "ым", "ен", "ило",
        "ыло", "ено", "ят", "ует", "уют", "ит", "ыт", "ены", "ить", "ыть", "ишь", "ую", "ю",
    ];

    private static readonly string[] Noun =
    [
        "а", "ев", "ов", "ие", "ье", "е", "иями", "ями", "ами", "еи", "ии", "и", "ией", "ей", "ой", "ий", "й", "иям",
        "ям", "ием", "ем", "ам", "ом", "о", "у", "ах", "иях", "ях", "ы", "ь", "ию", "ью", "ю", "ия", "ья", "я",
    ];

    private static readonly string[] Derivational = ["ост", "ость"];

    private static readonly string[] TidyEndings = ["ейш", "ейше", "н", "ь"];

    /// <summary>
    /// Stems a word.
    /// </summary>
    /// <param name="word">
    /// A lower-case Russian word.
    /// </param>
    /// <returns>
    /// The stem.
    /// </returns>
    public static string Stem(string word)
    {
        var run = new Run(word.Replace('ё', 'е'));
        run.Execute();
        return run.Word;
    }

    private sealed class Run(string word)
    {
        private int _regionV;
        private int _region2;

        public string Word { get; private set; } = word;

        public void Execute()
        {
            MarkRegions();
            if (!Strip(PerfectiveB, PerfectiveA))
            {
                Strip(Reflexive);
                if (!Adjectival() && !Strip(VerbB, VerbA))
                {
                    Strip(Noun);
                }
            }

            if (Word.Length > _regionV && Word[^1] == 'и')
            {
                Word = Word[..^1];
            }

            var matched = Longest(Derivational);
            if (matched is not null && Word.Length - matched.Length >= _region2)
            {
                Word = Word[..^matched.Length];
            }

            TidyUp();
        }

        private static bool IsVowel(char c) => Vowels.Contains(c);

        private void MarkRegions()
        {
            var length = Word.Length;
            _regionV = length;
            _region2 = length;
            var i = 0;
            while (i < length && !IsVowel(Word[i]))
            {
                i++;
            }

            if (i >= length)
            {
                return;
            }

            _regionV = ++i;
            while (i < length && IsVowel(Word[i]))
            {
                i++;
            }

            if (i >= length)
            {
                return;
            }

            i++;
            while (i < length && !IsVowel(Word[i]))
            {
                i++;
            }

            if (i >= length)
            {
                return;
            }

            i++;
            while (i < length && IsVowel(Word[i]))
            {
                i++;
            }

            if (i >= length)
            {
                return;
            }

            _region2 = i + 1;
        }

        // Longest ending that lies fully inside the region after the first vowel.
        private string? Longest(string[] endings)
        {
            string? best = null;
            foreach (var ending in endings)
            {
                if ((best is null || ending.Length > best.Length) && Word.Length - ending.Length >= _regionV
                    && Word.EndsWith(ending, StringComparison.Ordinal))
                {
                    best = ending;
                }
            }

            return best;
        }

        private bool PrecededByAOrYa(string ending)
        {
            var position = Word.Length - ending.Length - 1;
            return position >= _regionV && Word[position] is 'а' or 'я';
        }

        // Removes the longest ending of either group. Endings of the "needsPrefix" group are removed only after «а» or «я».
        private bool Strip(string[] plain, string[]? needsPrefix = null)
        {
            var matched = Longest(needsPrefix is null ? plain : [.. plain, .. needsPrefix]);
            if (matched is null || (needsPrefix is not null && Array.IndexOf(needsPrefix, matched) >= 0 && !PrecededByAOrYa(matched)))
            {
                return false;
            }

            Word = Word[..^matched.Length];
            return true;
        }

        private bool Adjectival()
        {
            var matched = Longest(Adjective);
            if (matched is null)
            {
                return false;
            }

            Word = Word[..^matched.Length];
            var participle = Longest(Participles);
            if (participle is not null && (Array.IndexOf(ParticipleB, participle) >= 0 || PrecededByAOrYa(participle)))
            {
                Word = Word[..^participle.Length];
            }

            return true;
        }

        private void TidyUp()
        {
            var matched = Longest(TidyEndings);
            switch (matched)
            {
                case "ейш" or "ейше":
                    Word = Word[..^matched.Length];
                    if (Word.Length - 2 >= _regionV && Word[^1] == 'н' && Word[^2] == 'н')
                    {
                        Word = Word[..^1];
                    }

                    break;
                case "н":
                    if (Word.Length - 2 >= _regionV && Word[^2] == 'н')
                    {
                        Word = Word[..^1];
                    }

                    break;
                case "ь":
                    Word = Word[..^1];
                    break;
            }
        }
    }
}
