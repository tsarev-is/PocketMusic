using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace PocketMusic.Tests;

public sealed class UiFixturesTests
{
    [Test]
    public void EveryFixtureWithHeadlessTestsIsMarkedAndNoOtherIs()
    {
        ITest assembly = TestExecutionContext.CurrentContext.CurrentTest;
        while (assembly.Parent is { } parent) assembly = parent;
        var shards = UiFixturesAttribute.Shards(typeof(UiFixturesTests).Assembly);
        var fixtures = Fixtures(assembly).ToList();

        Assert.That(fixtures.Where(f => shards.ContainsKey(f.TypeInfo!.Type)).Select(f => f.Name), Does.Contain(nameof(LibraryUi.LibraryScreenTests)));
        Assert.Multiple(() =>
        {
            foreach (var fixture in fixtures)
            {
                var categories = fixture.Properties[PropertyNames.Category].Cast<string>().ToList();
                if (shards.TryGetValue(fixture.TypeInfo!.Type, out var shard))
                {
                    Assert.That(categories, Does.Contain(UiFixturesAttribute.Category).And.Contain(UiFixturesAttribute.Category + shard), fixture.FullName);
                    Assert.That(fixture.Properties.Get(PropertyNames.ParallelScope), Is.EqualTo(ParallelScope.None), fixture.FullName);
                }
                else
                {
                    Assert.That(categories, Has.None.StartsWith(UiFixturesAttribute.Category), fixture.FullName);
                }
            }
        });
    }

    private static IEnumerable<ITest> Fixtures(ITest test) => test is TestFixture
        ? [test]
        : test.Tests.SelectMany(Fixtures);
}
