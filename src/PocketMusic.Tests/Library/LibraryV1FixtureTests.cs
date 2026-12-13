using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Library;

/// <summary>
/// The schema v1 sample database <c>Fixtures/db/library-v1.db</c>: the input of future migration tests.
/// </summary>
public sealed class LibraryV1FixtureTests
{
    private const string CollectionLibrary = "/storage/emulated/0/Music/PocketMusic/Library";

    [Test]
    public void Fixture_HasTheSampleRows()
    {
        var copy = Path.Combine(Path.GetTempPath(), "pocketmusic-v1-" + Guid.NewGuid().ToString("N") + ".db");
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db"), copy);
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString());
            connection.Open();

            Assert.Multiple(() =>
            {
                Assert.That(connection.Scalar<long>("PRAGMA user_version"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM artist WHERE kind = 'normal'"), Is.EqualTo(2));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM artist WHERE kind = 'various'"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM release"), Is.EqualTo(3));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM release WHERE disc_count = 2"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM track"), Is.EqualTo(6));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM file"), Is.EqualTo(6));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM v_track_status WHERE status = 'hidden'"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM v_track_status WHERE status = 'trashed'"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM v_track_status WHERE status = 'missing'"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM v_track_status WHERE status = 'visible'"), Is.EqualTo(3));
            });
        }
        finally
        {
            File.Delete(copy);
        }
    }

    [Test]
    public async Task V1Fixture_TwoLaterMigrations_RunInOrderAndKeepRowsAndIds()
    {
        var copy = Path.Combine(Path.GetTempPath(), "pocketmusic-v1-" + Guid.NewGuid().ToString("N") + ".db");
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db"), copy);
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString());
            connection.Open();
            var tracksBefore = connection.Query("SELECT id, title_norm, release_id FROM track ORDER BY id", r => (r.GetInt64(0), r.GetString(1), r.GetInt64OrNull(2)));
            var filesBefore = connection.Query("SELECT id, path FROM file ORDER BY id", r => (r.GetInt64(0), r.GetString(1)));
            var statusBefore = connection.Query("SELECT track_id, status FROM v_track_status ORDER BY track_id", r => (r.GetInt64(0), r.GetString(1)));

            // Version 3 reads the column version 2 adds, so it only succeeds when they run in order; they are given out of order.
            var two = new Migration(2, "rating", "ALTER TABLE track ADD COLUMN rating INTEGER NOT NULL DEFAULT 0;");
            var three = new Migration(3, "plays", """
                CREATE TABLE play_count (track_id INTEGER PRIMARY KEY REFERENCES track(id), plays INTEGER NOT NULL);
                INSERT INTO play_count (track_id, plays) SELECT id, rating FROM track;
                """);
            var runner = new MigrationRunner(new[] { three, two }.Concat(MigrationRunner.LoadEmbedded().Where(migration => migration.Version == 1)));
            await runner.ApplyAsync(connection, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(connection.Scalar<long>("PRAGMA user_version"), Is.EqualTo(3));
                Assert.That(connection.Query("SELECT id, title_norm, release_id FROM track ORDER BY id", r => (r.GetInt64(0), r.GetString(1), r.GetInt64OrNull(2))), Is.EqualTo(tracksBefore));
                Assert.That(connection.Query("SELECT id, path FROM file ORDER BY id", r => (r.GetInt64(0), r.GetString(1))), Is.EqualTo(filesBefore));
                Assert.That(connection.Query("SELECT track_id, status FROM v_track_status ORDER BY track_id", r => (r.GetInt64(0), r.GetString(1))), Is.EqualTo(statusBefore));
                Assert.That(connection.Query("SELECT track_id FROM play_count ORDER BY track_id", r => r.GetInt64(0)), Is.EqualTo(tracksBefore.Select(t => t.Item1)));
                Assert.That(connection.Scalar<long>("PRAGMA foreign_key_check"), Is.Zero);
            });
        }
        finally
        {
            File.Delete(copy);
        }
    }

    /// <summary>
    /// Regenerates the fixture in the source tree. Run by hand when the sample must change; schema v1 itself never changes.
    /// </summary>
    [Test]
    [Explicit("Writes Fixtures/db/library-v1.db in the source tree.")]
    public async Task Generate()
    {
        await using var library = await TempLibrary.CreateAsync();

        await IndexAsync(library, "Кино/Группа крови (1988)/01 Группа крови.mp3", "Группа крови", ["Кино"], "Группа крови", track: 1);
        await IndexAsync(library, "Кино/Группа крови (1988)/02 Закрой за мной дверь.mp3", "Закрой за мной дверь", ["Кино"], "Группа крови", track: 2);
        await IndexAsync(library, "Аквариум/Равноденствие/1-01 Поколение дворников.mp3", "Поколение дворников", ["Аквариум"], "Равноденствие", track: 1, disc: 1);
        await IndexAsync(library, "Аквариум/Равноденствие/2-01 Город золотой.mp3", "Город золотой", ["Аквариум"], "Равноденствие", track: 1, disc: 2);
        await IndexAsync(library, "Сборники/Хиты 80-х/01 Кукушка.mp3", "Кукушка", ["Кино"], "Хиты 80-х", track: 1, compilation: true);
        await IndexAsync(library, "Сборники/Хиты 80-х/02 Рок-н-ролл.mp3", "Рок-н-ролл", ["Аквариум"], "Хиты 80-х", track: 2, compilation: true);

        var tracks = await library.Queries.GetAllTracksAsync();
        long Id(string title)
        {
            return tracks.Single(t => t.Title == title).Id;
        }

        await library.Commands.HideTracksAsync([Id("Закрой за мной дверь")]);
        await library.Commands.TrashTracksAsync([Id("Рок-н-ролл")]);
        await library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET publish_state = 'missing', missing_since = @now WHERE path LIKE '%Город золотой.mp3'",
            ("@now", library.Time.GetUtcNow().ToUnixTimeMilliseconds())));

        var target = RepositoryPaths.File("src", "PocketMusic.Tests", "Fixtures", "db", "library-v1.db");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Delete(target);
        using (var connection = library.Database.OpenConnection())
        {
            connection.Execute("VACUUM INTO @target", ("@target", target));
        }

        // Smallest pages keep the committed file small; the source is in WAL mode, where the page size cannot change.
        using (var fixture = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString()))
        {
            fixture.Open();
            fixture.Execute("PRAGMA page_size = 512");
            fixture.Execute("VACUUM");
        }

        Assert.That(new FileInfo(target).Length, Is.LessThan(50 * 1024));
    }

    private static Task IndexAsync(
        TempLibrary library, string relative, string title, string[] artists, string album, int track, int? disc = null, bool compilation = false)
    {
        var tags = new TagSnapshot
        {
            Title = title,
            Artists = artists,
            Album = album,
            TrackNumber = track,
            DiscNumber = disc,
            DiscTotal = disc is null ? null : 2,
            IsCompilation = compilation,
            DurationMs = 180_000,
        };
        var path = CollectionLibrary + "/" + relative;
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)));
        // Phone paths, not inside the temporary Library/: the rows are written directly, as the indexer would.
        var facts = new FileFacts(path, 1000, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3"));
        var now = library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        return library.Writer.ExecuteAsync(c => LibraryIndexer.Index(c, new IndexRequest(facts, tags, sha, Provenance.LocalScan), now));
    }
}
