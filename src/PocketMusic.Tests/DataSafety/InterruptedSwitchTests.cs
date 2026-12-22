using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// What the next start makes of a restore or an update of the database that ended at an unlucky moment.
/// </summary>
public sealed class InterruptedSwitchTests
{
    [Test]
    public async Task ARollbackThatCouldNotEnd_NeverPutsTheDatabaseOfAnEarlierRestoreOverTheLiveOne()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var rig = RestoreRig.For(fixture);
        var before = Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName);
        var state = Path.Combine(rig.DatabaseFolder, RestoreSwitcher.StateFileName);
        var keys = Path.Combine(fixture.Data.Directories.KeysDirectory, "backup-keys.bin");

        // An earlier restore left its replaced database; a second one was killed right after it had written its state.
        File.WriteAllText(before, "the library of long ago");
        File.WriteAllText(rig.RestoreDb, "built, not moved in");
        File.WriteAllText(state, "switching");

        // The first start cannot put the keys back, so its rollback stops halfway.
        var keyBytes = File.ReadAllBytes(keys);
        File.WriteAllBytes(keys + ".prev", keyBytes);
        File.Delete(keys);
        Directory.CreateDirectory(Path.Combine(keys, "in the way"));
        rig.Switcher.RecoverAtStartup();
        Directory.Delete(keys, recursive: true);

        RestoreRig.For(fixture).Switcher.RecoverAtStartup();

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3), "the live library is untouched");
            Assert.That(File.Exists(state), Is.False);
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
            Assert.That(File.ReadAllBytes(keys), Is.EqualTo(keyBytes));
        });
    }

    [Test]
    public async Task AnUnfinishedRollback_HoldsBackupsAndTheNextRestoreUntilItEnds()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var rig = RestoreRig.For(fixture);
        var snapshot = rig.Latest();
        var before = Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName);
        File.WriteAllText(before, "the library of long ago");
        File.WriteAllText(rig.RestoreDb, "built, not moved in");
        File.WriteAllText(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.StateFileName), "switching");
        var keys = Path.Combine(fixture.Data.Directories.KeysDirectory, "backup-keys.bin");
        File.Move(keys, keys + ".prev");
        Directory.CreateDirectory(Path.Combine(keys, "in the way"));

        Assert.That(rig.Switcher.RecoverAtStartup(), Is.EqualTo(RecoveryOutcome.RollbackUnfinished));
        var backup = await fixture.Service.RunNowAsync();
        var refused = await rig.Service.RestoreAsync(snapshot, "correct horse", includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(backup.Open, Is.EqualTo(new PartOutcome(false, BackupCodes.IoError)));
            Assert.That(refused, Is.EqualTo(RestoreStatus.Failed));
            Assert.That(File.ReadAllText(rig.RestoreDb), Is.EqualTo("built, not moved in"), "without it the next start would take the wrong library");
            Assert.That(File.Exists(before), Is.True);
            Assert.That(fixture.Data.TrackCount(), Is.EqualTo(3), "the app works with what it has");
        });

        Directory.Delete(keys, recursive: true);
        Assert.That(await rig.Service.RestoreAsync(snapshot, "correct horse", includeHistory: true), Is.EqualTo(RestoreStatus.Ready));
        Assert.That(fixture.Data.TrackCount(), Is.EqualTo(3));
        Assert.That((await fixture.Service.RunNowAsync()).Open.Written, Is.True);
    }

    [Test]
    public async Task ASwitchWithoutABuild_LeavesTheLiveLibraryAlone()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var rig = RestoreRig.For(fixture);
        var before = Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName);
        File.WriteAllText(before, "the library of long ago");

        var switched = await rig.Switcher.SwitchAsync(new RestoreBuildResult(RestoreStatus.Ready, rig.RestoreDb));

        Assert.Multiple(() =>
        {
            Assert.That(switched, Is.False);
            Assert.That(fixture.Data.TrackCount(), Is.EqualTo(3));
            Assert.That(File.Exists(before), Is.True);
        });
    }

    [TestCase(false, TestName = "AMarkerLeftAfterAFinishedUpdate_DoesNotTakeTheChangesSinceAway")]
    [TestCase(true, TestName = "AMarkerLeftAfterAFinishedUpdate_DoesNotTakeThemAwayInANewerAppEither")]
    public async Task AMarkerLeftAfterAFinishedUpdate(bool newerApp)
    {
        var folder = Directory.CreateTempSubdirectory("pocketmusic-marker-").FullName;
        try
        {
            var path = Path.Combine(folder, "library.db");
            Migration first = new(1, "a", "CREATE TABLE a (x)"), second = new(2, "b", "CREATE TABLE b (x)");
            Execute(path, connection => new MigrationRunner([first]).ApplyAsync(connection, CancellationToken.None).Wait());
            var updated = await Migrator(path, new MigrationRunner([first, second])).MigrateAsync();

            // The power went before the removal of the marker reached the disk.
            Execute(path, connection => connection.Execute("INSERT INTO a VALUES (42)"));
            File.WriteAllText(path + ".updating", Path.GetFileName(updated.CopyPath));

            Migration[] known = newerApp ? [first, second, new(3, "c", "CREATE TABLE c (x)")] : [first, second];
            var result = await Migrator(path, new MigrationRunner(known)).MigrateAsync();

            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
                Assert.That(File.Exists(path + ".updating"), Is.False);
                Assert.That(BackupFixture.Count(path, "SELECT COUNT(*) FROM a"), Is.EqualTo(1), "what came after the update stays");
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task ADatabaseThatCannotBeAskedNow_IsNotReplacedByTheCopyOfTheUpdate()
    {
        var folder = Directory.CreateTempSubdirectory("pocketmusic-marker-").FullName;
        try
        {
            var path = Path.Combine(folder, "library.db");
            Migration first = new(1, "a", "CREATE TABLE a (x)"), second = new(2, "b", "CREATE TABLE b (x)");
            Execute(path, connection => new MigrationRunner([first]).ApplyAsync(connection, CancellationToken.None).Wait());
            var runner = new BusyRunner(new MigrationRunner([first, second]));
            var updated = await Migrator(path, runner).MigrateAsync();
            Execute(path, connection => connection.Execute("INSERT INTO a VALUES (42)"));
            File.WriteAllText(path + ".updating", Path.GetFileName(updated.CopyPath));

            runner.Busy = true;
            var uncertain = await Migrator(path, runner).MigrateAsync();
            Assert.Multiple(() =>
            {
                Assert.That(uncertain.Status, Is.EqualTo(MigrationStatus.Failed));
                Assert.That(BackupFixture.Count(path, "SELECT COUNT(*) FROM a"), Is.EqualTo(1));
                Assert.That(File.Exists(path + ".updating"), Is.True, "the next start asks again");
            });

            runner.Busy = false;
            Assert.That((await Migrator(path, runner).MigrateAsync()).Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(BackupFixture.Count(path, "SELECT COUNT(*) FROM a"), Is.EqualTo(1));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task AFinishedUpdateWhoseMigrationGotAnotherNumberSince_IsNotUndone()
    {
        var folder = Directory.CreateTempSubdirectory("pocketmusic-marker-").FullName;
        try
        {
            var path = Path.Combine(folder, "library.db");
            Migration first = new(1, "a", "CREATE TABLE a (x)");
            Execute(path, connection => new MigrationRunner([first]).ApplyAsync(connection, CancellationToken.None).Wait());
            var marker = "";
            var runner = new BusyRunner(new MigrationRunner([first, new(2, "b", "CREATE TABLE b (x)")]));
            runner.Applied = () => marker = File.ReadAllText(path + ".updating");
            await Migrator(path, runner).MigrateAsync();
            Execute(path, connection => connection.Execute("INSERT INTO a VALUES (42)"));
            File.WriteAllText(path + ".updating", marker);

            Migration[] newer = [first, new(2, "c", "CREATE TABLE c (x)"), new(3, "b", "CREATE TABLE b (x)")];
            var result = await Migrator(path, new MigrationRunner(newer)).MigrateAsync();

            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(BackupFixture.Count(path, "SELECT COUNT(*) FROM a"), Is.EqualTo(1), "what came after the update stays");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task WhileTheLibraryLiesUnderItsOtherName_NothingMakesAnEmptyOneInItsPlace()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var rig = await LibraryAwayAsync(fixture);

        var backup = await fixture.Service.RunNowAsync();

        Assert.That(backup.Open, Is.EqualTo(new PartOutcome(false, BackupCodes.IoError)));
        Assert.ThrowsAsync<SqliteException>(() => fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("CREATE TABLE late (x)")));
        Assert.That(File.Exists(rig.LibraryDb), Is.False);
        Assert.That(rig.Switcher.RecoverAtStartup(), Is.EqualTo(RecoveryOutcome.SwitchUndone));
        Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
    }

    [Test]
    public async Task ADatabaseWithoutTheLibrary_IsNotTakenForItByTheRollback()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var rig = await LibraryAwayAsync(fixture);
        Execute(rig.LibraryDb, connection => connection.Execute("PRAGMA journal_mode = WAL"));
        Assert.That(new FileInfo(rig.LibraryDb).Length, Is.Positive);

        Assert.That(rig.Switcher.RecoverAtStartup(), Is.EqualTo(RecoveryOutcome.SwitchUndone));

        Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
    }

    // A switch that moved the library aside and could neither go on nor go back.
    private static async Task<RestoreRig> LibraryAwayAsync(BackupFixture fixture)
    {
        var rig = RestoreRig.For(fixture);
        await fixture.Data.Library.Writer.RunDetachedAsync(() =>
        {
            File.WriteAllText(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.StateFileName), "switching");
            File.WriteAllText(rig.RestoreDb, "built, not moved in");
            File.Move(rig.LibraryDb, Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName));
            return Task.CompletedTask;
        });
        return rig;
    }

    private static SafeMigrator Migrator(string path, IMigrationRunner runner) =>
        new(new LibraryDatabase(path), runner, new FaultyFileSystem(), NullLogger<SafeMigrator>.Instance);

    private sealed class BusyRunner(IMigrationRunner inner) : IMigrationRunner
    {
        public bool Busy { get; set; }

        public int LatestVersion => inner.LatestVersion;

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection) =>
            Busy ? throw new SqliteException("disk I/O error", 10) : inner.GetPending(connection);

        public Action? Applied { get; set; }

        public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            await inner.ApplyAsync(connection, cancellationToken);
            Applied?.Invoke();
        }
    }

    private static void Execute(string path, Action<SqliteConnection> work)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        work(connection);
    }
}
