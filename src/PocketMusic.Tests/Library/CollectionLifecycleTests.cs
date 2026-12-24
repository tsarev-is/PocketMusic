using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Start sequence, collection folders, folder observer hints and progress throttling.
/// </summary>
public sealed class CollectionLifecycleTests
{
    private string _root = null!;
    private TestLog _log = null!;
    private FakeStorageAccess _storage = null!;
    private List<string> _calls = null!;
    private LibraryDatabase _database = null!;
    private LibraryDbWriter _writer = null!;
    private TaskCompletionSource? _purgeDone;
    private Func<CancellationToken, Task>? _scan;

    [SetUp]
    public void Create()
    {
        _root = Path.Combine(Path.GetTempPath(), "pocketmusic-start-" + Guid.NewGuid().ToString("N"));
        _log = new TestLog();
        _storage = new FakeStorageAccess(Path.Combine(_root, "Music", "PocketMusic"));
        _calls = [];
        _scan = null;
        _database = new LibraryDatabase(Path.Combine(_root, "files", "db", "library.db"));
        _writer = new LibraryDbWriter(_database, _log.For<LibraryDbWriter>());
    }

    [TearDown]
    public async Task Dispose()
    {
        await _writer.DisposeAsync();
        _log.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task Start_RunsMigrationsReconciliationScanThenPurge()
    {
        using var startup = CreateStartup(out var appState);

        await startup.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(_calls, Is.EqualTo(new[] { "migrate", "reconcile", "scan:full", "purge" }));
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(await appState.IsSetAsync(AppStateStore.AccessStepDone), Is.True, "The first-run step is passed before the scan.");
            Assert.That(Directory.Exists(CollectionPaths.Library(_storage.CollectionRoot)), Is.True);
            Assert.That(Directory.Exists(CollectionPaths.Inbox(_storage.CollectionRoot)), Is.True);
        });
    }

    [Test]
    public async Task UpgradeWaitsForGrantBeforeMigrationsAndReconcilesBeforeScan()
    {
        _storage.AwaitingUpgradeGrant = true;
        _storage.HasCollectionAccess = false;
        using var startup = CreateStartup(out _);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        startup.StatusChanged += (_, _) =>
        {
            if (startup.Status == CollectionStatus.WaitingForAccess) waiting.TrySetResult();
        };
        var boot = startup.StartAsync();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(_calls, Is.Empty);
        Assert.That(_writer.Ready.IsCompleted, Is.False);
        _storage.AwaitingUpgradeGrant = false;
        _storage.HasCollectionAccess = true;
        _storage.RaiseChanged();
        await boot;
        Assert.That(_calls, Is.EqualTo(new[] { "migrate", "reconcile", "scan:full", "purge" }));
    }

    [Test]
    public async Task AnotherFolder_IsScannedAtOnce_AndTheSameOneIsNotScannedAgain()
    {
        using var startup = CreateStartup(out _);
        await startup.StartAsync();
        _calls.Clear();
        _storage.RaiseChanged();
        _purgeDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        _storage.ChosenFolder = Path.Combine(_root, "Other");
        _storage.RaiseChanged();

        await _purgeDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(_calls, Is.EqualTo(new[] { "scan:full", "purge" }));
    }

    [Test]
    public async Task AnotherFolderChosenDuringAScan_DoesNotWaitForItsEnd()
    {
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scan = token =>
        {
            scanning.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        };
        using var startup = CreateStartup(out _);
        var start = startup.StartAsync();
        await scanning.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _scan = null;
        _purgeDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        _storage.ChosenFolder = Path.Combine(_root, "Other");
        _storage.RaiseChanged();

        await start.WaitAsync(TimeSpan.FromSeconds(5));
        await _purgeDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
    }

    [Test]
    public async Task TheSongsOfTheFormerFolder_WaitAsMissing_AndComeBackWithIt()
    {
        await using var library = await TempLibrary.CreateAsync();
        var first = Directory.CreateDirectory(Path.Combine(library.Root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(library.Root, "second")).FullName;
        var kept = AudioFiles.Tagged(Path.Combine(first, "a.mp3"), title: "First");
        AudioFiles.Tagged(Path.Combine(first, "t.mp3"), title: "Trashed");
        AudioFiles.Tagged(Path.Combine(second, "b.mp3"), title: "Second");
        var former = new FormerFolderFiles(library.Writer, library.Storage, library.Events, library.Time);
        library.Storage.ChosenFolder = first;
        await library.ScanAsync();
        var ids = (await library.Queries.GetVisibleTracksAsync()).ToDictionary(track => track.Title, track => track.Id);
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'trashed', trashed_at = 1 WHERE id = @id", ("@id", ids["Trashed"])));

        library.Storage.ChosenFolder = second;
        await former.RunAsync(default);
        await library.ScanAsync();

        Assert.That((await library.Queries.GetAllTracksAsync()).Select(track => (track.Title, track.Status)),
            Is.EquivalentTo(new[] { ("First", "missing"), ("Trashed", "trashed"), ("Second", "visible") }));
        Assert.That(File.Exists(kept), Is.True);
        Assert.That(library.Read(c => c.Query("SELECT path FROM file WHERE publish_state = 'missing'", row => row.GetString(0))), Is.EqualTo(new[] { kept }),
            "a copy in the new folder must not be taken for a song in the trash");

        library.Storage.ChosenFolder = first;
        await former.RunAsync(default);
        await library.ScanAsync();

        var back = (await library.Queries.GetAllTracksAsync()).Single(track => track.Status == "visible");
        Assert.That((back.Title, back.Id), Is.EqualTo(("First", ids["First"])), "the same track, with its likes and playlists");
    }

    [Test]
    public async Task RevokedGrantOnAColdStartKeepsMigratedDatabaseAvailableForLookup()
    {
        using (var connection = _database.OpenConnection())
        {
            await new MigrationRunner().ApplyAsync(connection, default);
        }
        _storage.HasCollectionAccess = false;
        _storage.AwaitingUpgradeGrant = UpgradeDatabasePreview.RequiresFolderGrant(_database);
        using var startup = CreateStartup(out _);
        await startup.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(_writer.Ready.IsCompletedSuccessfully, Is.True);
        Assert.That(_calls, Is.EqualTo(new[] { "migrate" }));
        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.WaitingForAccess));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_database.Path)!, RestoreSwitcher.StateFileName), "switching");
        Assert.That(UpgradeDatabasePreview.RequiresFolderGrant(_database), Is.True);
    }

    [Test]
    public async Task JournalPurgeFailureStillStartsCollection()
    {
        await _writer.MigrateAsync(new MigrationRunner());
        await _writer.ExecuteAsync(c => c.Execute("DROP TABLE outbound_log"));
        using var startup = CreateStartup(out _, new OutboundJournal(_writer, TimeProvider.System));
        await startup.StartAsync();
        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
        Assert.That(_log.Entries.Any(e => e.Message.Contains("Could not purge the outbound journal")), Is.True);
    }

    [Test]
    public async Task Start_FirstLaunch_CreatesDatabaseAtTheLatestVersion()
    {
        using var startup = CreateStartup(out _);

        await startup.StartAsync();

        var version = _database.Read(c => c.Scalar<long>("PRAGMA user_version"));
        Assert.That(version, Is.EqualTo(new MigrationRunner().LatestVersion));
    }

    [Test]
    public async Task Start_WithoutAccess_NeitherScansNorPurgesNorCreatesFolders()
    {
        _storage.HasCollectionAccess = false;
        using var startup = CreateStartup(out var appState);

        await startup.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(_calls, Is.EqualTo(new[] { "migrate" }), "the journal is reconciled when the access is there, not before");
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.WaitingForAccess));
            Assert.That(await appState.IsSetAsync(AppStateStore.AccessStepDone), Is.False);
            Assert.That(Directory.Exists(_storage.CollectionRoot), Is.False);
        });
    }

    [Test]
    public async Task Start_StorageNotMounted_WaitsForIt()
    {
        _storage.IsMounted = false;
        using var startup = CreateStartup(out _);

        await startup.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.WaitingForAccess));
            Assert.That(_calls, Does.Not.Contain("scan:full"));
        });
    }

    [Test]
    public async Task AccessGrantedLater_ContinuesWithScanAndPurge()
    {
        _storage.HasCollectionAccess = false;
        using var startup = CreateStartup(out _);
        await startup.StartAsync();
        var ready = new TaskCompletionSource();
        _purgeDone = ready;

        _storage.HasCollectionAccess = true;
        _storage.RaiseChanged();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(_calls, Is.EqualTo(new[] { "migrate", "reconcile", "scan:full", "purge" }));
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
        });
    }

    [Test]
    public async Task ResumeWithAccess_WhenReady_DoesNotScanAgain()
    {
        using var startup = CreateStartup(out _);
        await startup.StartAsync();

        _storage.RaiseChanged();
        await Task.Delay(50);

        Assert.That(_calls.Count(c => c == "scan:full"), Is.EqualTo(1));
    }

    [Test]
    public async Task AccessRevokedWhileRunning_ShowsGateWithoutScan_ThenReturnsAndScans()
    {
        using var startup = CreateStartup(out _);
        await startup.StartAsync();

        _storage.HasCollectionAccess = false;
        _storage.RaiseChanged();
        await WaitForAsync(() => startup.Status == CollectionStatus.WaitingForAccess);
        var scansWithoutAccess = _calls.Count(c => c == "scan:full");

        var ready = new TaskCompletionSource();
        _purgeDone = ready;
        _storage.HasCollectionAccess = true;
        _storage.RaiseChanged();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(scansWithoutAccess, Is.EqualTo(1));
            Assert.That(_calls.Count(c => c == "scan:full"), Is.EqualTo(2));
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task FolderCannotBeCreated_FolderErrorThenRetrySucceeds()
    {
        var music = Path.GetDirectoryName(_storage.CollectionRoot)!;
        Directory.CreateDirectory(music);
        File.SetUnixFileMode(music, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var startup = CreateStartup(out var appState);

        await startup.StartAsync();
        var failed = startup.Status;
        var scannedWhileFailed = _calls.Contains("scan:full");
        var rowsWhileFailed = _database.Read(c => c.Scalar<long>(
            "SELECT (SELECT count(*) FROM app_state) + (SELECT count(*) FROM track) + (SELECT count(*) FROM file) + (SELECT count(*) FROM scan_skip)"));
        var stepDoneWhileFailed = await appState.IsSetAsync(AppStateStore.AccessStepDone);

        File.SetUnixFileMode(music, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await startup.RetryAsync();

        Assert.Multiple(() =>
        {
            Assert.That(failed, Is.EqualTo(CollectionStatus.FolderError));
            Assert.That(scannedWhileFailed, Is.False);
            Assert.That(rowsWhileFailed, Is.Zero, "The folder error leaves the catalogue and onboarding rows untouched.");
            Assert.That(stepDoneWhileFailed, Is.False);
            Assert.That(_log.WithCode(LibraryCodes.FolderFailed), Is.Not.Empty);
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(_calls, Does.Contain("scan:full"));
        });
    }

    [Test]
    public void Folders_AlreadyPresent_FilesInsideStayUntouched()
    {
        var library = CollectionPaths.Library(_storage.CollectionRoot);
        Directory.CreateDirectory(library);
        var song = Path.Combine(library, "song.mp3");
        File.WriteAllBytes(song, [1, 2, 3]);
        var mtime = File.GetLastWriteTimeUtc(song);

        var created = new CollectionFolders(_storage, _log.For<CollectionFolders>(), new Core.Platform.LocalFileSystem()).TryEnsure();

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(File.ReadAllBytes(song), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(File.GetLastWriteTimeUtc(song), Is.EqualTo(mtime));
            Assert.That(Directory.Exists(CollectionPaths.Inbox(_storage.CollectionRoot)), Is.True);
        });
    }

    [Test]
    public void Hints_LibraryEventsAreCollectedPerFolderAndScannedAfterTwoQuietSeconds()
    {
        var time = new FakeTimeProvider();
        var scanner = new RecordingScanner(_calls);
        var inbox = new RecordingInbox();
        using var hints = new CollectionChangeHints(_storage, scanner, inbox, time, _log.For<CollectionChangeHints>());
        var library = CollectionPaths.Library(_storage.CollectionRoot);

        hints.OnEvent(Path.Combine(library, "Новая папка", "01.mp3"), CollectionEventKind.Written, isDirectory: false);
        time.Advance(TimeSpan.FromSeconds(1.5));
        hints.OnEvent(Path.Combine(library, "Новая папка", "02.mp3"), CollectionEventKind.Written, isDirectory: false);
        time.Advance(TimeSpan.FromSeconds(1.5));
        var beforeQuiet = scanner.Scopes.Count;
        time.Advance(TimeSpan.FromSeconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(beforeQuiet, Is.Zero, "Each event restarts the quiet period.");
            Assert.That(scanner.Scopes, Has.Count.EqualTo(1));
            Assert.That(scanner.Scopes[0].Folders, Is.EquivalentTo(new[] { Path.Combine(library, "Новая папка") }));
            Assert.That(inbox.Files, Is.Empty);
        });
    }

    [Test]
    public void Hints_FileStillBeingWritten_IsNotScannedUntilClosed()
    {
        var time = new FakeTimeProvider();
        var scanner = new RecordingScanner(_calls);
        using var hints = new CollectionChangeHints(_storage, scanner, new RecordingInbox(), time, _log.For<CollectionChangeHints>());
        var file = Path.Combine(CollectionPaths.Library(_storage.CollectionRoot), "Album", "01.flac");

        hints.OnEvent(file, CollectionEventKind.Created, isDirectory: false);
        time.Advance(TimeSpan.FromSeconds(10));
        var whileWriting = scanner.Scopes.Count;
        hints.OnEvent(file, CollectionEventKind.Written, isDirectory: false);
        time.Advance(CollectionChangeHints.Quiet);

        Assert.Multiple(() =>
        {
            Assert.That(whileWriting, Is.Zero);
            Assert.That(scanner.Scopes, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void Hints_BusyFolderDoesNotDelayAFinishedFileElsewhere_OpenFileHoldsItsFolder()
    {
        var time = new FakeTimeProvider();
        var scanner = new RecordingScanner(_calls);
        using var hints = new CollectionChangeHints(_storage, scanner, new RecordingInbox(), time, _log.For<CollectionChangeHints>());
        var library = CollectionPaths.Library(_storage.CollectionRoot);
        var busy = Path.Combine(library, "Busy");
        var done = Path.Combine(library, "Done");
        var copying = Path.Combine(library, "Copying");

        hints.OnEvent(Path.Combine(done, "01.mp3"), CollectionEventKind.Written, isDirectory: false);
        hints.OnEvent(copying, CollectionEventKind.Created, isDirectory: true);
        hints.OnEvent(Path.Combine(copying, "01.flac"), CollectionEventKind.Created, isDirectory: false);
        hints.OnEvent(Path.Combine(copying, "cover.jpg"), CollectionEventKind.Written, isDirectory: false);
        for (var second = 0; second < 20; second++)
        {
            hints.OnEvent(Path.Combine(busy, $"{second:00}.mp3"), CollectionEventKind.Written, isDirectory: false);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        var scanned = scanner.Scopes.SelectMany(s => s.Folders!).ToList();
        hints.OnEvent(Path.Combine(copying, "01.flac"), CollectionEventKind.Written, isDirectory: false);
        time.Advance(CollectionChangeHints.Quiet);

        Assert.Multiple(() =>
        {
            Assert.That(scanner.Scopes, Is.Not.Empty);
            Assert.That(scanned, Does.Contain(done), "The finished file is scanned within 2 s although Busy never went quiet.");
            Assert.That(scanned, Does.Not.Contain(busy));
            Assert.That(scanned, Does.Not.Contain(copying), "A folder with a file still being written waits for it.");
            Assert.That(scanner.Scopes.Last().Folders, Does.Contain(copying), "Once the file is closed its folder is scanned.");
        });
    }

    [Test]
    public void Hints_EventsUnderHiddenFoldersAreIgnored()
    {
        var time = new FakeTimeProvider();
        var scanner = new RecordingScanner(_calls);
        using var hints = new CollectionChangeHints(_storage, scanner, new RecordingInbox(), time, _log.For<CollectionChangeHints>());

        hints.OnEvent(Path.Combine(CollectionPaths.Library(_storage.CollectionRoot), ".stfolder", "Album", "01.mp3"), CollectionEventKind.Written, isDirectory: false);
        time.Advance(TimeSpan.FromSeconds(5));

        Assert.That(scanner.Scopes, Is.Empty);
    }

    [Test]
    public void Hints_HiddenAndSyncthingTemporaryFilesAreIgnored()
    {
        var time = new FakeTimeProvider();
        var scanner = new RecordingScanner(_calls);
        using var hints = new CollectionChangeHints(_storage, scanner, new RecordingInbox(), time, _log.For<CollectionChangeHints>());
        var album = Path.Combine(CollectionPaths.Library(_storage.CollectionRoot), "Album");

        hints.OnEvent(Path.Combine(album, ".01.mp3.tmp"), CollectionEventKind.Written, isDirectory: false);
        hints.OnEvent(Path.Combine(album, "~syncthing~01.mp3.tmp"), CollectionEventKind.Written, isDirectory: false);
        time.Advance(TimeSpan.FromSeconds(5));

        Assert.That(scanner.Scopes, Is.Empty);
    }

    [Test]
    public void Hints_InboxFileGoesToThePublisherAndIsNotScanned()
    {
        var time = new FakeTimeProvider();
        var scanner = new RecordingScanner(_calls);
        var inbox = new RecordingInbox();
        using var hints = new CollectionChangeHints(_storage, scanner, inbox, time, _log.For<CollectionChangeHints>());
        var file = Path.Combine(CollectionPaths.Inbox(_storage.CollectionRoot), "song.mp3");

        hints.OnEvent(file, CollectionEventKind.Written, isDirectory: false);
        time.Advance(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(inbox.Files, Is.EqualTo(new[] { file }));
            Assert.That(scanner.Scopes, Is.Empty);
        });
    }

    [Test]
    public void Hints_EventsOutsideTheCollectionAreIgnored()
    {
        var time = new FakeTimeProvider();
        var scanner = new RecordingScanner(_calls);
        using var hints = new CollectionChangeHints(_storage, scanner, new RecordingInbox(), time, _log.For<CollectionChangeHints>());

        hints.OnEvent(Path.Combine(_storage.CollectionRoot, ".backup", "song.mp3"), CollectionEventKind.Written, isDirectory: false);
        hints.OnEvent(Path.Combine(_root, "Music", "Other", "song.mp3"), CollectionEventKind.Written, isDirectory: false);
        time.Advance(TimeSpan.FromSeconds(5));

        Assert.That(scanner.Scopes, Is.Empty);
    }

    [Test]
    public void Progress_NotifiesPhaseChangesAtOnceAndCountsAtMostEvery250Ms()
    {
        var time = new FakeTimeProvider();
        var progress = new ScanProgressReporter(time);
        var seen = new List<ScanProgressState>();
        progress.Changed += (_, state) => seen.Add(state);

        progress.Report(new ScanProgressState(ScanPhase.Checking, 0, 10, true));
        progress.Report(new ScanProgressState(ScanPhase.Reading, 0, 10, true));
        for (var i = 1; i <= 10; i++)
        {
            progress.Report(new ScanProgressState(ScanPhase.Reading, i, 10, true));
        }

        time.Advance(ScanProgressReporter.MinInterval);
        progress.Report(new ScanProgressState(ScanPhase.Reading, 10, 10, true));
        progress.Report(new ScanProgressState(ScanPhase.Reading, 10, 11, true));
        progress.Complete(new ScanResult(ScanSkipReason.None, AddedTracks: 10));

        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(s => s.Phase), Is.EqualTo(new[] { ScanPhase.Checking, ScanPhase.Reading, ScanPhase.Reading, ScanPhase.Idle }));
            Assert.That(seen[2].Processed, Is.EqualTo(10));
            Assert.That(progress.Current, Is.EqualTo(ScanProgressState.Idle));
        });
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert.That(condition(), Is.True, "The condition was not reached in time.");
    }

    private LibraryStartup CreateStartup(out AppStateStore appState, OutboundJournal? journal = null)
    {
        appState = new AppStateStore(_writer);
        return new LibraryStartup(
            _writer,
            new RecordingMigrations(_calls),
            new RecordingReconciliation(_calls),
            _storage,
            appState,
            new CollectionFolders(_storage, _log.For<CollectionFolders>(), new Core.Platform.LocalFileSystem()),
            new RecordingScanner(_calls, token => _scan?.Invoke(token) ?? Task.CompletedTask),
            new RecordingPurger(_calls, () => _purgeDone?.TrySetResult()),
            _log.For<LibraryStartup>(), outboundJournal: journal);
    }

    private sealed class RecordingMigrations(List<string> calls) : IMigrationRunner
    {
        private readonly MigrationRunner _inner = new();

        public int LatestVersion => _inner.LatestVersion;

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
        {
            return _inner.GetPending(connection);
        }

        public Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            calls.Add("migrate");
            return _inner.ApplyAsync(connection, cancellationToken);
        }
    }

    private sealed class RecordingReconciliation(List<string> calls) : IStartupReconciliation
    {
        public bool IsComplete { get; private set; }

        public Task ReconcileAsync(CancellationToken cancellationToken)
        {
            calls.Add("reconcile");
            IsComplete = true;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingPurger(List<string> calls, Action onPurge) : ITrashPurger
    {
        public Task<PurgeResult> PurgeExpiredAsync(CancellationToken cancellationToken = default)
        {
            calls.Add("purge");
            onPurge();
            return Task.FromResult(new PurgeResult(0, 0, 0, false));
        }

        public Task<PurgeResult> PurgeNowAsync(IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<PurgeResult> EmptyTrashAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<long> GetTrashSizeAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(0L);
        }
    }

    private sealed class RecordingInbox : IInboxSink
    {
        public List<string> Files { get; } = [];

        public void OnInboxFile(string path)
        {
            Files.Add(path);
        }
    }

    private sealed class RecordingScanner(List<string> calls, Func<CancellationToken, Task>? wait = null) : ILibraryScanner
    {
        public List<ScanScope> Scopes { get; } = [];

        public bool IsRunning => false;

        public Task<ScanResult>? ActiveRun => null;

        public ScanScope? ActiveScope => null;

        public IReadOnlyCollection<string> KnownFolders => [];

        public async Task<ScanResult> ScanAsync(ScanScope scope, CancellationToken cancellationToken = default)
        {
            calls.Add(scope.IsFull ? "scan:full" : "scan:folders");
            Scopes.Add(scope);
            if (wait is not null)
                await wait(cancellationToken);
            return new ScanResult(ScanSkipReason.None);
        }

        public Task<ScanResult> RequestScanAsync(ScanScope scope)
        {
            return ScanAsync(scope);
        }

        public void Enqueue(string path)
        {
            _ = RequestScanAsync(ScanScope.ForFolders([Path.GetDirectoryName(path)!]));
        }

        public Task PauseAsync()
        {
            return Task.CompletedTask;
        }

        public void Resume()
        {
        }
    }
}
