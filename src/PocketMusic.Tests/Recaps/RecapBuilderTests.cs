using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Tests.Recaps;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class RecapBuilderTests
{
    private RecapRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await RecapRig.CreateAsync(40);

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task MinutesHaveEverythingThatSoundedAndOnlyCountedListensMakePlacesAndDays()
    {
        await _rig.PlayAsync(1, "2026-02-03T10:00", times: 6);
        await _rig.PlayAsync(2, "2026-02-04T10:00", times: 4);
        await _rig.PlayAsync(3, "2026-02-05T10:00", times: 20, played: 60_000);
        await _rig.PlayAsync(4, "2026-02-06T10:00", played: 250_000, duration: 3_600_000);
        await _rig.PlayAsync(5, "2026-01-31T23:59");
        await _rig.PlayAsync(6, "2026-03-01T00:00");

        var data = _rig.Month("2026-02-01");

        Assert.Multiple(() =>
        {
            Assert.That(data.PlayedMs, Is.EqualTo(10 * 180_000 + 20 * 60_000 + 250_000));
            Assert.That(data.Plays, Is.EqualTo(11), "more than four minutes of an hour count too");
            Assert.That(data.Days, Is.EqualTo(3), "a day of skips is no day with music");
            Assert.That(data.Tracks.Select(t => t.Id), Is.EqualTo(new[] { 1, 2, 4 }));
            Assert.That(data.Artists.Select(a => (a.Id, a.Plays)), Is.EqualTo(new[] { (2L, 6L), (1L, 5L) }));
            Assert.That(data.Artists[0].PlayedMs, Is.EqualTo(6 * 180_000 + 20 * 60_000), "the minutes of an artist have the skips too");
            Assert.That(data.Albums.Select(a => a.Id), Is.EqualTo(new[] { 1, 2, 4 }));
            Assert.That(data.Months, Is.Empty);
        });
    }

    [Test]
    public async Task ImportsAndPreviewsAreLeftOutAndASessionOutsideTheTasteIsCounted()
    {
        await _rig.PlayAsync(1, "2026-02-03T10:00", times: 10);
        await _rig.PlayAsync(2, "2026-02-03T10:00", times: 50, surface: "import");
        await _rig.PlayAsync(4, "2026-02-03T10:00", times: 50, surface: "preview");
        await _rig.PlayAsync(6, "2026-02-03T10:00", times: 50);
        await _rig.RunAsync("UPDATE play_event SET history_import_id = 1 WHERE track_id = 6; UPDATE play_event SET excluded = 1 WHERE track_id = 1");

        var data = _rig.Month("2026-02-01");

        Assert.That((data.PlayedMs, data.Plays), Is.EqualTo((1_800_000L, 10L)));
        Assert.That(data.Artists.Select(a => a.Id), Is.EqualTo(new[] { 2 }));
        Assert.That(_rig.Library.Read(RecapBuilder.FirstDay), Is.EqualTo(new DateOnly(2026, 2, 3)));
    }

    [Test]
    public async Task AHiddenTrackLeavesItsMinutesAndHasNoPlace()
    {
        await _rig.PlayAsync(1, "2026-02-03T10:00", times: 30);
        await _rig.PlayAsync(2, "2026-02-04T10:00", times: 5);
        await _rig.RunAsync("UPDATE track SET hidden_at = 1 WHERE id = 1");

        var data = _rig.Month("2026-02-01");

        Assert.That((data.PlayedMs, data.Plays), Is.EqualTo((35 * 180_000L, 35L)));
        Assert.That(data.Tracks.Select(t => t.Id), Is.EqualTo(new[] { 2 }));
        Assert.That(data.Artists.Select(a => a.Id), Is.EqualTo(new[] { 1 }));
        Assert.That(data.Albums.Select(a => a.Id), Is.EqualTo(new[] { 2 }));
        Assert.That(data.NewArtists, Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public async Task EqualPlacesAreDecidedByTimeThenByNameThenByNumber()
    {
        await _rig.PlayAsync(1, "2026-02-03T10:00", times: 3, played: 130_000);
        await _rig.PlayAsync(7, "2026-02-04T10:00", times: 3, played: 130_000);
        await _rig.PlayAsync(5, "2026-02-05T10:00", times: 3, played: 130_000);
        await _rig.PlayAsync(9, "2026-02-06T10:00", times: 3, played: 200_000);
        await _rig.RunAsync("UPDATE track SET title_norm = 'aaa' WHERE id = 7; UPDATE recording SET title = 'Aaa' WHERE id = 7");

        Assert.That(_rig.Month("2026-02-01").Tracks.Select(t => t.Id), Is.EqualTo(new[] { 9, 7, 1, 5 }));
    }

    [Test]
    public async Task FirstHeardIsTheFirstCountedListenEver()
    {
        await _rig.PlayAsync(1, "2026-01-10T10:00", played: 30_000);
        await _rig.PlayAsync(2, "2026-01-10T11:00");
        await _rig.PlayAsync(1, "2026-02-03T10:00", times: 10);
        await _rig.PlayAsync(2, "2026-02-03T12:00", times: 10);
        await _rig.PlayAsync(1, "2026-03-03T10:00", times: 10);

        var (february, march) = (_rig.Month("2026-02-01"), _rig.Month("2026-03-01"));

        Assert.That(february.NewArtists, Is.EqualTo(new[] { 2 }), "a skip in January was no first listen");
        Assert.That(march.NewArtists, Is.Empty);
    }

    [Test]
    public async Task ADayIsTheOneOnTheWallWhereThePhoneWas()
    {
        // 23:30 in Vladivostok on the 28th is still the afternoon there for UTC; 00:30 in New York on the 1st is the morning of the 1st for UTC.
        await _rig.PlayAsync(1, "2026-02-28T23:00", times: 10, offset: 600);
        await _rig.PlayAsync(2, "2026-01-31T23:30", offset: -300);
        await _rig.PlayAsync(2, "2026-03-01T00:30", offset: 600);

        var data = _rig.Month("2026-02-01");

        Assert.That((data.Plays, data.Days, data.BestDay), Is.EqualTo((10L, 1, (DateOnly?)new DateOnly(2026, 2, 28))));
    }

    [Test]
    public async Task AStreakGoesOverMidnightAndALeapDay()
    {
        foreach (var day in new[] { "2028-02-27T23:59", "2028-02-28T00:01", "2028-02-29T12:00", "2028-03-01T00:00", "2028-03-03T10:00", "2028-03-04T10:00" })
        {
            await _rig.PlayAsync(1, day);
        }

        await _rig.PlayAsync(1, "2028-03-02T10:00", played: 1000);
        var data = _rig.Build(RecapPeriod.Year(2028));

        Assert.That((data.Days, data.Streak), Is.EqualTo((6, 4)));
        Assert.That(RecapBuilder.LongestStreak([]), Is.Zero);
    }

    [Test]
    public async Task AYearHasItsBestDayGenresMonthsAndAHundredTracks()
    {
        await _rig.PlayAsync(1, "2026-02-14T10:00", times: 30);
        await _rig.PlayAsync(2, "2026-05-01T10:00", times: 25);
        await _rig.PlayAsync(3, "2026-05-02T10:00", times: 20);
        await _rig.PlayAsync(4, "2026-12-31T10:00", times: 10);
        await _rig.RunAsync("INSERT INTO track_genre VALUES (1, 'Rock'), (3, 'rock'), (2, 'Инди'), (6, 'Джаз'), (8, 'Джаз'), (10, 'Инди')");

        var data = _rig.Build(RecapPeriod.Year(2026, new DateOnly(2026, 12, 30)));

        Assert.Multiple(() =>
        {
            Assert.That(data.Plays, Is.EqualTo(75), "the last day is not over yet");
            Assert.That((data.BestDay, data.BestDayMs), Is.EqualTo(((DateOnly?)new DateOnly(2026, 2, 14), 30 * 180_000L)));
            Assert.That(data.Months.Select(ms => ms / 180_000), Is.EqualTo(new[] { 0, 30, 0, 0, 45, 0, 0, 0, 0, 0, 0, 0 }));
            Assert.That(data.Genres.Select(g => (g.Genre, g.PlayedMs / 180_000)), Is.EqualTo(new[] { ("Rock", 50L), ("Инди", 25L) }));
        });

        // A track without a genre takes the one its artist has most often.
        var whole = _rig.Build(RecapPeriod.Year(2026));
        Assert.That(whole.Genres.Select(g => (g.Genre, g.PlayedMs / 180_000)), Is.EqualTo(new[] { ("Rock", 50L), ("Инди", 25L), ("Джаз", 10L) }));
    }

    [TestCase(9, true)]
    [TestCase(10, false)]
    public async Task AMonthBelowTenListensHasNoTops(int listens, bool few)
    {
        await _rig.PlayAsync(1, "2026-02-03T10:00", times: listens);
        var data = _rig.Month("2026-02-01");
        Assert.That(data.Few, Is.EqualTo(few));
        Assert.That(data.PlayedMs, Is.EqualTo(listens * 180_000L));
        Assert.That(data.Tracks, few ? Is.Empty : Is.Not.Empty);
    }

    [TestCase(49, true)]
    [TestCase(50, false)]
    public async Task AYearBelowFiftyListensHasOnlyNumbers(int listens, bool few)
    {
        await _rig.PlayAsync(1, "2026-02-03T10:00", times: listens);
        var data = _rig.Build(RecapPeriod.Year(2026));
        Assert.That(data.Few, Is.EqualTo(few));
        Assert.That((data.Days, data.Streak, data.BestDay), Is.EqualTo((1, 1, (DateOnly?)new DateOnly(2026, 2, 3))));
        Assert.That(data.Artists.Count + data.Tracks.Count + data.NewArtists.Count, few ? Is.Zero : Is.Positive);
    }

    [Test]
    public async Task TheFirstDayIsTheEarliestOnTheWallAndNotTheEarliestMoment()
    {
        // 01:00 of 1 March in Kiritimati is 11:00 of 28 February for UTC; an hour later it is still the night of the 28th on Midway.
        await _rig.PlayAsync(1, "2026-03-01T01:00", offset: 840);
        await _rig.PlayAsync(2, "2026-02-28T01:00", offset: -660);

        Assert.That(_rig.Library.Read(RecapBuilder.FirstDay), Is.EqualTo(new DateOnly(2026, 2, 28)));
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(1), "February has its recap");
    }
}
