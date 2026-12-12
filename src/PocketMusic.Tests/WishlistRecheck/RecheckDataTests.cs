using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// The columns and the tables of the recheck: over a database of 0.4.0, in the backup, and the switch with its sheet.
/// </summary>
public sealed class RecheckDataTests
{
    private static readonly string[] Tables = ["wishlist_rejection", "wishlist_recheck_budget", "wishlist_recheck_run"];

    [Test]
    public async Task ADatabaseOfTheVersionBeforeKeepsItsWishlist_WithTheRecheckOff()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 36)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            INSERT INTO external_item (id, kind, source, source_id, title, artist, created_at, status, search_state, copy_count, last_searched_at)
            VALUES (7, 'recording', 'YouTubeMusic', 'a', 'Song', 'Artist', 5, 'wishlist', 'Found', 2, 9);
            INSERT INTO download_job (id, kind, target_ref, source, title, state, created_at, updated_at) VALUES (1, 'track', 'a', 'YouTubeMusic', 'A', 'queued', 1, 1);
            """);

        await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Query("SELECT title, search_state, copy_count, last_searched_at, recheck_mode, recheck_at IS NULL, recheck_failures FROM external_item",
                    r => (r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt64(3), r.GetString(4), r.GetBoolean(5), r.GetInt32(6))),
                Is.EqualTo(new[] { ("Song", "Found", 2, 9L, "any", true, 0) }));
            Assert.That(connection.Scalar<long>("SELECT enabled FROM operation_grant WHERE operation = 'WishlistRecheck'"), Is.Zero);
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM download_job WHERE origin IS NULL AND grant_epoch IS NULL"), Is.EqualTo(1));
            Assert.That(Tables.Sum(table => connection.Scalar<long>("SELECT count(*) FROM " + table)), Is.Zero);
        });
    }

    [Test]
    public async Task TheRefusalsGoToTheBackup_TheBudgetAndThePassesDoNot()
    {
        await using var library = await TempLibrary.CreateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(library.Read(TableClasses.FindUnclassified), Is.Empty);
            Assert.That(Tables.Select(TableClasses.Classify), Is.EqualTo(new[] { TableClass.Open, TableClass.Excluded, TableClass.Excluded }));
        });
    }

    [Test]
    public async Task ARestoreBringsTheModesAndTheRefusalsBack_AndLeavesTheRecheckOff()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        var library = fixture.Data.Library;
        var wishlist = new WishlistStore(library.Writer, library.Time);
        await wishlist.AddAsync(new WishlistItem(0, "YouTubeMusic", "a", null, "Song", "Artist", null, 200_000, default));
        var item = (await wishlist.ListAsync()).Single();
        await wishlist.SetModeAsync(item.Id, WishlistMode.Better);
        await wishlist.RejectAsync(item.Id, [("YouTubeMusic", "wrong")]);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE operation_grant SET enabled = 1, grant_epoch = 3 WHERE operation = 'WishlistRecheck';
            INSERT INTO wishlist_recheck_budget (day_local, items) VALUES ('2026-03-01', 4);
            """));
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        Assert.That((await rig.Builder.BuildAsync(rig.Latest(), null, includeHistory: false)).Status, Is.EqualTo(RestoreStatus.Ready));

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM external_item WHERE recheck_mode = 'better'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM wishlist_rejection WHERE source_id = 'wrong'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM operation_grant WHERE operation = 'WishlistRecheck' AND enabled = 0"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM wishlist_recheck_budget"), Is.Zero);
        });
    }

    [Test]
    public async Task TheFirstSwitchNeedsTheSheet_TheNextOnesDoNot()
    {
        await using var rig = await RecheckRig.CreateAsync(on: false);
        Assert.That((await rig.Service.EnableAsync(), rig.Service.Enabled, rig.Scheduler.IsScheduled), Is.EqualTo((false, false, false)));

        await rig.Service.AcceptSheetAsync();
        Assert.That((rig.Service.Enabled, rig.Scheduler.IsScheduled), Is.EqualTo((true, true)));
        await rig.Service.DisableAsync();
        Assert.That((rig.Service.Enabled, rig.Scheduler.IsScheduled), Is.EqualTo((false, false)));
        Assert.That((await rig.Service.EnableAsync(), rig.Service.Enabled), Is.EqualTo((true, true)));
    }

    [Test]
    public async Task AStartOfTheAppBringsAMissingJobBackForTheNextNight()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("Song");
        rig.Scheduler.Cancel();

        await rig.Service.ResumeAsync();

        Assert.That((rig.Scheduler.Delay, rig.Queries.Count()), Is.EqualTo((rig.Hours.UntilNext, 0)), "the start itself runs no pass");
        await rig.Service.DisableAsync();
        await rig.Service.ResumeAsync();
        Assert.That(rig.Scheduler.IsScheduled, Is.False);
    }

    [Test]
    public async Task ANightHasOneOutcome_AndThirtyAreKept()
    {
        await using var rig = await RecheckRig.CreateAsync();
        for (var i = 0; i < 33; i++)
        {
            rig.Time.SetUtcNow(RecheckRig.Night.AddDays(i));
            var run = await rig.Runs.OpenAsync();
            await rig.Runs.CloseAsync(run.Id, Core.Acquisition.WishlistRecheck.RecheckStop.Music);
            rig.Time.Advance(TimeSpan.FromHours(1));
            Assert.That((await rig.Runs.OpenAsync()).RunId, Is.EqualTo(run.RunId));
        }

        Assert.That(rig.Library.Count("SELECT count(*) FROM wishlist_recheck_run"), Is.EqualTo(30));
    }

    // The pass ends and asks for its next run in the very moment the owner switches the recheck off.
    [Test]
    public async Task TheJobNeverComesBackAfterTheSwitchIsOff()
    {
        await using var rig = await RecheckRig.CreateAsync();
        using var inside = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        rig.Scheduler.Scheduling = () =>
        {
            inside.Set();
            go.Wait(TimeSpan.FromSeconds(20));
        };
        var next = Task.Run(() => rig.Service.ScheduleNext(TimeSpan.FromMinutes(15)));
        Assert.That(inside.Wait(TimeSpan.FromSeconds(20)), Is.True, "the consent was still given when the pass looked");

        var off = Task.Run(() => rig.Service.DisableAsync());
        await Acquisition.DownloadHarness.WaitUntilAsync(() => !rig.Service.Enabled, "the consent is withdrawn");
        go.Set();
        await Task.WhenAll(next, off).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(rig.Scheduler.IsScheduled, Is.False);
        rig.Scheduler.Scheduling = null;
        rig.Service.ScheduleNext(TimeSpan.FromMinutes(15));
        Assert.That(rig.Scheduler.IsScheduled, Is.False);
    }
}
