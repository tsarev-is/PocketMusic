using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;

namespace PocketMusic.Tests.Recommendations;

public sealed class EditionComposerTests
{
    private static EditionPick Pick(long id, long artist, bool repeated = false, long? album = null, bool lessPlayed = false) =>
        new(new DraftRow(new ExposureEntry("library", 1, null, null, id), id), [artist], album, repeated, lessPlayed);

    private static EditionPick[] Pool(int fresh, int repeated) =>
        [.. Enumerable.Range(1, repeated).Select(i => Pick(i, i, true)), .. Enumerable.Range(1000, fresh).Select(i => Pick(i, i))];

    private static int Repeated(IEnumerable<DraftRow> rows) => rows.Count(r => r.RecordingId < 1000);

    [Test]
    public void WithEnoughTracksAtMostThirtyPercentReturn()
    {
        var rows = EditionComposer.Compose(Pool(fresh: 150, repeated: 50), new EditionRules(50));

        Assert.That(rows, Has.Count.EqualTo(50));
        Assert.That(Repeated(rows), Is.LessThanOrEqualTo(15), "the previous edition ranks first, and still only 15 of it return");
    }

    [Test]
    public void ASmallPoolMakesAShorterEditionThatRepeatsAtMostHalf()
    {
        var rows = EditionComposer.Compose(Pool(fresh: 13, repeated: 27), new EditionRules(50));

        Assert.That(rows, Has.Count.InRange(20, 49), "40 tracks do not fill an edition of 50");
        Assert.That(Repeated(rows), Is.LessThanOrEqualTo(rows.Count / 2));
    }

    private static readonly EditionRules News = new(30) { KeepForNext = false };

    [Test]
    public void NewsDoNotWaitForTheNextEdition()
    {
        Assert.That(EditionComposer.Compose(Pool(fresh: 3, repeated: 0), new EditionRules(30)), Has.Count.EqualTo(2));
        Assert.That(EditionComposer.Compose(Pool(fresh: 3, repeated: 0), News), Has.Count.EqualTo(3));
        Assert.That(Repeated(EditionComposer.Compose(Pool(fresh: 3, repeated: 9), News)), Is.EqualTo(3), "and still at most half of the edition returns");
    }

    [Test]
    public void AnEmptyPoolMakesNothing() => Assert.That(EditionComposer.Compose([], new EditionRules(50)), Is.Empty);

    [TestCase(200, 0, 50)]
    [TestCase(35, 50, 50)]
    [TestCase(10, 20, 50)]
    [TestCase(3, 1, 30)]
    public void ThePlanNeverBreaksTheShareOfRepeats(int fresh, int repeated, int count)
    {
        var (size, repeats) = EditionComposer.Plan(fresh, repeated, new EditionRules(count));

        Assert.That(size, Is.InRange(1, count));
        Assert.That(repeats, Is.LessThanOrEqualTo(size * (size == count ? EditionComposer.RepeatShare : EditionComposer.SmallPoolRepeatShare)));
        Assert.That(fresh + Math.Min(repeats, repeated), Is.GreaterThanOrEqualTo(size), "there are tracks for every place");
    }

    [Test]
    public void AnArtistAndAnAlbumHaveTheirQuotasAndTwoTracksOfOneArtistNeverStandTogether()
    {
        var ranked = Enumerable.Range(1000, 10).Select(i => Pick(i, 1, album: i % 2)).Concat(Enumerable.Range(2000, 10).Select(i => Pick(i, i, album: i))).ToArray();

        var rows = EditionComposer.Compose(ranked, new EditionRules(30) { PerArtist = 2, PerAlbum = 1, LimitRepeats = false });

        Assert.That(rows.Count(r => r.RecordingId < 2000), Is.EqualTo(2), "two tracks of the artist, from two albums");
        var places = rows.Select((r, i) => (r, i)).Where(p => p.r.RecordingId < 2000).Select(p => p.i).ToArray();
        Assert.That(places[1] - places[0], Is.GreaterThan(1));
    }

    [Test]
    public void WithNothingNewThereIsNoEdition()
    {
        Assert.That(EditionComposer.Compose(Pool(fresh: 0, repeated: 20), new EditionRules(30)), Is.Empty);
        Assert.That(EditionComposer.Compose(Pool(fresh: 0, repeated: 20), News), Is.Empty);

        // The only new track cannot stand apart from the others of its artist.
        EditionPick[] one = [Pick(1, 1, true), Pick(2, 1, true), Pick(1000, 1)];
        var rows = EditionComposer.Compose(one, News);
        Assert.That(Repeated(rows) * 2, Is.LessThanOrEqualTo(rows.Count));
    }

    [TestCase(30, 25)]
    [TestCase(80, 40)]
    [TestCase(25, 25)]
    [TestCase(12, 8)]
    public void AMinimumIsFilledWhenThereIsEnough(int pool, int expected) =>
        Assert.That(EditionComposer.Compose(Pool(pool, 0), new EditionRules(40) { Minimum = 25 }), Has.Count.EqualTo(expected));

    [Test]
    public void AMinimumNeverBreaksTheShareOfRepeats()
    {
        var rows = EditionComposer.Compose(Pool(fresh: 5, repeated: 25), new EditionRules(40) { Minimum = 25 });

        Assert.That((rows.Count, Repeated(rows)), Is.EqualTo((10, 5)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SevenFamiliarToThreeLessPlayedWithQuotasAndRepeats(bool repeats)
    {
        // The familiar ones rank first; three artists among them have more than the quota lets in, and the best of both were there yesterday.
        var familiar = Enumerable.Range(0, 120).Select(i => Pick(repeats && i < 40 ? i + 1 : 1000 + i, i < 60 ? i % 3 : i, repeats && i < 40));
        var less = Enumerable.Range(0, 60).Select(i => Pick(repeats && i < 20 ? i + 500 : 5000 + i, 500 + i % 12, repeats && i < 20, lessPlayed: true));

        var rows = EditionComposer.Compose([.. familiar, .. less], new EditionRules(50) { PerArtist = 10, LessPlayedShare = 0.3 });

        Assert.That(rows, Has.Count.EqualTo(50));
        Assert.That(rows.Count(r => r.RecordingId is >= 500 and < 1000 or >= 5000), Is.EqualTo(15));
        Assert.That(Repeated(rows), Is.LessThanOrEqualTo(15));
    }

    [Test]
    public void OneShareGivesItsPlacesToTheOtherWhenItRunsOut()
    {
        var rows = EditionComposer.Compose([.. Enumerable.Range(1000, 100).Select(i => Pick(i, i)), Pick(5000, 5000, lessPlayed: true)], new EditionRules(50) { LessPlayedShare = 0.3 });

        Assert.That(rows, Has.Count.EqualTo(50));
        Assert.That(rows.Count(r => r.RecordingId == 5000), Is.EqualTo(1));
    }

    [Test]
    public void AMixKeepsItsNumberWhileItsArtistsStay()
    {
        var last = new Dictionary<int, HashSet<long>> { [1] = [1, 2, 3], [3] = [10, 11, 12, 13] };

        var slots = EditionGenerators.Slots([[10, 11, 12, 14], [1, 2, 3, 4], [20, 21]], last);

        Assert.That(slots, Is.EqualTo(new[] { 3, 1, 2 }), "the third and the first stay, the new one takes the free number");
    }
}
