using System.Text;

namespace PocketMusic.Core.Search.Stemming;

/// <summary>
/// Port of the Snowball Porter stemmer for English (<c>porter.sbl</c>, BSD-3-Clause, see <c>THIRD-PARTY-NOTICES.md</c>).
/// </summary>
/// <remarks>
/// The input is a lower-case word of ASCII letters.
/// </remarks>
public static class PorterStemmer
{
    /// <summary>
    /// Stems a word.
    /// </summary>
    /// <param name="word">
    /// A lower-case English word.
    /// </param>
    /// <returns>
    /// The stem.
    /// </returns>
    public static string Stem(string word)
    {
        if (word.Length == 0)
        {
            return word;
        }

        var run = new Run(word);
        run.Execute();
        return run.Result;
    }

    private sealed class Run(string word)
    {
        private readonly StringBuilder _w = new(word);
        private int _p1;
        private int _p2;

        public string Result => _w.ToString();

        private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';

        private int Length => _w.Length;

        public void Execute()
        {
            var yFound = false;
            if (_w[0] == 'y')
            {
                _w[0] = 'Y';
                yFound = true;
            }

            for (var i = 0; i < _w.Length - 1; i++)
            {
                if (IsVowel(_w[i]) && _w[i + 1] == 'y')
                {
                    _w[i + 1] = 'Y';
                    yFound = true;
                }
            }

            MarkRegions();
            Step1A();
            Step1B();
            Step1C();
            Step2();
            Step3();
            Step4();
            Step5A();
            Step5B();
            if (yFound)
            {
                _w.Replace('Y', 'y');
            }
        }

        private void MarkRegions()
        {
            _p1 = Length;
            _p2 = Length;
            var i = GoPastVowelConsonant(0);
            if (i < 0)
            {
                return;
            }

            _p1 = i;
            i = GoPastVowelConsonant(i);
            if (i >= 0)
            {
                _p2 = i;
            }
        }

        // gopast v gopast non-v; returns the index after the consonant or -1.
        private int GoPastVowelConsonant(int from)
        {
            var i = from;
            while (i < Length && !IsVowel(_w[i]))
            {
                i++;
            }

            if (i >= Length)
            {
                return -1;
            }

            i++;
            while (i < Length && IsVowel(_w[i]))
            {
                i++;
            }

            return i >= Length ? -1 : i + 1;
        }

        private bool Ends(string suffix) => Length >= suffix.Length && EndsAt(suffix);

        private bool EndsAt(string suffix)
        {
            for (var i = 0; i < suffix.Length; i++)
            {
                if (_w[Length - suffix.Length + i] != suffix[i])
                {
                    return false;
                }
            }

            return true;
        }

        // Longest suffix among the candidates, or null.
        private string? Match(string[] suffixes)
        {
            string? best = null;
            foreach (var suffix in suffixes)
            {
                if ((best is null || suffix.Length > best.Length) && Ends(suffix))
                {
                    best = suffix;
                }
            }

            return best;
        }

        private void Replace(string suffix, string replacement)
        {
            _w.Length -= suffix.Length;
            _w.Append(replacement);
        }

        // Cursor position left of the matched suffix is Length - suffix.Length.
        private bool R1(string suffix) => _p1 <= Length - suffix.Length;

        private bool R2(string suffix) => _p2 <= Length - suffix.Length;

        // non-v_WXY v non-v at the end of the word (read backwards from the end), within the first `end` characters.
        private bool ShortV(int end)
        {
            if (end < 3)
            {
                return false;
            }

            var last = _w[end - 1];
            return !(IsVowel(last) || last is 'w' or 'x' or 'Y') && IsVowel(_w[end - 2]) && !IsVowel(_w[end - 3]);
        }

        private static readonly string[] Step1ASuffixes = ["sses", "ies", "ss", "s"];

        private void Step1A()
        {
            switch (Match(Step1ASuffixes))
            {
                case "sses":
                    Replace("sses", "ss");
                    break;
                case "ies":
                    Replace("ies", "i");
                    break;
                case "s":
                    _w.Length--;
                    break;
            }
        }

        private static readonly string[] Step1BSuffixes = ["eed", "ed", "ing"];

        private void Step1B()
        {
            var matched = Match(Step1BSuffixes);
            if (matched is null)
            {
                return;
            }

            if (matched == "eed")
            {
                if (R1(matched))
                {
                    Replace(matched, "ee");
                }

                return;
            }

            var stemLength = Length - matched.Length;
            var hasVowel = false;
            for (var i = 0; i < stemLength; i++)
            {
                if (IsVowel(_w[i]))
                {
                    hasVowel = true;
                    break;
                }
            }

            if (!hasVowel)
            {
                return;
            }

            _w.Length = stemLength;
            if (Ends("at") || Ends("bl") || Ends("iz"))
            {
                _w.Append('e');
            }
            else if (Length >= 2 && _w[Length - 1] == _w[Length - 2] && "bdfgmnprt".Contains(_w[Length - 1]))
            {
                _w.Length--;
            }
            else if (_p1 == Length && ShortV(Length))
            {
                _w.Append('e');
            }
        }

        private void Step1C()
        {
            if (Length > 0 && _w[^1] is 'y' or 'Y')
            {
                for (var i = 0; i < Length - 1; i++)
                {
                    if (IsVowel(_w[i]))
                    {
                        _w[^1] = 'i';
                        return;
                    }
                }
            }
        }

        private static readonly (string Suffix, string Replacement)[] Step2Rules =
        [
            ("tional", "tion"), ("enci", "ence"), ("anci", "ance"), ("abli", "able"), ("entli", "ent"), ("eli", "e"),
            ("izer", "ize"), ("ization", "ize"), ("ational", "ate"), ("ation", "ate"), ("ator", "ate"), ("alli", "al"),
            ("alism", "al"), ("aliti", "al"), ("fulness", "ful"), ("ousli", "ous"), ("ousness", "ous"),
            ("iveness", "ive"), ("iviti", "ive"), ("biliti", "ble"),
        ];

        private static readonly (string Suffix, string Replacement)[] Step3Rules =
        [
            ("alize", "al"), ("icate", "ic"), ("iciti", "ic"), ("ical", "ic"), ("ative", ""), ("ful", ""), ("ness", ""),
        ];

        private bool ApplyRules((string Suffix, string Replacement)[] rules, Func<string, bool> region)
        {
            (string Suffix, string Replacement)? best = null;
            foreach (var rule in rules)
            {
                if ((best is null || rule.Suffix.Length > best.Value.Suffix.Length) && Ends(rule.Suffix))
                {
                    best = rule;
                }
            }

            if (best is null || !region(best.Value.Suffix))
            {
                return false;
            }

            Replace(best.Value.Suffix, best.Value.Replacement);
            return true;
        }

        private void Step2() => ApplyRules(Step2Rules, R1);

        private void Step3() => ApplyRules(Step3Rules, R1);

        private static readonly string[] Step4Suffixes =
        [
            "al", "ance", "ence", "er", "ic", "able", "ible", "ant", "ement", "ment", "ent", "ou", "ism", "ate", "iti",
            "ous", "ive", "ize", "ion",
        ];

        private void Step4()
        {
            var matched = Match(Step4Suffixes);
            if (matched is null || !R2(matched))
            {
                return;
            }

            if (matched == "ion")
            {
                var before = Length - 4;
                if (before < 0 || _w[before] is not ('s' or 't'))
                {
                    return;
                }
            }

            _w.Length -= matched.Length;
        }

        private void Step5A()
        {
            if (Length > 0 && _w[^1] == 'e' && (_p2 <= Length - 1 || (_p1 <= Length - 1 && !ShortV(Length - 1))))
            {
                _w.Length--;
            }
        }

        private void Step5B()
        {
            if (Length >= 2 && _w[^1] == 'l' && _p2 <= Length - 1 && _w[^2] == 'l')
            {
                _w.Length--;
            }
        }
    }
}
