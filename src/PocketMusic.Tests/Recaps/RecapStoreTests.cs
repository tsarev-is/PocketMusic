using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Library.Indexing;

namespace PocketMusic.Tests.Recaps;

/// <summary>
/// The issues of the recaps over a real library: when they are made, what «Главная» and the archive show, and the playlists.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class RecapStoreTests
{
    private RecapRig _rig = null!;

    private RecapStore Store => _rig.Store;

    [SetUp]
    public async Task SetUp() => _rig = await RecapRig.CreateAsync(120);

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private async Task<string[]> ShelfAsync() => (await Store.ShelfAsync()).Select(r => r.Title + (r.Delayed ? " (late)" : string.Empty)).ToArray();

    private async Task<string[]> ArchiveAsync() => (await Store.ArchiveAsync()).Select(r => r.Title).ToArray();

    private async Task PlayManyAsync(string day, int tracks, int firstTimes = 1)
    {
        for (var i = 1; i <= tracks; i++)
        {
            await _rig.PlayAsync(i, day, times: i == 1 ? firstTimes : 1);
        }
    }

    [Test]
    public async Task OnTheFirstOfMarchFebruaryIsOutWithAPlaylistOfTwentyFiveTracks()
    {
        await PlayManyAsync("2026-02-10T10:00", 30, firstTimes: 18);
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(1));

        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги февраля" }));
        var recap = await _rig.OpenAsync(RecapKind.Month);
        Assert.Multiple(() =>
        {
            Assert.That((recap.Data.Plays, recap.Data.PlayedMs), Is.EqualTo((47L, 47 * 180_000L)));
            Assert.That(recap.Artists.Select(a => (a.Name, a.Plays)), Is.EqualTo(new[] { ("Pearl Jam", 32L), ("Земфира", 15L) }));
            Assert.That(recap.Albums, Has.Count.EqualTo(5));
            Assert.That(recap.Albums[0].Artist, Is.EqualTo("Pearl Jam"));
            Assert.That(recap.Tracks, Has.Count.EqualTo(25));
            Assert.That((recap.Tracks[0].Name, recap.Tracks[0].Artist, recap.Tracks[0].Plays), Is.EqualTo(("Song 000001", "Pearl Jam", 18L)));
            Assert.That(recap.NewArtists.Select(a => a.Name), Is.EqualTo(new[] { "Pearl Jam", "Земфира" }));
            Assert.That(_rig.Library.Count("SELECT count(*) FROM playlist_item WHERE playlist_id = " + recap.PlaylistId), Is.EqualTo(25));
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT name || '|' || kind || '|' || source FROM playlist WHERE id = @id", ("@id", recap.PlaylistId))),
                Is.EqualTo("Итоги февраля|generated|recap.month"));
        });

        // The reason of a place says how often the track was played; a recap is no recommendation and leaves nothing in the measures.
        var exposures = new ExposureLog(_rig.Library.Writer, _rig.Library.Time, new ExcludedSession(_rig.Library.Time));
        var (_, reasons) = await exposures.ReasonsAsync(recap.PlaylistId!.Value);
        Assert.That(PocketMusic.Texts.RecommendationTexts.Reason(reasons[1]), Is.EqualTo("Топ: 18 прослушиваний"));
        await exposures.ShownAsync(recap.PlaylistId.Value, [1, 2]);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM exposure"), Is.Zero);
        Assert.That(await _rig.RunDueAsync(), Is.Zero, "a month is made once");
    }

    [Test]
    public async Task AMonthStaysOnHomeForSevenDaysAndInTheArchiveForGood()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 12);
        await _rig.RunDueAsync();

        _rig.At("2026-03-08T11:59");
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги февраля" }));
        var changed = 0;
        Store.Changed += () => changed++;
        await Store.RefreshShelfAsync();
        Assert.That(changed, Is.Zero);
        _rig.At("2026-03-09T12:00");
        await Store.RefreshShelfAsync();

        Assert.That(changed, Is.EqualTo(1), "time alone takes it off the screen");
        Assert.That(await ShelfAsync(), Is.Empty);
        Assert.That(await ArchiveAsync(), Is.EqualTo(new[] { "Итоги февраля" }));
    }

    [Test]
    public async Task ALateMonthShowsTheOneBeforeWithAMarkUntilTheAppMakesUpForIt()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 12);
        await _rig.RunDueAsync();
        await _rig.PlayAsync(2, "2026-03-20T10:00", times: 12);

        _rig.At("2026-04-01T05:59");
        Assert.That(await _rig.RunDueAsync(), Is.Zero);
        Assert.That(await ShelfAsync(), Is.Empty);

        // The phone was off at six and comes on the next day.
        _rig.At("2026-04-02T09:00");
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги февраля (late)" }));
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(1));
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги марта" }));
        Assert.That(await ArchiveAsync(), Is.EqualTo(new[] { "Итоги марта", "Итоги февраля" }));
    }

    [Test]
    public async Task MonthsMissedInARowAreAllMadeAndAMonthBeforeTheFirstListenIsNot()
    {
        Assert.That(await _rig.RunDueAsync(), Is.Zero, "nothing was played yet");
        await _rig.PlayAsync(1, "2026-03-10T10:00", times: 12);
        _rig.At("2026-06-15T09:00");

        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(3));
        Assert.That(await ArchiveAsync(), Is.EqualTo(new[] { "Итоги мая", "Итоги апреля", "Итоги марта" }));
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги мая" }));
    }

    [Test]
    public async Task AMonthWithFourListensHasNoPlaylist()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 4);
        await _rig.RunDueAsync();

        var recap = await _rig.OpenAsync(RecapKind.Month);
        Assert.That((recap.Data.Few, recap.PlaylistId, recap.Tracks.Count), Is.EqualTo((true, (long?)null, 0)));
        Assert.That(recap.Data.PlayedMs, Is.EqualTo(4 * 180_000));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM playlist"), Is.Zero);
        Assert.That(await _rig.RunDueAsync(), Is.Zero);
    }

    [Test]
    public async Task TheYearGrowsThroughDecemberInOnePlaylistAndEndsOnNewYearsDay()
    {
        await PlayManyAsync("2026-11-10T10:00", 110, firstTimes: 5);
        await _rig.PlayAsync(2, "2026-12-09T23:50", times: 1);
        await _rig.PlayAsync(2, "2026-12-10T05:00", times: 1);
        _rig.At("2026-12-01T06:00");
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(2));
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги ноября", "Мой 2026" }));
        var first = await _rig.OpenAsync(RecapKind.Year);
        Assert.That((first.Data.Plays, first.Period.End, first.Tracks.Count), Is.EqualTo((114L, new DateOnly(2026, 11, 30), 100)));

        _rig.At("2026-12-10T06:00");
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Мой 2026 (late)" }));
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(1));
        var tenth = await _rig.OpenAsync(RecapKind.Year);
        Assert.That((tenth.Id, tenth.PlaylistId, tenth.Data.Plays, tenth.Period.End), Is.EqualTo((first.Id, first.PlaylistId, 115L, new DateOnly(2026, 12, 9))), "through yesterday");
        Assert.That(_rig.Library.Count("SELECT count(*) FROM playlist WHERE source = 'recap.year'"), Is.EqualTo(1));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM playlist_item WHERE playlist_id = " + tenth.PlaylistId), Is.EqualTo(100));

        await _rig.PlayAsync(3, "2026-12-31T23:30", times: 1);
        _rig.At("2027-01-01T06:00");
        await _rig.RunDueAsync();
        var last = await _rig.OpenAsync(RecapKind.Year);
        Assert.That((last.Id, last.Data.Plays, last.Period.End), Is.EqualTo((first.Id, 117L, new DateOnly(2026, 12, 31))));
        Assert.That(last.Data.Days, Is.EqualTo(4));

        _rig.At("2027-01-31T20:00");
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Мой 2026" }));
        _rig.At("2027-02-01T00:00");
        Assert.That(await ShelfAsync(), Is.Empty);
        Assert.That(await _rig.RunDueAsync(), Is.Zero);
    }

    [Test]
    public async Task AYearLeftUnfinishedInDecemberIsFinishedWhenTheAppOpensInMarch()
    {
        await _rig.PlayAsync(1, "2026-12-05T10:00", times: 60);
        _rig.At("2026-12-20T09:00");
        await _rig.RunDueAsync();
        await _rig.PlayAsync(1, "2026-12-25T10:00", times: 3);
        _rig.At("2027-03-15T09:00");
        await _rig.RunDueAsync();

        var year = await _rig.OpenAsync(RecapKind.Year);
        Assert.That((year.Data.Plays, year.Period.End), Is.EqualTo((63L, new DateOnly(2026, 12, 31))));
        Assert.That(await ArchiveAsync(), Is.EqualTo(new[] { "Итоги февраля", "Итоги января", "Мой 2026", "Итоги декабря" }));
    }

    [Test]
    public async Task AFlightToTheWestNeitherHidesNorRepeatsAnIssue()
    {
        _rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("msk", TimeSpan.FromHours(3), "msk", "msk"));
        await _rig.PlayAsync(1, "2026-03-10T10:00", times: 12);
        _rig.At("2026-04-01T07:00");
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(1));

        _rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("ny", TimeSpan.FromHours(-5), "ny", "ny"));
        Assert.That(_rig.Library.Time.GetLocalNow().Month, Is.EqualTo(3));
        Assert.That(await _rig.RunDueAsync(), Is.Zero);
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги марта" }));
    }

    [Test]
    public async Task WhatIsHiddenLaterLeavesAnOldRecapAndAMergedArtistStays()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 12);
        await _rig.PlayAsync(3, "2026-02-10T13:00", times: 6);
        await _rig.PlayAsync(2, "2026-02-11T10:00", times: 5);
        await _rig.RunDueAsync();
        await _rig.RunAsync("UPDATE track SET hidden_at = 1 WHERE id = 1");

        var recap = await _rig.OpenAsync(RecapKind.Month);
        Assert.That(recap.Tracks.Select(t => t.Id), Is.EqualTo(new[] { 3, 2 }));
        Assert.That(recap.Albums.Select(a => a.Id), Is.EqualTo(new[] { 3, 2 }));
        Assert.That(recap.Artists, Has.Count.EqualTo(2), "they have other tracks");

        await _rig.Library.Writer.ExecuteAsync(c => ArtistMerge.MoveReferences(c, "artist", 1, 2));
        recap = await _rig.OpenAsync(RecapKind.Month);
        Assert.That(recap.Artists.Select(a => (a.Id, a.Plays)), Is.EqualTo(new[] { (2L, 23L) }));
        Assert.That(recap.NewArtists, Has.Count.EqualTo(1));
        await _rig.Library.Writer.ExecuteAsync(c => ArtistMerge.MoveReferences(c, "album", 2, 4));
        Assert.That((await _rig.OpenAsync(RecapKind.Month)).Albums.Select(a => a.Id), Is.EqualTo(new[] { 3, 4 }));
    }

    [Test]
    public async Task ALostPlaylistIsMadeAgainAndANumberTakenByAnotherOneIsNotTouched()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 12);
        await _rig.RunDueAsync();
        var lost = (await _rig.OpenAsync(RecapKind.Month)).PlaylistId!.Value;

        // A backup brings the recap back without its playlist, and the owner's next one takes the number.
        await _rig.RunAsync(string.Create(CultureInfo.InvariantCulture,
            $"DELETE FROM playlist_item; DELETE FROM playlist; INSERT INTO playlist (id, name, kind, created_at) VALUES ({lost}, 'Дорога', 'manual', 1); INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES ({lost}, 0, 7)"));
        var bare = await _rig.OpenAsync(RecapKind.Month);
        Assert.That((bare.PlaylistId, bare.Tracks.Single().Id), Is.EqualTo(((long?)null, 1L)));

        Assert.That(await _rig.RunDueAsync(), Is.Zero);
        var recap = await _rig.OpenAsync(RecapKind.Month);
        Assert.That(recap.PlaylistId, Is.Not.Null.And.Not.EqualTo(lost));
        Assert.That(recap.Tracks.Select(t => t.Id), Is.EqualTo(new[] { 1 }));
        Assert.That(_rig.Library.Count("SELECT track_id FROM playlist_item WHERE playlist_id = " + lost), Is.EqualTo(7));
    }

    [Test]
    public async Task ThePayloadHasNoNames()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 12);
        await _rig.RunDueAsync();
        var payload = _rig.Library.Read(c => c.Scalar<string>("SELECT payload_json FROM recap"));
        Assert.That(payload, Does.Not.Contain("Song").And.Not.Contain("Pearl").And.Not.Contain("Album "));
    }

    [Test]
    public async Task AFailedIssueAsksForARetryAndTheRetryMakesIt()
    {
        _rig.MayFail = true;
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 12);
        await _rig.RunAsync("CREATE TRIGGER no_recaps BEFORE INSERT ON recap BEGIN SELECT RAISE(ABORT, 'broken'); END");
        Assert.That(await _rig.Service.RunDueAsync(), Is.EqualTo(new RecapRun(0, true)));
        Assert.That(await ArchiveAsync(), Is.Empty);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM playlist"), Is.Zero, "nothing half written");

        await _rig.RunAsync("DROP TRIGGER no_recaps");
        Assert.That(await _rig.Service.RunDueAsync(), Is.EqualTo(new RecapRun(1, false)));
        Assert.That(await ArchiveAsync(), Is.EqualTo(new[] { "Итоги февраля" }));
    }

    [Test]
    public async Task AListenThatGoesOnOverTheIssueIsCountedOnceItEnds()
    {
        await _rig.PlayAsync(1, "2026-03-10T10:00", times: 9);
        var journal = new PlayEventRepository(_rig.Library.Writer);
        var began = new DateTimeOffset(2026, 3, 31, 23, 58, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var id = await journal.InsertOpenAsync(new(2, 2, "night", began, 0, 240_000, 0, "tracks", null, "user", EventRoute.Speaker, null, null));
        await journal.CheckpointAsync(id, 30_000, 30_000, began + 30_000);
        _rig.At("2026-04-01T06:00");
        await _rig.RunDueAsync();
        var early = (await Store.ArchiveAsync()).Single(r => r.Title == "Итоги марта");
        Assert.That((early.Plays, early.Few), Is.EqualTo((9L, true)));
        Assert.That(await _rig.RunDueAsync(), Is.Zero, "it still goes on");

        // Paused for the night and finished in the morning; the process may also die and close it at its last checkpoint.
        _rig.At("2026-04-02T09:00");
        await journal.CloseAsync(id, _rig.Library.Time.GetUtcNow().ToUnixTimeMilliseconds(), 240_000, 240_000, PlayEndReason.Completed);
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(1));
        var late = (await Store.ArchiveAsync()).Single(r => r.Title == "Итоги марта");
        Assert.That((late.Id, late.Plays, late.Few, late.PlayedMs), Is.EqualTo((early.Id, 10L, false, 9 * 180_000L + 240_000)));
        Assert.That(await _rig.RunDueAsync(), Is.Zero);
        _rig.At("2026-04-08T07:00");
        Assert.That(await ShelfAsync(), Is.Empty, "the seven days are those of the issue");
    }

    [Test]
    public async Task AListenOfNewYearsEveReachesTheFinalYearAlsoWhenTheProcessDied()
    {
        await _rig.PlayAsync(1, "2026-11-10T10:00", times: 60);
        var journal = new PlayEventRepository(_rig.Library.Writer);
        var began = new DateTimeOffset(2026, 12, 31, 23, 50, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var id = await journal.InsertOpenAsync(new(2, 2, "night", began, 0, 240_000, 0, "tracks", null, "user", EventRoute.Speaker, null, null));
        _rig.At("2027-01-01T06:00");
        await _rig.RunDueAsync();
        Assert.That((await _rig.OpenAsync(RecapKind.Year)).Data.Plays, Is.EqualTo(60));

        await journal.CheckpointAsync(id, 200_000, 200_000, began + 200_000);
        await journal.CloseDanglingAsKilledAsync();
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(2), "December and the year");
        Assert.That((await _rig.OpenAsync(RecapKind.Year)).Data.Plays, Is.EqualTo(61));
    }

    [Test]
    public async Task ALibraryWithoutASingleListenHasItsRecapWithZeroMinutes()
    {
        Assert.That(await _rig.RunDueAsync(), Is.Zero, "the months before the app had music are not its own");
        _rig.At("2026-04-01T06:00");
        Assert.That(await _rig.RunDueAsync(), Is.EqualTo(1));
        Assert.That(await ShelfAsync(), Is.EqualTo(new[] { "Итоги марта" }));
        var recap = await _rig.OpenAsync(RecapKind.Month);
        Assert.That((recap.Data.Few, recap.Data.Plays, recap.Data.PlayedMs, recap.PlaylistId), Is.EqualTo((true, 0L, 0L, (long?)null)));
        var card = PocketMusic.Texts.RecapTexts.Cards(recap).Single();
        Assert.That((card.Title, card.Number, card.Caption), Is.EqualTo(("Мало прослушиваний в этом месяце", "0", "минут")));
    }

    [Test]
    public async Task AnEmptyLibraryHasNoRecaps()
    {
        await _rig.RunAsync("UPDATE track SET state = 'deleted'");
        await _rig.RunDueAsync();
        _rig.At("2026-04-01T06:00");
        Assert.That(await _rig.RunDueAsync(), Is.Zero);
    }

    [Test]
    public async Task AHiddenTrackIsNotInThePlaylistWhateverTheFilterSays()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 12);
        await _rig.PlayAsync(2, "2026-02-11T10:00", times: 5);
        await _rig.RunDueAsync();
        await _rig.RunAsync("INSERT INTO playlist (id, name, kind, created_at) VALUES (900, 'Дорога', 'manual', 1); INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (900, 0, 1), (900, 1, 2); UPDATE track SET hidden_at = 1 WHERE id = 1");
        var catalogue = new LibraryCatalogue(_rig.Library.Database);
        async Task<long[]> Rows(long playlist) => (await catalogue.List(new ListSpec(Section.Tracks, new(ListSort.Position, Filters: new FilterSet(ShowHidden: true)), Playlist: playlist)).IdsAsync()).ToArray();

        var recap = (await _rig.OpenAsync(RecapKind.Month)).PlaylistId!.Value;
        Assert.That(await Rows(recap), Is.EqualTo(new[] { 2 }));
        Assert.That(await Rows(900), Is.EqualTo(new[] { 1, 2 }), "a playlist of the owner keeps its filter");
        await _rig.RunAsync("UPDATE track SET state = 'trashed' WHERE id = 1");
        Assert.That(await Rows(recap), Is.EqualTo(new[] { 2 }), "nor does the trash bring it back");

        await _rig.RunAsync("UPDATE track SET state = 'active' WHERE id = 1; DELETE FROM playlist WHERE source = 'recap.month'");
        await _rig.RunDueAsync();
        recap = (await _rig.OpenAsync(RecapKind.Month)).PlaylistId!.Value;
        Assert.That(_rig.Library.Count("SELECT count(*) FROM playlist_item WHERE track_id = 1 AND playlist_id = " + recap), Is.Zero);
    }

    [Test]
    public async Task AMergeOfDuplicatesSharesAPlaceAndItsUndoGivesItBack()
    {
        await _rig.PlayAsync(1, "2026-02-10T10:00", times: 6);
        await _rig.PlayAsync(2, "2026-02-11T10:00", times: 5);
        await _rig.PlayAsync(3, "2026-02-12T10:00", times: 4);
        await _rig.RunDueAsync();
        async Task<(long, long)[]> Places() => (await _rig.OpenAsync(RecapKind.Month)).Tracks.Select(t => (t.Id, t.Plays)).ToArray();
        long[] Playlist() => _rig.Library.Read(c => c.Query("SELECT track_id FROM playlist_item i JOIN playlist p ON p.id = i.playlist_id WHERE p.source = 'recap.month' ORDER BY pos", r => r.GetInt64(0))).ToArray();

        var merger = new DuplicateMerger(_rig.Library.Writer, _rig.Library.Events, new HealthSignals(), _rig.Library.Time);
        DuplicateCopy Copy(long track) => new(track, track, "", "", "", "", null, "", "");
        var first = await merger.MergeAsync(Copy(3), [Copy(2)]);
        Assert.That(await Places(), Is.EqualTo(new[] { (3L, 9L), (1L, 6L) }));
        Assert.That(Playlist(), Is.EqualTo(new[] { 3, 1 }));
        var second = await merger.MergeAsync(Copy(1), [Copy(3)]);
        Assert.That(await Places(), Is.EqualTo(new[] { (1L, 15L) }));

        await merger.UndoAsync(second.MergeId);
        Assert.That(await Places(), Is.EqualTo(new[] { (3L, 9L), (1L, 6L) }));
        await merger.UndoAsync(first.MergeId);
        Assert.That(await Places(), Is.EqualTo(new[] { (1L, 6L), (2L, 5L), (3L, 4L) }));
        Assert.That(Playlist(), Is.EqualTo(new[] { 1, 2, 3 }));
    }
}
