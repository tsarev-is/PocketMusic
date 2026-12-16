using PocketMusic.Core.Analysis.Sound;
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

    // The rules of a mix in the first weeks.
    private static readonly EditionRules Mix = new(50) { PerArtist = EditionGenerators.MixPerArtist, Minimum = EditionGenerators.MixMinimum };

    private static int LongestRun(IReadOnlyList<DraftRow> rows, Func<DraftRow, bool> ofArtist)
    {
        var (longest, run) = (0, 0);
        foreach (var row in rows)
        {
            run = ofArtist(row) ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    [Test]
    public void FortyTracksOfOneArtistLoseNoneOfTheTenTheQuotaLetsIn()
    {
        var rows = EditionComposer.Compose(Enumerable.Range(1000, 40).Select(i => Pick(i, 1)).ToArray(), Mix with { KeepForNext = false });

        Assert.That(rows.Select(r => r.RecordingId), Is.EqualTo(Enumerable.Range(1000, 10).Select(i => (long)i)), "before, one track was left of them");
    }

    [Test]
    public void AnArtistThatRanksFirstLeavesPlacesToTheOthersAndItsTracksStandApart()
    {
        // 36 tracks of one artist rank first; four others have five tracks each.
        var ranked = Enumerable.Range(1000, 36).Select(i => Pick(i, 1)).Concat(Enumerable.Range(2000, 20).Select(i => Pick(i, 2 + i % 4))).ToArray();

        var rows = EditionComposer.Compose(ranked, Mix);

        Assert.That(rows, Has.Count.GreaterThanOrEqualTo(EditionGenerators.MixMinimum));
        Assert.That(rows.Count(r => r.RecordingId < 2000), Is.LessThanOrEqualTo((rows.Count + 1) / 2));
        Assert.That(LongestRun(rows, r => r.RecordingId < 2000), Is.EqualTo(1), "never two of the first artist in a row");
    }

    [Test]
    public void AnArtistTakesAtMostHalfOfTheEditionWhileOthersHaveTracks()
    {
        var ranked = Enumerable.Range(1000, 30).Select(i => Pick(i, 1)).Concat(Enumerable.Range(2000, 30).Select(i => Pick(i, i))).ToArray();

        var rows = EditionComposer.Compose(ranked, new EditionRules(20) { KeepForNext = false });

        Assert.That(rows, Has.Count.EqualTo(20));
        Assert.That(rows.Count(r => r.RecordingId < 2000), Is.EqualTo(10));
        Assert.That(LongestRun(rows, r => r.RecordingId < 2000), Is.EqualTo(1));
    }

    [Test]
    public void WhenTheOthersAreTooFewNoTrackIsLeftOutAndTheRunsAreEven()
    {
        // «Радар релизов»: six tracks of new albums of one artist and two of others.
        var ranked = Enumerable.Range(1000, 6).Select(i => Pick(i, 1, album: i / 2)).Concat([Pick(2000, 2), Pick(2001, 3)]).ToArray();

        var rows = EditionComposer.Compose(ranked, new EditionRules(30) { KeepForNext = false });

        Assert.That(rows, Has.Count.EqualTo(8));
        Assert.That(LongestRun(rows, r => r.RecordingId < 2000), Is.EqualTo(2), "two, two and two between the others");
        Assert.That(rows[0].RecordingId, Is.LessThan(2000));
    }

    [Test]
    public void AnOrderBySoundAlsoKeepsEveryTrack()
    {
        var ranked = Enumerable.Range(1000, 6).Select(i => Pick(i, 1)).Concat([Pick(2000, 2), Pick(2001, 3)]).ToArray();
        var sound = ranked.ToDictionary(p => p.Row.RecordingId,
            p => new SoundTraits([1], SoundSeeds.CalmMoods, 0.5, 1 + p.Row.RecordingId % 9, 5, 100 + p.Row.RecordingId % 7));

        var rows = EditionComposer.Compose(ranked, new EditionRules(30) { KeepForNext = false }, sound: sound);

        Assert.That(rows.Select(r => r.RecordingId), Is.EquivalentTo(ranked.Select(p => p.Row.RecordingId)));
        Assert.That(LongestRun(rows, r => r.RecordingId < 2000), Is.EqualTo(2));
    }

    // The three cases gave one, one and no row: now every row the plan makes room for stays, and the mix stays shorter than the
    // shortest one, so it does not come out (EditionGeneratorTests).
    [TestCase(40, 0, false, 7)]
    [TestCase(36, 4, false, 10)]
    [TestCase(40, 0, true, 7)]
    public void TheCasesOfTheShortMixLoseNoRow(int ofOne, int others, bool firstOfYesterday, int expected)
    {
        var ranked = Enumerable.Range(1000, ofOne).Select(i => Pick(i, 1, repeated: firstOfYesterday && i == 1000))
            .Concat(Enumerable.Range(2000, others).Select(i => Pick(i, i))).ToArray();

        var rows = EditionComposer.Compose(ranked, Mix);

        Assert.That(rows, Has.Count.EqualTo(expected));
        Assert.That(rows, Has.Count.LessThan(EditionGenerators.MixMinimum));
        Assert.That(LongestRun(rows, r => r.RecordingId is >= 1000 and < 2000), Is.LessThanOrEqualTo(others == 0 ? expected : 2));
    }

    [Test]
    public void TheNextDayCountsTheNewTracksThatTheRepeatsOfAnArtistRankAbove()
    {
        // Yesterday's mix of a facet: eight of A, five of B and two of C. Twelve more of A and three of C are new.
        EditionPick[] ranked =
        [
            .. Enumerable.Range(1, 8).Select(i => Pick(i, 1, repeated: true)), .. Enumerable.Range(1000, 12).Select(i => Pick(i, 1)),
            .. Enumerable.Range(11, 5).Select(i => Pick(i, 2, repeated: true)), .. Enumerable.Range(21, 2).Select(i => Pick(i, 3, repeated: true)),
            .. Enumerable.Range(2000, 3).Select(i => Pick(i, 3)),
        ];

        var rows = EditionComposer.Compose(ranked, Mix);

        Assert.That(rows, Has.Count.EqualTo(EditionGenerators.MixMinimum), "before, the plan saw five new tracks and made ten rows");
        Assert.That(rows.Count(r => r.RecordingId < 1000), Is.LessThanOrEqualTo(rows.Count / 2));
        Assert.That(LongestRun(rows, r => r.RecordingId is < 11 or (>= 1000 and < 2000)), Is.EqualTo(1));
    }

    [Test]
    public void TheRepeatsGiveWayWhenTheyWouldPutOneArtistTwiceInARow()
    {
        // «Радар релизов»: A of last week ranks first; two new tracks of A, and B and C of last week.
        EditionPick[] ranked = [Pick(1, 1, repeated: true), Pick(1000, 1), Pick(1001, 1), Pick(2, 2, repeated: true), Pick(3, 3, repeated: true)];

        var rows = EditionComposer.Compose(ranked, new EditionRules(30) { KeepForNext = false });

        Assert.That(rows.Select(r => r.RecordingId), Is.EquivalentTo(new long[] { 1000, 1001, 2, 3 }));
        Assert.That(LongestRun(rows, r => r.RecordingId >= 1000), Is.EqualTo(1));
    }

    [Test]
    public void WithoutASoundACollaborationStillFindsItsPlace()
    {
        static EditionPick Of(long id, params long[] artists) => new(new DraftRow(new ExposureEntry("library", 1, null, null, id), id), artists, null, false);
        EditionPick[] ranked = [Of(1, 3), Of(2, 1, 2), Of(3, 2), Of(4, 1)];

        var rows = EditionComposer.Compose(ranked, new EditionRules(4) { LimitRepeats = false });

        var artists = ranked.ToDictionary(p => p.Row.RecordingId, p => p.Artists);
        Assert.That(rows.Select(r => r.RecordingId), Is.EquivalentTo(new long[] { 1, 2, 3, 4 }));
        Assert.That(rows.Zip(rows.Skip(1)), Has.None.Matches<(DraftRow A, DraftRow B)>(p => artists[p.A.RecordingId].Intersect(artists[p.B.RecordingId]).Any()));
    }

    [Test]
    public void AMixKeepsItsNumberWhileItsArtistsAndItsFamilyStay()
    {
        var last = new Dictionary<int, (HashSet<long>, GenreFamily?)> { [1] = ([1, 2, 3], GenreFamily.Rock), [3] = ([10, 11, 12, 13], GenreFamily.Rock), [4] = ([20, 21], null) };

        var slots = EditionGenerators.Slots([([10, 11, 12, 14], GenreFamily.Rock), ([1, 2, 3, 4], GenreFamily.Rock), ([20, 21], GenreFamily.Rock)], last);
        Assert.That(slots, Is.EqualTo(new[] { 3, 1, 2 }), "the third and the first stay, the new one takes the free number, also beside a mix made before the families");

        // The same artists played rock in the first mix and electronic music in the second: the electronic mix keeps the second number.
        var both = new Dictionary<int, (HashSet<long>, GenreFamily?)> { [1] = ([1, 2, 3], GenreFamily.Rock), [2] = ([1, 2, 3], GenreFamily.Electronic) };
        Assert.That(EditionGenerators.Slots([([1, 2, 3], GenreFamily.Electronic)], both), Is.EqualTo(new[] { 2 }));
    }
}
