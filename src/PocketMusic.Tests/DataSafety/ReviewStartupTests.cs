using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// The start sequence of the library: reconciliation after a grant that comes later, and no start I/O on the calling thread.
/// </summary>
public sealed class ReviewStartupTests
{
    [Test]
    public async Task AccessDeniedAtStartAndGrantedLater_ReconcilesInTheSameProcessAndTheLibraryIsReady()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var library = fixture.Data.Library;
        var abandoned = Path.Combine(library.LibraryRoot, ".gone.mp3.pocketmusic.part");
        File.WriteAllText(abandoned, "half a copy");
        library.Storage.HasCollectionAccess = false;
        using var startup = CreateStartup(fixture, new MigrationRunner(TestSchema.Migrations()));

        await startup.StartAsync();
        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.WaitingForAccess));
            Assert.That(fixture.Data.Reconciler.IsComplete, Is.False, "nothing is reconciled without access");
            Assert.That(File.Exists(abandoned), Is.True);
        });

        // The owner grants the access in the settings and returns to the app: the same process goes on.
        library.Storage.HasCollectionAccess = true;
        library.Storage.RaiseChanged();
        await WaitForAsync(() => fixture.Data.Reconciler.IsComplete && startup.Status == CollectionStatus.Ready);

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(fixture.Data.Reconciler.IsComplete, Is.True);
            Assert.That(File.Exists(abandoned), Is.False, "the abandoned temporary file was cleaned up by the late reconciliation");
        });
    }

    [Test]
    public async Task TheLibraryIsReadyBeforeReconciliationEnds()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var library = fixture.Data.Library;
        var release = new TaskCompletionSource();
        var reconciliation = new BlockedReconciliation(release.Task);
        using var startup = CreateStartup(fixture, new MigrationRunner(TestSchema.Migrations()), reconciliation);

        var start = startup.StartAsync();
        await WaitForAsync(() => reconciliation.Started);

        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready), "the collection is readable while the journal is brought in line");
        release.SetResult();
        await start;
        Assert.That(library.Storage.HasCollectionAccess, Is.True);
    }

    [Test]
    public async Task StartupFileAndDatabaseWork_RunsOffTheCallingThread()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1, password: false);
        var current = TestSchema.Migrations().ToList();
        var pending = current.Append(new Migration(current.Max(m => m.Version) + 1, "late", "CREATE TABLE late_table (x INTEGER);"));
        var runner = new ThreadRecordingRunner(new MigrationRunner(pending));
        using var startup = CreateStartup(fixture, runner);
        var caller = -1;
        Task start = Task.CompletedTask;

        // A thread of its own stands for the main looper: the call must return without doing the work on it.
        var thread = new Thread(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            start = startup.StartAsync();
        });
        thread.Start();
        thread.Join();
        await start;

        Assert.Multiple(() =>
        {
            Assert.That(runner.Threads, Is.Not.Empty, "the migration ran");
            Assert.That(runner.Threads, Does.Not.Contain(caller));
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
        });
    }

    private static LibraryStartup CreateStartup(BackupFixture fixture, IMigrationRunner runner, IStartupReconciliation? reconciliation = null)
    {
        var library = fixture.Data.Library;
        var rig = RestoreRig.For(fixture);
        return new LibraryStartup(
            library.Writer,
            runner,
            reconciliation ?? fixture.Data.Reconciler,
            library.Storage,
            library.AppState,
            new CollectionFolders(library.Storage, library.Log.For<CollectionFolders>(), new Core.Platform.LocalFileSystem()),
            library.Scanner,
            library.Purger,
            library.Log.For<LibraryStartup>(),
            new SafeMigrator(library.Database, runner, fixture.Data.Files, library.Log.For<SafeMigrator>()),
            rig.Switcher,
            null);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "the condition was not reached in time");
    }

    private sealed class BlockedReconciliation(Task release) : IStartupReconciliation
    {
        public bool Started { get; private set; }

        public bool IsComplete => false;

        public async Task ReconcileAsync(CancellationToken cancellationToken)
        {
            Started = true;
            await release;
        }
    }

    private sealed class ThreadRecordingRunner(IMigrationRunner inner) : IMigrationRunner
    {
        private readonly List<int> _threads = [];

        public IReadOnlyList<int> Threads
        {
            get
            {
                lock (_threads)
                {
                    return _threads.ToList();
                }
            }
        }

        public int LatestVersion => inner.LatestVersion;

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
        {
            Record();
            return inner.GetPending(connection);
        }

        public Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            Record();
            return inner.ApplyAsync(connection, cancellationToken);
        }

        private void Record()
        {
            lock (_threads)
            {
                _threads.Add(Environment.CurrentManagedThreadId);
            }
        }
    }
}
