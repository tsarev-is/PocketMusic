using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// Restore behaviour found wanting in review: binding of files, trust in the catalog, the job policy and the playback hook.
/// </summary>
public sealed class ReviewRestoreTests
{
    private string _folder = null!;
    private string _library = null!;

    [SetUp]
    public void Create()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pocketmusic-bind-" + Guid.NewGuid().ToString("N"));
        _library = Path.Combine(_folder, "Library");
        Directory.CreateDirectory(_library);
    }

    [TearDown]
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public void AFileThatMovedIntoThePathOfARowThatIsGone_IsBoundWithoutPathCollisions()
    {
        var existing = Write("Группа/a.mp3", "AAAA");
        var moved = Write("Группа/b.mp3", "BBBB");
        using var database = Database();
        // The file of row 2 now occupies the old path of the missing row 3.
        Insert(database, 1, existing, 4, Sha("AAAA"));
        Insert(database, 2, Path.Combine(_library, "Группа", "elsewhere.mp3"), 4, Sha("BBBB"));
        Insert(database, 3, moved, 7, "00");

        var result = new FileBinder(new LocalFileSystem()).Bind(database, _library, 100, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Kept, Is.EqualTo(1));
            Assert.That(result.Moved, Is.EqualTo(1));
            Assert.That(result.Missing, Is.EqualTo(1));
            Assert.That(Text(database, "SELECT path FROM file WHERE id = 2"), Is.EqualTo(moved));
            Assert.That(Text(database, "SELECT publish_state FROM file WHERE id = 3"), Is.EqualTo("missing"));
            Assert.That(Text(database, "SELECT COUNT(DISTINCT path) FROM file"), Is.EqualTo("3"));
        });
    }

    [Test]
    public void ThreeFilesCanExchangeTheirPaths()
    {
        var a = Write("a.mp3", "CCC");
        var b = Write("b.mp3", "A");
        var c = Write("c.mp3", "BB");
        using var database = Database();
        Insert(database, 1, a, 1, Sha("A"));
        Insert(database, 2, b, 2, Sha("BB"));
        Insert(database, 3, c, 3, Sha("CCC"));

        var result = new FileBinder(new LocalFileSystem()).Bind(database, _library, 100, CancellationToken.None);

        Assert.That(result.Moved, Is.EqualTo(3));
        Assert.That(database.Query("SELECT path FROM file ORDER BY id", r => r.GetString(0)), Is.EqualTo(new[] { b, c, a }));
    }

    [Test]
    public void ARowThatPointsOutsideTheLibrary_IsNeverBoundToThatFile()
    {
        var outside = Path.Combine(_folder, "secret.mp3");
        File.WriteAllText(outside, "AAAA");
        using var database = Database();
        Insert(database, 1, outside, 4, Sha("AAAA"));
        Insert(database, 2, Path.Combine(_library, "..", "secret.mp3"), 4, Sha("AAAA"));

        var result = new FileBinder(new LocalFileSystem()).Bind(database, _library, 100, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Kept, Is.Zero);
            Assert.That(result.Moved, Is.Zero);
            Assert.That(result.Missing, Is.EqualTo(2));
            Assert.That(Text(database, "SELECT COUNT(*) FROM file WHERE publish_state = 'missing'"), Is.EqualTo("2"));
        });
    }

    [Test]
    public void ARowFromAnotherPhonesLibraryPath_IsRebasedOnlyInsideTheLibrary()
    {
        var present = Write("Альбом/t.mp3", "TTTT");
        using var database = Database();
        Insert(database, 1, "/storage/emulated/0/Music/PocketMusic/Library/Альбом/t.mp3", 4, Sha("TTTT"));
        Insert(database, 2, "/storage/emulated/0/Music/PocketMusic/Library/../../x.mp3", 4, Sha("TTTT"));

        new FileBinder(new LocalFileSystem()).Bind(database, _library, 100, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(Text(database, "SELECT path FROM file WHERE id = 1"), Is.EqualTo(present));
            Assert.That(Text(database, "SELECT publish_state FROM file WHERE id = 2"), Is.EqualTo("missing"));
        });
    }

    [Test]
    public async Task APartThatWasSwappedAfterTheScan_IsNotRestoredAndTheDatabaseStaysAsItWas()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var first = await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var second = await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var chosen = fixture.Catalog.Scan(fixture.BackupDirectory).Single(e => e.Id == first.SnapshotId);
        // The private part of the chosen pair is replaced by the private part of the other snapshot.
        File.Copy(second.Private.Path!, first.Private.Path!, overwrite: true);
        var before = BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM track");

        var status = await rig.Service.RestoreAsync(chosen, "correct horse", includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.Not.EqualTo(RestoreStatus.Ready));
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task APairWithADatabaseOfANewerSchemaThanTheApp_IsMarkedNewerVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var older = new SnapshotCatalog(fixture.Data.Files, new MigrationRunner(MigrationRunner.LoadEmbedded().Take(1)));

        var entry = older.Scan(fixture.BackupDirectory).Single();

        Assert.Multiple(() =>
        {
            Assert.That(entry.Open!.Status, Is.EqualTo(PartStatus.NewerVersion));
            Assert.That(SnapshotCatalog.Preferred([entry]), Is.Null.Or.Property("Id").Not.EqualTo(entry.Id));
        });
    }

    [Test]
    public async Task TheJobPolicy_WaitsForTheOutcomeAndRunsWithoutAccessToRecordIt()
    {
        var status = new FakeCollectionStatus();
        var wait = BackupJobPolicy.WaitForOutcomeAsync(status, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.That(wait.IsCompleted, Is.False, "the job does not sample the status while the start is running");

        status.Set(CollectionStatus.WaitingForAccess);
        var outcome = await wait;

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(CollectionStatus.WaitingForAccess));
            Assert.That(BackupJobPolicy.ShouldRun(outcome), Is.True, "no access is recorded, not skipped");
            Assert.That(BackupJobPolicy.ShouldRun(CollectionStatus.RestoreOffered), Is.False);
            Assert.That(BackupJobPolicy.ShouldRun(CollectionStatus.MigrationFailed), Is.False);
        });
    }

    [Test]
    public async Task TheJobPolicy_GivesUpWhenTheStartNeverEnds()
    {
        var status = new FakeCollectionStatus();

        Assert.ThrowsAsync<TimeoutException>(() => BackupJobPolicy.WaitForOutcomeAsync(status, TimeSpan.FromMilliseconds(50), CancellationToken.None));
        await Task.CompletedTask;
    }

    [Test]
    public async Task ThePlaybackParticipant_StopsPlaybackBeforeTheDatabaseIsReplaced()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var log = new List<string>();
        var rig = RestoreRig.For(fixture);
        var switcher = new RestoreSwitcher(
            fixture.Data.Library.Writer, fixture.Data.Directories, fixture.Keys,
            [new PlaybackRestoreParticipant([new RecordingPlayback(log)]), new RecordingParticipant("queue", log)],
            new NoCrashPoint(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RestoreSwitcher>.Instance);
        var build = await rig.Builder.BuildAsync(rig.Latest(), "correct horse", includeHistory: true);

        var switched = await switcher.SwitchAsync(build);

        Assert.Multiple(() =>
        {
            Assert.That(switched, Is.True);
            Assert.That(log.First(), Is.EqualTo("playback stopped"), "before every other participant and before the files move");
            Assert.That(log, Does.Contain("before queue"));
        });
    }

    [Test]
    public async Task Detach_WithAReaderThatBlocksTheCheckpoint_FailsAndTheDatabaseIsNotTouched()
    {
        var path = Path.Combine(_folder, "library.db");
        var database = new LibraryDatabase(path);
        await using var writer = new LibraryDbWriter(database, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryDbWriter>.Instance);
        await writer.MigrateAsync(new MigrationRunner());
        await writer.ExecuteAsync(c => c.Execute("INSERT INTO app_state (key, value) VALUES ('a', '1')"));
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        reader.Open();
        reader.Execute("BEGIN");
        reader.Scalar<long>("SELECT COUNT(*) FROM app_state");
        await writer.ExecuteAsync(c => c.Execute("INSERT INTO app_state (key, value) VALUES ('b', '2')"));
        var ran = false;

        Assert.ThrowsAsync<IOException>(() => writer.RunDetachedAsync(() =>
        {
            ran = true;
            return Task.CompletedTask;
        }));

        reader.Execute("COMMIT");
        await writer.ExecuteAsync(c => c.Execute("INSERT INTO app_state (key, value) VALUES ('c', '3')"));
        Assert.Multiple(() =>
        {
            Assert.That(ran, Is.False, "the files are not handed over while the log holds committed rows");
            Assert.That(File.Exists(path), Is.True);
            Assert.That(database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM app_state WHERE key IN ('a','b','c')")), Is.EqualTo(3));
        });
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_library, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Sha(string content)
    {
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }

    private SqliteConnection Database()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        connection.Execute("CREATE TABLE file (id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE, size INTEGER NOT NULL, sha256 TEXT, publish_state TEXT NOT NULL DEFAULT 'published', missing_since INTEGER)");
        return connection;
    }

    private static void Insert(SqliteConnection database, long id, string path, long size, string sha)
    {
        database.Execute("INSERT INTO file (id, path, size, sha256) VALUES (@id, @path, @size, @sha)", ("@id", id), ("@path", path), ("@size", size), ("@sha", sha));
    }

    private static string Text(SqliteConnection database, string sql)
    {
        return Convert.ToString(database.Scalar<object>(sql), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private sealed class RecordingPlayback(List<string> log) : IPlaybackReset
    {
        public Task StopAndClearQueueAsync()
        {
            log.Add("playback stopped");
            return Task.CompletedTask;
        }
    }
}
