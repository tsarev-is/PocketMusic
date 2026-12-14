using PocketMusic.Core.Search.Stemming;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Normalisation, transliteration key, layout correction, stemming and typo similarity.
/// </summary>
public sealed class TextTransformTests
{
    [TestCase("Ёлка", "елка")]
    [TestCase("Beyoncé", "beyonce")]
    [TestCase("Mötley Crüe", "motley crue")]
    [TestCase("Город — „Сад“", "город сад")]
    [TestCase("город - сад", "город сад")]
    [TestCase("«Кино»", "кино")]
    [TestCase("Don't Stop", "dont stop")]
    [TestCase("Rock’n’Roll", "rocknroll")]
    [TestCase("мой", "мой")]
    [TestCase("Й", "й")]
    [TestCase("Йорк", "йорк")]
    [TestCase("AC/DC", "ac dc")]
    [TestCase("  Simon &  Garfunkel ", "simon garfunkel")]
    [TestCase("ＡＢＣ", "abc")]
    [TestCase("", "")]
    [TestCase(null, "")]
    public void Normalize_FollowsTheSearchRules(string? input, string expected)
    {
        Assert.That(TextNormalizer.Normalize(input), Is.EqualTo(expected));
    }

    [Test]
    public void Normalize_KeepsCyrillicShortIAndYo()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TextNormalizer.Normalize("мой"), Does.Contain("й"));
            Assert.That(TextNormalizer.Normalize("Й"), Is.Not.EqualTo("и"));
            Assert.That(TextNormalizer.Normalize("ёлка"), Is.EqualTo(TextNormalizer.Normalize("елка")));
        });
    }

    [Test]
    public void Normalize_IsIdempotent()
    {
        foreach (var text in new[] { "Beyoncé — „Halo“", "Звёзды, Don't", "A.B.C" })
        {
            var once = TextNormalizer.Normalize(text);
            Assert.That(TextNormalizer.Normalize(once), Is.EqualTo(once), text);
        }
    }

    [TestCase("Ляпис Трубецкой", "liapis trubeckoi")]
    [TestCase("Lyapis Trubetskoy", "liapis trubeckoi")]
    [TestCase("Земфира", "zemfira")]
    [TestCase("zemfira", "zemfira")]
    [TestCase("Ёлка", "elka")]
    [TestCase("yolka", "elka")]
    [TestCase("Щорс", "shors")]
    [TestCase("Shchors", "shors")]
    [TestCase("Кино", "kino")]
    [TestCase("Мумий Тролль", "mumi trol")]
    public void TranslitKey_UnifiesCyrillicAndLatinSpellings(string input, string expected)
    {
        Assert.That(TranslitKey.Compute(input), Is.EqualTo(expected));
    }

    [Test]
    public void TranslitKey_GivesCyrillicAndLatinNamesTheSameKey()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TranslitKey.Compute("Ёлка"), Is.EqualTo(TranslitKey.Compute("yolka")));
            Assert.That(TranslitKey.Compute("ляпис трубецкой"), Is.EqualTo(TranslitKey.Compute("Lyapis Trubetskoy")));
            Assert.That(TranslitKey.Compute("Земфира"), Is.EqualTo(TranslitKey.Compute("Zemfira")));
        });
    }

    [TestCase("rbyj", "кино")]
    [TestCase("ьгыу", "muse")]
    [TestCase("ghbdtn", "привет")]
    [TestCase("Rbyj", "кино")]
    [TestCase("ghbdtn vbh", "привет мир")]
    public void KeyboardLayout_ConvertsHomogeneousQueries(string typed, string expected)
    {
        Assert.That(KeyboardLayout.TryConvert(typed, out var converted), Is.True);
        Assert.That(converted, Is.EqualTo(expected));
    }

    [TestCase("rbyй")]
    [TestCase("привет hello")]
    [TestCase("ab")]
    [TestCase("ac/dc")]
    [TestCase("кино2")]
    [TestCase("")]
    [TestCase("   ")]
    public void KeyboardLayout_SkipsMixedShortAndNonLetterQueries(string typed)
    {
        Assert.That(KeyboardLayout.TryConvert(typed, out _), Is.False);
    }

    [TestCase("russian")]
    [TestCase("porter")]
    public void Stemmers_MatchThousandWordsOfTheOfficialVocabulary(string language)
    {
        Func<string, string> stem = language == "russian" ? RussianStemmer.Stem : PorterStemmer.Stem;
        var rows = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Resources", "Search", "Stemming", language + ".tsv"));
        Assert.That(rows, Has.Length.EqualTo(1000));
        var wrong = new List<string>();
        foreach (var row in rows)
        {
            var parts = row.Split('\t');
            if (stem(parts[0]) != parts[1])
            {
                wrong.Add($"{parts[0]}: {stem(parts[0])} ≠ {parts[1]}");
            }
        }

        Assert.That(wrong, Is.Empty);
    }

    [Test]
    public void WordForms_ShareOneStem()
    {
        Assert.Multiple(() =>
        {
            Assert.That(WordStems.Stem("звёзды"), Is.EqualTo(WordStems.Stem("звезда")));
            Assert.That(WordStems.Stem("dreaming"), Is.EqualTo(WordStems.Stem("dreams")));
            Assert.That(WordStems.Stem("ab"), Is.EqualTo("ab"));
            Assert.That(WordStems.Stem("mp3x"), Is.EqualTo("mp3x"));
        });
    }

    [Test]
    public void JaroWinkler_ScoresTyposAboveTheThresholdAndStrangersBelow()
    {
        Assert.Multiple(() =>
        {
            Assert.That(JaroWinkler.Similarity("radiohed", "radiohead"), Is.GreaterThanOrEqualTo(0.90));
            Assert.That(JaroWinkler.Similarity("земфра", "земфира"), Is.GreaterThanOrEqualTo(0.90));
            Assert.That(JaroWinkler.Similarity("muse", "queen"), Is.LessThan(0.90));
            Assert.That(JaroWinkler.Similarity("abc", "abc"), Is.EqualTo(1));
        });
    }

    [TestCase("creeence", "creedence", 1, true)]
    [TestCase("beatels", "beatles", 1, true)]
    [TestCase("clearwatr", "clearwater", 1, true)]
    [TestCase("danger", "dancer", 1, true)]
    [TestCase("danger", "dance", 1, false)]
    [TestCase("creedens", "creedence", 2, true)]
    [TestCase("creedens", "creedence", 1, false)]
    [TestCase("", "ab", 1, false)]
    public void EditDistance_CountsTypingErrors(string a, string b, int errors, bool close)
    {
        Assert.That(EditDistance.IsWithin(a, b, errors), Is.EqualTo(close));
        Assert.That(EditDistance.IsWithin(b, a, errors), Is.EqualTo(close));
    }
}
