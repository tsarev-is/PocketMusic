using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.LibraryUi;

namespace PocketMusic.Tests.Recaps;

/// <summary>
/// The table of the recaps: the upgrade of a library with a history, the class of the table, and a backup that comes back.
/// </summary>
public sealed class RecapDataTests
{
    [Test]
    public async Task ALibraryOfTheVersionBeforeKeepsItsHistoryAndGetsTheRecapOfTheLastMonth()
    {
        await using var library = TempLibrary.CreateUnmigrated();
        var before = MigrationRunner.LoadEmbedded().Where(m => m.Name != "listening_recaps").ToArray();
        await library.Writer.MigrateAsync(new MigrationRunner(before));
        Assert.That(library.Count("SELECT count(*) FROM sqlite_master WHERE name = 'recap'"), Is.Zero);
        await UiCollection.Seed(library, 4, 4);
        await library.Writer.ExecuteAsync(c =>
        {
            for (var i = 0; i < 12; i++)
            {
                RecapRig.Play(c, 1, new DateTime(2026, 2, 10, 10, 5 * i, 0));
            }
        });
        Assert.DoesNotThrow(() => library.Read(c =>
        {
            RecapStore.MoveReferences(c, "artist", 1, 2);
            return 0;
        }), "artists may be merged while the migrations run");

        await library.Writer.MigrateAsync(new MigrationRunner());

        Assert.That(library.Read(c => TableClasses.FindUnclassified(c)), Is.Empty);
        Assert.That(TableClasses.Classify("recap"), Is.EqualTo(TableClass.Private));
        Assert.That(library.Count("SELECT count(*) FROM play_event"), Is.EqualTo(12));
        var store = new RecapStore(library.Writer, library.Time);
        Assert.That(await new RecapService(library.Writer, store, library.Time, library.Log.For<RecapService>()).RunDueAsync(), Is.EqualTo(new RecapRun(1, false)));
        Assert.That((await store.ArchiveAsync()).Single().Plays, Is.EqualTo(12));
    }

    [Test]
    public async Task ABackupBringsTheRecapsBackWithTheHistoryAndTheirPlaylistIsMadeAgain()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        var store = new RecapStore(library.Writer, library.Time);
        await store.PublishAsync(RecapPeriod.Month(new DateOnly(2026, 2, 1)),
            new RecapData(1_800_000, 10, 2) { Streak = 2, BestDay = new DateOnly(2026, 2, 14), Tracks = [new(1, 6, 1_000_000), new(2, 4, 800_000)], Genres = [new("Рок", 5)] });
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        Assert.That((await rig.Builder.BuildAsync(rig.Latest(), null, includeHistory: false)).Status, Is.EqualTo(RestoreStatus.Ready));
        Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM recap"), Is.Zero, "without the history there are no recaps");
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), null, includeHistory: true), Is.EqualTo(RestoreStatus.Ready));

        var recap = (await store.OpenAsync((await store.ArchiveAsync()).Single().Id))!;
        Assert.That((recap.Data.Plays, recap.Data.Streak, recap.Data.BestDay, recap.Data.Genres.Single().Genre), Is.EqualTo((10L, 2, (DateOnly?)new DateOnly(2026, 2, 14), "Рок")));
        Assert.That(recap.PlaylistId, Is.Null);
        Assert.That(recap.Tracks.Select(t => t.Name), Is.EqualTo(new[] { "Песня 1", "Песня 2" }));
        await store.RestorePlaylistsAsync();
        recap = (await store.OpenAsync(recap.Id))!;
        Assert.That(library.Count("SELECT count(*) FROM playlist_item WHERE playlist_id = " + recap.PlaylistId), Is.EqualTo(2));
    }

    [Test]
    public async Task ARestoreWithoutHistoryDuringTheCountLeavesNothingOfTheOldJournal()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        await library.Writer.ExecuteAsync(c =>
        {
            for (var i = 0; i < 12; i++)
            {
                RecapRig.Play(c, 1, library.Time.GetLocalNow().DateTime.AddMonths(-1).AddMinutes(5 * i));
            }
        });
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var store = new RecapStore(library.Writer, library.Time);
        var service = new RecapService(library.Writer, store, library.Time, library.Log.For<RecapService>());
        Assert.That(await store.MissingAsync(default), Is.Not.Empty);
        var restored = 0;
        service.BeforePublish = async () =>
        {
            if (restored++ == 0)
            {
                Assert.That(await rig.Service.RestoreAsync(rig.Latest(), null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));
            }
        };

        var run = await service.RunDueAsync();

        Assert.That(restored, Is.EqualTo(1), "the count was about to be written");
        Assert.That(run, Is.EqualTo(new RecapRun(0, false)), "the new library has nothing due");
        Assert.That(library.Count("SELECT count(*) FROM play_event"), Is.Zero);
        Assert.That(library.Count("SELECT count(*) FROM recap"), Is.Zero);
        Assert.That(library.Count("SELECT count(*) FROM playlist WHERE source LIKE 'recap.%'"), Is.Zero);
    }

    [Test]
    public async Task AMergeOfDuplicatesSurvivesABackupOfTheRecap()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        var store = new RecapStore(library.Writer, library.Time);
        await store.PublishAsync(RecapPeriod.Month(new DateOnly(2026, 2, 1)), new RecapData(5_000_000, 15, 2) { Tracks = [new(1, 6, 3), new(2, 5, 2), new(3, 4, 1)] });
        var copies = library.Read(c => c.Query("SELECT t.id, f.id, f.sha256 FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id ORDER BY t.id",
            r => new DuplicateCopy(r.GetInt64(0), r.GetInt64(1), "", "", "", "", null, "", "") { Sha256 = r.GetStringOrNull(2) }));
        var merged = await new DuplicateMerger(library.Writer, library.Events, new HealthSignals(), library.Time).MergeAsync(copies[2], [copies[0]]);
        Assert.That(merged.MergeId, Is.Positive);
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), null, includeHistory: true), Is.EqualTo(RestoreStatus.Ready));

        await store.RestorePlaylistsAsync();

        var recap = (await store.OpenAsync((await store.ArchiveAsync()).Single().Id))!;
        Assert.That(recap.Tracks.Select(t => (t.Id, t.Plays)), Is.EqualTo(new[] { (3L, 10L), (2L, 5L) }));
        Assert.That(library.Read(c => c.Query("SELECT track_id FROM playlist_item WHERE playlist_id = @id ORDER BY pos", r => r.GetInt64(0), ("@id", recap.PlaylistId))), Is.EqualTo(new[] { 3, 2 }));
    }
}
