using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Library;

/// <summary>
/// The single writer, the read snapshots, the migration runner and schema v1.
/// </summary>
public sealed class DatabaseTests
{
    private string _directory = "";

    [SetUp]
    public void CreateDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "pocketmusic-db-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public void DeleteDirectory()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    public async Task Writer_ThousandParallelWritesFromEightTasks_AllCommitWithoutBusy()
    {
        var database = new LibraryDatabase(Path.Combine(_directory, "library.db"));
        await using var writer = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
        await writer.MigrateAsync(new MigrationRunner());

        using var stopReaders = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            var reads = 0;
            while (!stopReaders.IsCancellationRequested)
            {
                database.Read(c => c.Scalar<long>("SELECT count(*) FROM app_state"));
                reads++;
            }

            return reads;
        })).ToList();

        var writers = Enumerable.Range(0, 8).Select(t => Task.Run(async () =>
        {
            for (var i = 0; i < 125; i++)
            {
                var key = $"k{t}-{i}";
                await writer.ExecuteAsync(c => c.Execute("INSERT INTO app_state (key, value) VALUES (@k, 'v')", ("@k", key)));
            }
        }));
        await Task.WhenAll(writers);
        await stopReaders.CancelAsync();
        var readCounts = await Task.WhenAll(readers);

        Assert.Multiple(() =>
        {
            Assert.That(database.Read(c => c.Scalar<long>("SELECT count(*) FROM app_state")), Is.EqualTo(1000));
            Assert.That(readCounts, Has.All.GreaterThan(0));
        });
    }

    [Test]
    public async Task Reader_DuringWrites_SeesOneConsistentSnapshot()
    {
        var database = new LibraryDatabase(Path.Combine(_directory, "library.db"));
        await using var writer = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
        await writer.MigrateAsync(new MigrationRunner());
        await writer.ExecuteAsync(c => c.Execute("INSERT INTO app_state (key, value) VALUES ('a', '1')"));

        var (before, after) = await database.ReadAsync(c =>
        {
            var first = c.Scalar<long>("SELECT count(*) FROM app_state");
            writer.ExecuteAsync(w => w.Execute("INSERT INTO app_state (key, value) VALUES ('b', '2')")).GetAwaiter().GetResult();
            var second = c.Scalar<long>("SELECT count(*) FROM app_state");
            return (first, second);
        });

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(1));
            Assert.That(after, Is.EqualTo(1), "A read transaction must not see a commit made after it started.");
            Assert.That(database.Read(c => c.Scalar<long>("SELECT count(*) FROM app_state")), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Writer_FailingOperation_RollsBackAndRethrows()
    {
        var database = new LibraryDatabase(Path.Combine(_directory, "library.db"));
        await using var writer = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
        await writer.MigrateAsync(new MigrationRunner());

        Assert.ThrowsAsync<InvalidOperationException>(() => writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO app_state (key, value) VALUES ('x', '1')");
            throw new InvalidOperationException("boom");
        }));
        await writer.ExecuteAsync(c => c.Execute("INSERT INTO app_state (key, value) VALUES ('y', '1')"));

        Assert.That(database.Read(c => c.Query("SELECT key FROM app_state", r => r.GetString(0))), Is.EqualTo(new[] { "y" }));
    }

    [Test]
    public async Task Writer_OpensWalWithForeignKeys()
    {
        var database = new LibraryDatabase(Path.Combine(_directory, "library.db"));
        await using var writer = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
        await writer.MigrateAsync(new MigrationRunner());

        var (journal, foreignKeys) = await writer.ExecuteAsync(c => (c.Scalar<string>("PRAGMA journal_mode"), c.Scalar<long>("PRAGMA foreign_keys")));

        Assert.Multiple(() =>
        {
            Assert.That(journal, Is.EqualTo("wal"));
            Assert.That(foreignKeys, Is.EqualTo(1));
        });
    }

    [Test]
    public void Migrations_EmptyDatabase_ReachesLatestVersion()
    {
        using var connection = Open();
        var runner = new MigrationRunner();

        runner.ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(runner.LatestVersion, Is.GreaterThanOrEqualTo(1));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(runner.LatestVersion));
            Assert.That(runner.GetPending(connection), Is.Empty);
        });
    }

    [Test]
    public void Migrations_CurrentDatabase_RunNothing()
    {
        using var connection = Open();
        var runner = new MigrationRunner([new Migration(1, "one", "CREATE TABLE t (x);")]);
        runner.ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();

        var again = new MigrationRunner([new Migration(1, "one", "CREATE TABLE t (x);")]);

        Assert.Multiple(() =>
        {
            Assert.That(again.GetPending(connection), Is.Empty);
            Assert.DoesNotThrow(() => again.ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult(),
                "Running the script again would fail on the existing table.");
        });
    }

    [Test]
    public void Migrations_FailingSecondScript_KeepsVersionOneAndItsData()
    {
        using var connection = Open();
        var first = new Migration(1, "one", "CREATE TABLE t (x); INSERT INTO t VALUES (42);");
        new MigrationRunner([first]).ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();

        var failing = new Migration(2, "two", "CREATE TABLE u (y); INSERT INTO t VALUES (43); INSERT INTO missing_table VALUES (1);");
        Assert.Throws<SqliteException>(() => new MigrationRunner([first, failing]).ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult());

        Assert.Multiple(() =>
        {
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(1));
            Assert.That(connection.Query("SELECT x FROM t", r => r.GetInt64(0)), Is.EqualTo(new[] { 42L }));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name = 'u'"), Is.Zero);
        });
    }

    [Test]
    public void Migrations_EmbeddedScripts_AreNumberedFromOneWithoutGapsOrRepeats()
    {
        var versions = MigrationRunner.LoadEmbedded().Select(m => m.Version).ToList();

        Assert.That(versions, Is.EqualTo(Enumerable.Range(1, versions.Count)));
    }

    [Test]
    public void Migrations_GapInNumbers_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => _ = new MigrationRunner([new Migration(1, "a", ""), new Migration(3, "c", "")]));
        Assert.Throws<ArgumentException>(() => _ = new MigrationRunner([new Migration(1, "a", ""), new Migration(1, "b", "")]));
    }

    [Test]
    public void SchemaV1_HasAllTablesIndexesAndViews()
    {
        using var connection = Open();
        new MigrationRunner().ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
        var objects = connection.Query("SELECT type || ':' || name FROM sqlite_master", r => r.GetString(0));

        string[] expected =
        [
            "table:artist", "table:recording", "table:recording_artist", "table:release_group", "table:release", "table:track",
            "table:file", "table:track_file", "table:provenance", "table:artwork", "table:track_genre", "table:app_state",
            "table:scan_skip", "index:ix_file_sha256", "index:ix_file_size", "index:ix_track_position", "index:ix_release_key",
            "index:ix_artist_name_norm", "index:ix_track_state", "index:ux_track_file_primary", "view:v_track_visible",
            "view:v_track_status", "view:v_track_playable_file",
        ];
        Assert.That(objects, Is.SupersetOf(expected));
    }

    [Test]
    public void SchemaV1_SecondPrimaryCopy_IsRejectedByPartialUniqueIndex()
    {
        using var connection = Open();
        new MigrationRunner().ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
        connection.Execute(
            """
            INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1, 'A', 'a', '1a');
            INSERT INTO recording (id, title) VALUES (1, 'T');
            INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 1, 't', 0);
            INSERT INTO file (id, path, size, mtime, container, codec, tags_read_at) VALUES (1, '/a.mp3', 1, 1, 'mp3', 'mp3', 0);
            INSERT INTO file (id, path, size, mtime, container, codec, tags_read_at) VALUES (2, '/b.mp3', 1, 1, 'mp3', 'mp3', 0);
            INSERT INTO file (id, path, size, mtime, container, codec, tags_read_at) VALUES (3, '/c.mp3', 1, 1, 'mp3', 'mp3', 0);
            INSERT INTO track_file (track_id, file_id, is_primary) VALUES (1, 1, 1);
            INSERT INTO track_file (track_id, file_id, is_primary) VALUES (1, 2, 0);
            """);

        var exception = Assert.Throws<SqliteException>(() => connection.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (1, 3, 1)"));

        Assert.That(exception!.Message, Does.Contain("UNIQUE"));
    }

    private SqliteConnection Open()
    {
        return new LibraryDatabase(Path.Combine(_directory, "library.db")).OpenConnection();
    }
}
