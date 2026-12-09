using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Variants, weights and FTS5 expressions of planned queries.
/// </summary>
public sealed class QueryPlannerTests
{
    private static string Expression(QueryPlan plan, VariantKind kind, SearchKind table = SearchKind.Track) =>
        plan.Match(plan.Variants.Single(v => v.Kind == kind), table);

    [Test]
    public void Word_HasFourVariantsWithTheirWeights()
    {
        var plan = QueryPlanner.Plan("radio");
        Assert.Multiple(() =>
        {
            Assert.That(plan.Variants.Select(v => (v.Kind, v.Weight)), Is.EqualTo(new[]
            {
                (VariantKind.Original, 1.0), (VariantKind.Translit, 0.8), (VariantKind.Stems, 0.7), (VariantKind.Layout, 0.6),
            }));
            Assert.That(Expression(plan, VariantKind.Original), Is.EqualTo("{title artist album aliases tags lyrics} : (\"radio\"*)"));
            Assert.That(Expression(plan, VariantKind.Translit), Is.EqualTo("{translit} : (\"radio\"*)"));
            Assert.That(Expression(plan, VariantKind.Stems), Is.EqualTo("{stems} : (\"radio\"*)"));
            Assert.That(Expression(plan, VariantKind.Layout), Is.EqualTo("{title artist album aliases tags lyrics} : (\"кфвшщ\"*)"));
            Assert.That(plan.SubstringMatch(), Is.EqualTo("\"radio\""));
            Assert.That(plan.TypoTexts, Is.EqualTo(new[] { "radio", "кфвшщ" }));
        });
    }

    [Test]
    public void OnlyTheLastWordIsAPrefix()
    {
        var plan = QueryPlanner.Plan("Pearl Jam");
        Assert.That(Expression(plan, VariantKind.Original), Is.EqualTo("{title artist album aliases tags lyrics} : (\"pearl\" \"jam\"*)"));
    }

    [Test]
    public void ExpressionsNameTheColumnsOfEachTable()
    {
        var plan = QueryPlanner.Plan("muse");
        Assert.Multiple(() =>
        {
            Assert.That(Expression(plan, VariantKind.Original, SearchKind.Artist), Does.StartWith("{name aliases} :"));
            Assert.That(Expression(plan, VariantKind.Original, SearchKind.Album), Does.StartWith("{title artist} :"));
            Assert.That(Expression(plan, VariantKind.Original, SearchKind.Playlist), Does.StartWith("{name} :"));
            Assert.That(Expression(plan, VariantKind.Original, SearchKind.Folder), Does.StartWith("{name} :"));
        });
    }

    [Test]
    public void TranslitVariant_UsesTheKeyOfTheQuery()
    {
        var plan = QueryPlanner.Plan("ляпис трубецкой");
        Assert.That(Expression(plan, VariantKind.Translit), Is.EqualTo("{translit} : (\"liapis\" \"trubeckoi\"*)"));
    }

    [Test]
    public void StemVariant_UsesTheStemsOfTheWords()
    {
        var plan = QueryPlanner.Plan("звёзды");
        Assert.That(Expression(plan, VariantKind.Stems), Is.EqualTo("{stems} : (\"звезд\"*)"));
    }

    [Test]
    public void ShortQuery_HasOnlyTheNamePrefix()
    {
        var plan = QueryPlanner.Plan("ra");
        Assert.Multiple(() =>
        {
            Assert.That(plan.IsShort, Is.True);
            Assert.That(plan.Variants, Has.Count.EqualTo(1));
            Assert.That(Expression(plan, VariantKind.Original), Is.EqualTo("{title} : (\"ra\"*)"));
            Assert.That(Expression(plan, VariantKind.Original, SearchKind.Artist), Is.EqualTo("{name} : (\"ra\"*)"));
            Assert.That(plan.SubstringMatch(), Is.Null);
            Assert.That(plan.TypoTexts, Is.Empty);
        });
    }

    [Test]
    public void ThreeLetters_HaveSubstringsButNoTypos()
    {
        var plan = QueryPlanner.Plan("rad");
        Assert.Multiple(() =>
        {
            Assert.That(plan.SubstringMatch(), Is.EqualTo("\"rad\""));
            Assert.That(plan.TypoTexts, Is.Empty);
        });
    }

    [Test]
    public void MixedAlphabetQuery_HasNoLayoutVariant()
    {
        var plan = QueryPlanner.Plan("привет hello");
        Assert.That(plan.Variants.Select(v => v.Kind), Does.Not.Contain(VariantKind.Layout));
    }

    [TestCase("\"a\" OR b", "(\"a\" \"or\" \"b\"*)")]
    [TestCase("a AND b", "(\"a\" \"and\" \"b\"*)")]
    [TestCase("NOT x", "(\"not\" \"x\"*)")]
    [TestCase("near(a b)", "(\"near\" \"a\" \"b\"*)")]
    [TestCase("title:help", "(\"title\" \"help\"*)")]
    [TestCase("a* -b", "(\"a\" \"b\"*)")]
    public void OperatorsAndSpecialCharacters_BecomePlainWords(string query, string group)
    {
        var plan = QueryPlanner.Plan(query);
        Assert.That(Expression(plan, VariantKind.Original), Does.EndWith(": " + group));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("\"")]
    [TestCase("!?")]
    public void BlankQuery_IsEmpty(string query)
    {
        Assert.That(QueryPlanner.Plan(query).IsEmpty, Is.True);
    }
}
