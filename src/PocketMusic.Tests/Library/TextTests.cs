using PocketMusic.Core.Text;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Name normalisation, sort keys, natural order and Russian number formatting.
/// </summary>
public sealed class TextTests
{
    [TestCase("Ёлка", "елка")]
    [TestCase("  The   Beatles ", "the beatles")]
    [TestCase("AC—DC – Live", "ac-dc - live")]
    [TestCase("«Кино» „Звезда“", "\"кино\" \"звезда\"")]
    [TestCase("Rock’n’Roll", "rock'n'roll")]
    [TestCase("ＡＢＣ", "abc")]
    [TestCase("a b", "a b")]
    public void Normalize_FoldsCaseYoDashesQuotesAndSpaces(string input, string expected)
    {
        Assert.That(NameNormalizer.Normalize(input), Is.EqualTo(expected));
    }

    [Test]
    public void Normalize_YoAndYe_AreEqual()
    {
        Assert.That(NameNormalizer.Normalize("Ёлка"), Is.EqualTo(NameNormalizer.Normalize("елка")));
    }

    [Test]
    public void SortName_IgnoresLeadingArticle()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SortName.Compute("The Beatles"), Is.EqualTo("1beatles"));
            Assert.That(SortName.Compute("A Tribe Called Quest"), Is.EqualTo("1tribe called quest"));
            Assert.That(SortName.Compute("The"), Is.EqualTo("1the"), "A name that is only an article keeps it.");
        });
    }

    [Test]
    public void SortName_OrdersCyrillicThenLatinThenDigits()
    {
        var names = new[] { "2Pac", "The Beatles", "Аквариум", "ABBA", "Ёлка", "!!!" };

        var sorted = names.OrderBy(SortName.Compute, StringComparer.Ordinal).ToList();

        Assert.That(sorted, Is.EqualTo(new[] { "Аквариум", "Ёлка", "ABBA", "The Beatles", "!!!", "2Pac" }));
    }

    [Test]
    public void NaturalComparer_OrdersNumbersByValue()
    {
        var names = new[] { "10 - A.mp3", "2 - B.mp3", "1 - C.mp3", "track1.mp3", "Track10.mp3", "track2.mp3" };

        var sorted = names.OrderBy(n => n, NaturalComparer.Instance).ToList();

        Assert.That(sorted, Is.EqualTo(new[] { "1 - C.mp3", "2 - B.mp3", "10 - A.mp3", "track1.mp3", "track2.mp3", "Track10.mp3" }));
    }

    [TestCase(0, "0")]
    [TestCase(999, "999")]
    [TestCase(1240, "1 240")]
    [TestCase(12400, "12 400")]
    [TestCase(1234567, "1 234 567")]
    public void Number_GroupsDigitsWithNoBreakSpaces(long value, string expected)
    {
        Assert.That(RuNumber.Format(value), Is.EqualTo(expected));
    }

    [TestCase(1, "1 трек")]
    [TestCase(2, "2 трека")]
    [TestCase(5, "5 треков")]
    [TestCase(11, "11 треков")]
    [TestCase(21, "21 трек")]
    [TestCase(104, "104 трека")]
    public void Tracks_UsesPluralForms(long count, string expected)
    {
        Assert.That(RuPlural.Track.Count(count), Is.EqualTo(expected));
    }
}
