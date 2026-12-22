using PocketMusic.Core.Lyrics;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The time marks of LRC other programs write.
/// </summary>
public sealed class LrcParserTests
{
    [Test]
    public void TheMarksOfTheWordsAreNotShown()
    {
        var lines = LrcParser.Parse("[00:12.00]<00:12.00> Утренний <00:12.80>трамвай <00:13.40>идёт\n[00:15.00]I <3 you");
        Assert.That(lines.Select(l => (l.Time.TotalSeconds, l.Text)), Is.EqualTo(new[] { (12d, "Утренний трамвай идёт"), (15d, "I <3 you") }));
    }

    [TestCase("[00:12.00]<00:12.00>Hello<00:12.50> world", "Hello world")]
    [TestCase("[00:12.00]<00:12.00> Hello <00:12.50> <00:12.60> world <00:13.00>", "Hello world")]
    [TestCase("[00:12.00]<00:12.00>Ut<00:12.50>ren<00:12.70>ny", "Utrenny")]
    public void ASpaceOnEitherSideOfAMarkPartsTheWords(string text, string expected) =>
        Assert.That(LrcParser.Parse(text).Single().Text, Is.EqualTo(expected));

    [Test]
    public void SeveralMarksOfALineMayStandApart()
    {
        var lines = LrcParser.Parse("[00:20.00] [00:12.00] Припев");
        Assert.That(lines.Select(l => (l.Time.TotalSeconds, l.Text)), Is.EqualTo(new[] { (12d, "Припев"), (20d, "Припев") }));
    }
}
