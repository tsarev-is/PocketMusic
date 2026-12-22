using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.DataSafety;

public sealed class StartupSafetyTests
{
    [Test]
    public async Task NewerSchema_IsReportedLeftAsItIsAndNothingIsScanned()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("PRAGMA user_version = 99"));
        using var startup = CreateStartup(fixture, new MigrationRunner(TestSchema.Migrations()), withProbe: false);

        await startup.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.NewerSchema));
            Assert.That(startup.Problem!.Status, Is.EqualTo(MigrationStatus.NewerSchema));
            Assert.That(startup.Problem.DatabaseVersion, Is.EqualTo(99));
            Assert.That(Directory.GetFiles(fixture.Data.Directories.DatabaseDirectory, "library.pre-v*"), Is.Empty);
        });
    }

    [Test]
    public async Task FailedMigration_ShowsTheProblemAndRetryMigratesOnceItIsFixed()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var current = TestSchema.Migrations().ToList();
        var broken = current.Append(new Migration(current.Max(m => m.Version) + 1, "broken", "SELECT * FROM no_such_table;")).ToList();
        var runner = new SwitchableRunner(new MigrationRunner(broken));
        using var startup = CreateStartup(fixture, runner, withProbe: false);

        await startup.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.MigrationFailed));
            Assert.That(startup.Problem!.Error, Does.Contain("no_such_table"));
        });

        runner.Inner = new MigrationRunner(current);
        await startup.RetryAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(startup.Problem, Is.Null);
        });
    }

    [Test]
    public async Task NoSpaceForTheCopy_IsReportedWithoutStartingTheMigration()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1, password: false);
        var current = TestSchema.Migrations().ToList();
        var later = current.Append(new Migration(current.Max(m => m.Version) + 1, "later", "ALTER TABLE playlist ADD COLUMN note TEXT;"));
        fixture.Data.Files.FreeSpace = 1000;
        using var startup = CreateStartup(fixture, new MigrationRunner(later), withProbe: false);

        await startup.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.MigrationNoSpace));
            Assert.That(startup.Problem!.BytesToFree, Is.GreaterThan(0));
            Assert.That(fixture.Data.Library.Count("PRAGMA user_version"), Is.EqualTo(current.Max(m => m.Version)));
        });
    }

    [Test]
    public async Task FirstStartWithASnapshot_OffersToRestoreAndScansNothingUntilTheOwnerDecides()
    {
        await using var oldPhone = await BackupFixture.CreateAsync();
        await oldPhone.Service.RunNowAsync();
        await using var newPhone = await NewPhoneAsync(oldPhone);
        using var startup = CreateStartup(newPhone, new MigrationRunner(TestSchema.Migrations()), withProbe: true);

        await startup.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.RestoreOffered));
            Assert.That(startup.Offer!.Tracks, Is.EqualTo(3));
            Assert.That(newPhone.Data.TrackCount(), Is.Zero, "the library files were not scanned before the decision");
        });

        await startup.DeclineAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(startup.Offer, Is.Null);
            Assert.That(newPhone.Data.TrackCount(), Is.EqualTo(3), "after «Начать заново» the files are scanned as new");
            Assert.That(newPhone.Data.Library.Count("SELECT COUNT(*) FROM play_event"), Is.Zero);
        });
        using var second = CreateStartup(newPhone, new MigrationRunner(TestSchema.Migrations()), withProbe: true);
        await second.StartAsync();
        Assert.That(second.Status, Is.EqualTo(CollectionStatus.Ready), "the offer is not made again");
    }

    [Test]
    public async Task FirstStartWithASnapshot_RestoreThenContinueGivesTheSnapshotsLibrary()
    {
        await using var oldPhone = await BackupFixture.CreateAsync();
        await oldPhone.Service.RunNowAsync();
        await using var newPhone = await NewPhoneAsync(oldPhone);
        using var startup = CreateStartup(newPhone, new MigrationRunner(TestSchema.Migrations()), withProbe: true);
        await startup.StartAsync();
        var rig = RestoreRig.For(newPhone);

        var status = await rig.Service.RestoreAsync(startup.Offer!.Snapshot, "correct horse", includeHistory: true);
        await startup.RestoredAsync();

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(RestoreStatus.Ready));
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(newPhone.Data.TrackCount(), Is.EqualTo(3));
            Assert.That(newPhone.Data.Library.Count("SELECT COUNT(*) FROM play_event"), Is.EqualTo(2));
            Assert.That(newPhone.Data.Library.Count("SELECT COUNT(*) FROM file"), Is.EqualTo(3), "the scan found nothing new");
        });
    }

    [Test]
    public async Task Offer_NotWhenTheLibraryHasTracks_AndNotOfASnapshotWithoutTracks()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 2);
        await fixture.Service.RunNowAsync();
        using var withTracks = CreateStartup(fixture, new MigrationRunner(TestSchema.Migrations()), withProbe: true);
        await withTracks.StartAsync();
        Assert.That(withTracks.Status, Is.EqualTo(CollectionStatus.Ready), "this library is not empty");

        await using var empty = await BackupFixture.CreateAsync(tracks: 0, password: false);
        await empty.Service.RunNowAsync();
        using var emptySnapshot = CreateStartup(empty, new MigrationRunner(TestSchema.Migrations()), withProbe: true);
        await emptySnapshot.StartAsync();
        Assert.Multiple(() =>
        {
            Assert.That(emptySnapshot.Status, Is.EqualTo(CollectionStatus.Ready), "a snapshot with 0 tracks is nothing to ask about");
            Assert.That(emptySnapshot.Offer, Is.Null);
        });
    }

    [Test]
    public async Task Offer_AnOlderSnapshotWithTracksGoesBeforeANewerEmptyOne()
    {
        await using var oldPhone = await BackupFixture.CreateAsync();
        var real = await oldPhone.Service.RunNowAsync();
        await using var newPhone = await NewPhoneAsync(oldPhone);
        newPhone.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var empty = await newPhone.Service.RunNowAsync();
        var entries = newPhone.Catalog.Scan(newPhone.BackupDirectory);
        Assert.Multiple(() =>
        {
            Assert.That(entries.Select(e => (e.Id, e.IsGoodPair, e.Open!.Header!.Tracks)),
                Is.EqualTo(new[] { (empty.SnapshotId, true, 0L), (real.SnapshotId, true, 3L) }), "both are there, the empty one first");
            Assert.That(SnapshotCatalog.Preferred(entries)?.Id, Is.EqualTo(empty.SnapshotId), "in the settings the newest whole one is chosen");
        });
        using var startup = CreateStartup(newPhone, new MigrationRunner(TestSchema.Migrations()), withProbe: true);

        await startup.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.RestoreOffered));
            Assert.That(startup.Offer?.Snapshot.Id, Is.EqualTo(real.SnapshotId));
            Assert.That(startup.Offer?.Tracks, Is.EqualTo(3));
        });
    }

    [Test]
    public async Task ALibraryThatCouldNotBePutBack_IsNotReplacedByAnEmptyOne()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var rig = RestoreRig.For(fixture);
        var before = Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName);
        await fixture.Data.Library.Writer.RunDetachedAsync(() =>
        {
            File.Move(rig.LibraryDb, before);
            return Task.CompletedTask;
        });
        File.WriteAllText(rig.RestoreDb, "built, not moved in");
        File.WriteAllText(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.StateFileName), "switching");
        Directory.CreateDirectory(Path.Combine(rig.LibraryDb, "in the way"));
        // The storage answers again right after the attempt: only the unfinished rollback keeps the database from being opened.
        var switcher = new RestoreSwitcher(fixture.Data.Library.Writer, fixture.Data.Directories, fixture.Keys, [], new Core.Platform.NoCrashPoint(),
            new ActingLogger<RestoreSwitcher>(() =>
            {
                if (Directory.Exists(rig.LibraryDb)) Directory.Delete(rig.LibraryDb, recursive: true);
            }));
        using var startup = CreateStartup(fixture, new MigrationRunner(TestSchema.Migrations()), withProbe: true, switcher);

        await startup.StartAsync();
        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.MigrationFailed));
            Assert.That(File.Exists(before), Is.True);
        });

        await startup.RetryAsync();
        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(fixture.Data.TrackCount(), Is.EqualTo(3));
        });
    }

    private sealed class ActingLogger<T>(Action act) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => act();
    }

    private static async Task<BackupFixture> NewPhoneAsync(BackupFixture oldPhone)
    {
        var newPhone = await BackupFixture.CreateAsync(tracks: 0, password: false);
        foreach (var (from, to) in new[]
        {
            (oldPhone.BackupDirectory, newPhone.BackupDirectory),
            (oldPhone.Data.Library.LibraryRoot, newPhone.Data.Library.LibraryRoot),
        })
        {
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }

        // The old phone is gone: its files are only where the new phone has them now.
        Directory.Delete(oldPhone.Data.Library.LibraryRoot, recursive: true);
        return newPhone;
    }

    private static LibraryStartup CreateStartup(BackupFixture fixture, IMigrationRunner runner, bool withProbe, RestoreSwitcher? switcher = null)
    {
        var library = fixture.Data.Library;
        var rig = RestoreRig.For(fixture);
        return new LibraryStartup(
            library.Writer,
            runner,
            library.Reconciliation,
            library.Storage,
            library.AppState,
            new CollectionFolders(library.Storage, library.Log.For<CollectionFolders>(), new Core.Platform.LocalFileSystem()),
            library.Scanner,
            library.Purger,
            library.Log.For<LibraryStartup>(),
            new SafeMigrator(library.Database, runner, fixture.Data.Files, library.Log.For<SafeMigrator>()),
            switcher ?? rig.Switcher,
            withProbe ? new BackupProbe(fixture.Catalog, library.Storage) : null);
    }

    private sealed class SwitchableRunner(IMigrationRunner inner) : IMigrationRunner
    {
        public IMigrationRunner Inner { get; set; } = inner;

        public int LatestVersion => Inner.LatestVersion;

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
        {
            return Inner.GetPending(connection);
        }

        public Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            return Inner.ApplyAsync(connection, cancellationToken);
        }
    }
}
