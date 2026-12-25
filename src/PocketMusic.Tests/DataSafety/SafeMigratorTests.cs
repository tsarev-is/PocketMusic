using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

[Category("Smoke")]
public sealed class SafeMigratorTests
{
    private string _folder = null!;
    private string _path = null!;
    private FaultyFileSystem _files = null!;

    [SetUp]
    public void Create()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pocketmusic-migr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _path = Path.Combine(_folder, "library.db");
        _files = new FaultyFileSystem();
    }

    [TearDown]
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task Migrate_OldSchema_MakesACopyMigratesAndKeepsTheRows()
    {
        MakeV1();
        var before = Rows(_path);

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(result.DatabaseVersion, Is.EqualTo(1));
            Assert.That(Version(_path), Is.EqualTo(Embedded().Max(m => m.Version)));
            Assert.That(File.Exists(result.CopyPath), Is.True);
            Assert.That(Version(result.CopyPath!), Is.EqualTo(1), "the copy is the database as it was before");
            foreach (var (table, content) in before)
            {
                Assert.That(Rows(_path, result.CopyPath)[table], Is.EqualTo(content), table);
            }
        });
    }

    [Test]
    public async Task Migrate_AScriptOfALowerNumberThatArrivesLate_IsAppliedBehindTheCopy()
    {
        // The database ran scripts 1 and 3; script 2 was on another branch and arrives with the next build.
        Migration[] first = [new(1, "a", "CREATE TABLE a (x)"), new(3, "c", "CREATE TABLE c (x)")];
        using (var connection = Open(_path))
        {
            await new MigrationRunner(first).ApplyAsync(connection, CancellationToken.None);
        }

        var result = await Migrator([first[0], new Migration(2, "b", "CREATE TABLE b (x)"), first[1]]).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Tables(_path), Does.Contain("b"), "the version of the database was already the latest, and the script still ran");
            Assert.That(Version(_path), Is.EqualTo(3));
            Assert.That(File.Exists(result.CopyPath), Is.True, "with the copy to go back to, as for any migration");
        });
    }

    [Test]
    public async Task Migrate_FinishedM1Database_PreservesDataAndAddsPrivacyThroughVersion12()
    {
        MakeV1();
        var migrations = Embedded().Where(m => m.Version <= 12).ToArray();
        Assert.That(migrations.Where(m => m.Version > 10).Select(m => (m.Version, m.Name)),
            Is.EqualTo(new[] { (11, "privacy"), (12, "outbound_runs") }));
        using (var connection = Open(_path))
        {
            await new MigrationRunner(migrations.Where(m => m.Version <= 10)).ApplyAsync(connection, CancellationToken.None);
            connection.Execute("INSERT INTO app_setting(key, value, updated_at) VALUES ('appearance.theme', 'dark', 42)");
            connection.Execute("INSERT INTO search_history(query, query_norm, at) VALUES ('Кино', 'кино', 43)");
            connection.Execute("""
                INSERT INTO playlist (id, name, kind, created_at) VALUES (1, 'Дорога', 'manual', 42);
                INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, 1);
                INSERT INTO play_event (
                    track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc,
                    duration_ms, played_ms, max_pos_ms, end_reason, surface_type, initiated_by, route,
                    last_checkpoint_at_utc, counted)
                VALUES (1, 1, 'm1', 42, 0, 43, 1000, 1000, 1000, 'completed', 'tracks', 'user', 'speaker', 43, 1);
                """);
            connection.Execute($"DROP TABLE {MigrationRunner.RecordTable}");
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(10));
        }
        var before = Rows(_path);

        var result = await Migrator(migrations).MigrateAsync();

        using var upgraded = Open(_path);
        var after = Rows(_path);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Version(result.CopyPath!), Is.EqualTo(10));
            Assert.That(MigrationRunner.GetVersion(upgraded), Is.EqualTo(12));
            foreach (var (table, content) in before)
            {
                Assert.That(after[table], Is.EqualTo(content), table);
            }
            Assert.That(after["outbound_log"], Is.Empty);
            Assert.That(after["source_account"], Is.Empty);
            Assert.That(upgraded.Query("SELECT name FROM pragma_table_info('outbound_log')", row => row.GetString(0)),
                Does.Contain("run_id").And.Contain("attempts").And.Contain("unsuccessful"));
            Assert.That(TableClasses.FindUnclassified(upgraded), Is.Empty);
        });
    }

    [Test]
    public async Task Migrate_Release030WithoutLedger_PreservesDiscographyWishlistAndPlaybackHistory()
    {
        var migrations = Embedded().ToList();
        var runner = new MigrationRunner(migrations);
        const string trackPlan = """
            {"position":1,"track":{"position":1,"disc":1,"number":1,"title":"Song","durationMs":225000,"recordingMbid":"d5d9c2c0-637a-4055-a07e-b6704fe9b51b"}}
            """;
        const string edition = """{"id":"edition","title":"Album"}""";
        using (var released = Open(_path))
        {
            // Release 0.3.0 applied the SQL directly and tracked only PRAGMA user_version.
            foreach (var script in migrations.Where(m => m.Version <= 19)) released.Execute(script.Sql);
            released.Execute("""
                PRAGMA user_version=19;
                INSERT INTO recording(id,title) VALUES(3,'Song');
                INSERT INTO track(id,recording_id,title_norm,added_at) VALUES(5,3,'song',100);
                INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at) VALUES(9,'Song.mp3',4000,100,'mp3','mp3',100);
                INSERT INTO track_file(track_id,file_id,is_primary) VALUES(5,9,1);
                INSERT INTO download_job(id,kind,target_ref,title,state,created_at,updated_at,discography_json)
                VALUES(12,'track','edition-track-1','Song','queued',100,100,@plan);
                INSERT INTO external_item(id,source,source_id,title,artist,created_at,origin,search_state,copy_count)
                VALUES(21,'YouTubeMusic','video','Song','Artist',100,'search','Found',2);
                INSERT INTO external_item(id,source,source_id,title,artist,created_at,kind,origin,edition_json)
                VALUES(22,'Edition','edition','Album','Artist',101,'release','discography',@edition);
                INSERT INTO play_event(id,track_id,recording_id,session_id,started_at_utc,tz_offset_min,ended_at_utc,
                    duration_ms,played_ms,max_pos_ms,end_reason,surface_type,initiated_by,route,last_checkpoint_at_utc,counted)
                VALUES(31,5,3,'previous-session',1000,180,226000,225000,225000,225000,'completed','tracks','user','speaker',226000,1);
                """, ("@plan", trackPlan), ("@edition", edition));
            Assert.That(UpgradeDatabasePreview.RequiresFolderGrant(new LibraryDatabase(_path)), Is.True);
            Assert.That(Tables(_path), Does.Not.Contain(MigrationRunner.RecordTable));
            Assert.That(runner.GetPending(released).Select(m => (m.Version, m.Name)),
                Is.EqualTo(new[] { (20, "history_imports"), (21, "audio_analysis"), (22, "lyrics_and_credits"), (23, "lyrics_steps"),
                    (24, "cover_origin"), (25, "source_edition"), (26, "restore_webm_albums"), (27, "file_swap"), (28, "account_transfer"),
                    (29, "copy_verification"), (30, "download_target"), (31, "download_artwork"), (32, "recheck_youtube_album_artwork"),
                    (33, "repair_collection_path_case"), (34, "telegram_source"), (35, "library_health"), (36, "library_health_replace"),
                    (37, "artist_follow"), (38, "recommendations"), (39, "quality_upgrades"), (40, "remove_telegram"), (41, "m3_leftovers"), (42, "generated_playlists"), (43, "wishlist_recheck"), (44, "home_surfaces"),
                    (45, "listening_recaps"), (46, "smart_playlists"), (47, "audio_embeddings"), (48, "internet_radio"), (49, "smooth_transitions"), (50, "discovery_by_sound"), (51, "recommendations_v2"), (52, "podcasts"), (53, "network_tracks"), (54, "network_search"), (55, "joint_credits"), (56, "album_quality_check"), (57, "network_loudness"), (58, "mix_family"), (59, "quality_offers"), (60, "quality_replacement"), (61, "copy_edition"), (62, "tidy_names"), (63, "album_changes"), (64, "mix_replaced"), (65, "artist_joins"), (66, "lyrics_of_every_file"), (67, "podcast_videos"), (68, "device_sync"), (69, "device_link"), (70, "sync_marks"), (71, "shared_player_settings"), (72, "sync_repairs"), (73, "sure_copies") }));
        }

        var result = await Migrator(runner).MigrateAsync();

        Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready), result.Error);
        Assert.That(Version(result.CopyPath!), Is.EqualTo(19));
        Assert.That(Tables(result.CopyPath!), Does.Not.Contain(MigrationRunner.RecordTable));
        using var upgraded = Open(_path);
        Assert.Multiple(() =>
        {
            Assert.That(MigrationRunner.GetVersion(upgraded), Is.EqualTo(new MigrationRunner().LatestVersion));
            Assert.That(runner.GetPending(upgraded), Is.Empty);
            Assert.That(upgraded.Query("SELECT file_id,state,lookup_requested,priority FROM file_analysis",
                r => (r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3))), Is.EqualTo(new[] { (9, "pending", 0, 0) }));
            Assert.That(upgraded.Query("SELECT state,discography_json,target_recording_mbid FROM download_job WHERE id=12",
                r => (r.GetString(0), r.GetString(1), r.GetString(2))),
                Is.EqualTo(new[] { ("queued", trackPlan, "d5d9c2c0-637a-4055-a07e-b6704fe9b51b") }));
            Assert.That(upgraded.Scalar<long>("""
                SELECT copy_count FROM external_item WHERE id=21 AND source_id='video' AND title='Song'
                    AND origin='search' AND search_state='Found' AND import_batches='{}'
                """), Is.EqualTo(2));
            Assert.That(upgraded.Scalar<string>("""
                SELECT edition_json FROM external_item WHERE id=22 AND kind='release' AND origin='discography' AND source_id='edition'
                """), Is.EqualTo(edition));
            Assert.That(upgraded.Scalar<long>("""
                SELECT played_ms FROM play_event WHERE id=31 AND track_id=5 AND recording_id=3 AND session_id='previous-session'
                    AND started_at_utc=1000 AND ended_at_utc=226000 AND route='speaker' AND counted=1
                    AND history_import_id IS NULL AND import_weight IS NULL AND import_batch IS NULL
                """), Is.EqualTo(225000));
            Assert.That(TableClasses.FindUnclassified(upgraded), Is.Empty);
        });
    }

    [Test]
    public async Task Migrate_V11Journal_BackfillsFailuresAndKeepsEachProviderUniqueWithinARun()
    {
        var migrations = Embedded().Where(m => m.Version <= 12).ToArray();
        using var connection = Open(_path);
        await new MigrationRunner(migrations.Where(m => m.Version <= 11)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            INSERT INTO outbound_log (id, operation, provider, at, ok, blocked) VALUES
                ('failed', 'Download', 'YouTube', 1, 0, 0),
                ('ok', 'Download', 'YouTube', 1, 1, 0)
            """);

        await new MigrationRunner(migrations).ApplyAsync(connection, CancellationToken.None);

        Assert.That(connection.Query("SELECT id, attempts, unsuccessful FROM outbound_log ORDER BY id",
            row => (row.GetString(0), row.GetInt32(1), row.GetInt32(2))), Is.EqualTo(new[] { ("failed", 1, 1), ("ok", 1, 0) }));
        connection.Execute("UPDATE outbound_log SET run_id = 'run' WHERE id = 'failed'");
        var duplicate = Assert.Throws<SqliteException>(() => connection.Execute("UPDATE outbound_log SET run_id = 'run' WHERE id = 'ok'"));
        Assert.That(duplicate!.SqliteExtendedErrorCode, Is.EqualTo(2067), "duplicate run/provider must hit the unique index");
        connection.Execute("UPDATE outbound_log SET provider = 'SoundCloud', run_id = 'run' WHERE id = 'ok'");
        Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM outbound_log WHERE run_id = 'run'"), Is.EqualTo(2));
    }

    [Test]
    public async Task Migrate_FailingMigration_PutsTheDatabaseBackFromTheCopy()
    {
        MakeV1();
        var before = Rows(_path);
        var latest = Embedded().Max(m => m.Version);
        var broken = Embedded().Append(new Migration(latest + 1, "broken", "ALTER TABLE track ADD COLUMN extra INTEGER; SELECT * FROM no_such_table;"));

        var result = await Migrator(broken).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Failed));
            Assert.That(result.Error, Does.Contain("no_such_table"));
            Assert.That(Version(_path), Is.EqualTo(1), "all migrations are undone, not only the failed one");
            Assert.That(Rows(_path), Is.EqualTo(before));
            Assert.That(Tables(_path), Does.Not.Contain("publish_job"));
        });
    }

    [Test]
    public async Task Migrate_AfterAFailure_TheNextRunMigrates()
    {
        MakeV1();
        var latest = Embedded().Max(m => m.Version);
        var broken = Embedded().Append(new Migration(latest + 1, "broken", "SELECT * FROM no_such_table;"));
        Assert.That((await Migrator(broken).MigrateAsync()).Status, Is.EqualTo(MigrationStatus.Failed));
        var fixedList = Embedded().Append(new Migration(latest + 1, "fixed", "ALTER TABLE track ADD COLUMN extra INTEGER;"));

        var result = await Migrator(fixedList).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Version(_path), Is.EqualTo(latest + 1));
        });
    }

    [Test]
    public async Task Migrate_ExceptionInTheMiddle_PutsTheDatabaseBackAndTheNextRunMigrates()
    {
        MakeV1();
        var before = Rows(_path);
        var latest = Embedded().Max(m => m.Version);

        var failed = await Migrator(new KillingRunner(new MigrationRunner(Embedded()))).MigrateAsync();
        var versionAfterFailure = Version(_path);
        var rowsAfterFailure = Rows(_path);
        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(failed.Status, Is.EqualTo(MigrationStatus.Failed));
            Assert.That(versionAfterFailure, Is.EqualTo(1));
            Assert.That(rowsAfterFailure, Is.EqualTo(before));
            Assert.That(rowsAfterFailure.Keys, Does.Not.Contain("half_done"));
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Version(_path), Is.EqualTo(latest));
            Assert.That(Rows(_path)["artist"], Does.Contain("Кино"));
        });
    }

    [Test]
    public async Task Migrate_ProcessKilledInTheMiddle_TheNextStartRollsBackAndKeepsTheOriginalCopy()
    {
        MakeV1();
        var before = Rows(_path);
        var latest = Embedded().Max(m => m.Version);
        var copy = Path.Combine(_folder, $"library.pre-v{latest}.db");

        // A kill is not an exception the migrator can handle: the marker and the copy stay behind.
        Assert.ThrowsAsync<OutOfMemoryException>(() => Migrator(new DyingRunner()).MigrateAsync());
        var copyBytes = File.ReadAllBytes(copy);
        Assert.That(File.Exists(_path + ".updating"), Is.True, "the interrupted upgrade is marked");

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Version(_path), Is.EqualTo(latest));
            Assert.That(Rows(_path, result.CopyPath)["artist"], Is.EqualTo(before["artist"]));
            Assert.That(File.Exists(_path + ".updating"), Is.False);
            Assert.That(Version(result.CopyPath!), Is.EqualTo(1), "the copy of the original survived the restart");
            Assert.That(copyBytes, Is.Not.Empty);
        });
    }

    [Test]
    public async Task Migrate_NewerSchema_IsRefusedAndTheFileIsNotChanged()
    {
        MakeV1();
        using (var connection = Open(_path))
        {
            connection.Execute("PRAGMA user_version = 99");
        }

        SqliteConnection.ClearAllPools();
        var before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_path)));

        var result = await Migrator(Embedded()).MigrateAsync();

        SqliteConnection.ClearAllPools();
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.NewerSchema));
            Assert.That(result.DatabaseVersion, Is.EqualTo(99));
            Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_path))), Is.EqualTo(before));
            Assert.That(Directory.EnumerateFiles(_folder, "library.pre-*"), Is.Empty);
        });
    }

    [Test]
    public async Task Migrate_NotEnoughSpaceForTheCopy_DoesNotStartAndSaysHowMuchToFree()
    {
        MakeV1();
        var before = Rows(_path);
        _files.FreeSpace = 1000;

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.NoSpace));
            Assert.That(result.BytesToFree, Is.GreaterThan(SafeMigrator.SpaceReserve - 1000));
            Assert.That(Version(_path), Is.EqualTo(1));
            Assert.That(Rows(_path), Is.EqualTo(before));
            Assert.That(Directory.EnumerateFiles(_folder, "library.pre-*"), Is.Empty);
        });
    }

    [Test]
    public async Task Migrate_KeepsOnlyTheLastCopy()
    {
        MakeV1();
        var latest = Embedded().Max(m => m.Version);
        var firstStep = Embedded().Take(latest).ToList();
        var oldCopy = Path.Combine(_folder, "library.pre-v1.db");
        File.WriteAllText(oldCopy, "old");

        await Migrator(firstStep).MigrateAsync();
        var second = Embedded().Append(new Migration(latest + 1, "more", "ALTER TABLE track ADD COLUMN extra INTEGER;")).ToList();
        await Migrator(second).MigrateAsync();

        Assert.That(Directory.EnumerateFiles(_folder, "library.pre-v*.db").Select(Path.GetFileName), Is.EqualTo(new[] { $"library.pre-v{latest + 1}.db" }));
    }

    [Test]
    public async Task Migrate_NewDatabase_NeedsNoCopy()
    {
        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(File.Exists(_path), Is.False, "the writer creates it");
        });
    }

    [Test]
    public async Task Migrate_CurrentDatabase_IsLeftAlone()
    {
        MakeV1();
        await Migrator(Embedded()).MigrateAsync();
        var copies = Directory.EnumerateFiles(_folder, "library.pre-*").ToList();
        File.Delete(copies.Single());

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Directory.EnumerateFiles(_folder, "library.pre-*"), Is.Empty);
        });
    }

    [Test]
    public async Task Fixtures_EveryReleasedDatabase_MigratesToTheCurrentSchemaKeepingItsRows()
    {
        var fixtures = Directory.EnumerateFiles(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db"), "*.db").ToList();
        Assert.That(fixtures, Is.Not.Empty);
        var latest = Embedded().Max(m => m.Version);

        foreach (var fixture in fixtures)
        {
            var copy = Path.Combine(_folder, "fx-" + Path.GetFileName(fixture));
            File.Copy(fixture, copy);
            var before = Counts(copy);

            var result = await new SafeMigrator(new LibraryDatabase(copy), new MigrationRunner(Embedded()), _files, NullLogger<SafeMigrator>.Instance).MigrateAsync();

            var after = Counts(copy);
            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready), fixture);
                Assert.That(Version(copy), Is.EqualTo(latest), fixture);
                foreach (var (table, count) in before)
                {
                    var expected = count + (table == "app_state" && before.GetValueOrDefault("file") > 0 ? 1 : 0);
                    Assert.That(after[table], Is.EqualTo(expected), $"{Path.GetFileName(fixture)}: {table}");
                }
            });
        }
    }

    private SafeMigrator Migrator(IEnumerable<Migration> migrations)
    {
        return Migrator(new MigrationRunner(migrations));
    }

    private SafeMigrator Migrator(IMigrationRunner runner)
    {
        return new SafeMigrator(new LibraryDatabase(_path), runner, _files, NullLogger<SafeMigrator>.Instance);
    }

    private static List<Migration> Embedded()
    {
        return MigrationRunner.LoadEmbedded().ToList();
    }

    private void MakeV1()
    {
        using var connection = Open(_path);
        var runner = new MigrationRunner(Embedded().Where(m => m.Version == 1));
        runner.ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
        // Released schemas predate the per-script migration record.
        connection.Execute($"DROP TABLE {MigrationRunner.RecordTable}");
        connection.Execute("INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1, 'Кино', 'кино', 'кино')");
        connection.Execute("INSERT INTO recording (id, title) VALUES (1, 'Кукушка')");
        connection.Execute("INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 1, 'кукушка', 5)");
        connection.Execute("INSERT INTO app_state (key, value) VALUES ('k', 'v')");
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static long Version(string path)
    {
        using var connection = Open(path);
        return connection.Scalar<long>("PRAGMA user_version");
    }

    private static List<string> Tables(string path)
    {
        using var connection = Open(path);
        return connection.Query("SELECT name FROM sqlite_master WHERE type = 'table'", r => r.GetString(0));
    }

    private static Dictionary<string, long> Counts(string path)
    {
        using var connection = Open(path);
        return TableClasses.ListTables(connection)
            .ToDictionary(t => t, t => connection.Scalar<long>($"SELECT COUNT(*) FROM \"{t}\""));
    }

    /// <summary>
    /// The content of every table of the database as text, to compare databases.
    /// </summary>
    // The rows of every table; with columnsFrom, only the tables and columns that database has (what a later script added is not compared).
    private static Dictionary<string, string> Rows(string path, string? columnsFrom = null)
    {
        using var connection = Open(path);
        using var columns = columnsFrom is null ? null : Open(columnsFrom);
        var result = new Dictionary<string, string>();
        foreach (var table in TableClasses.ListTables(columns ?? connection).Where(t => t != MigrationRunner.RecordTable))
        {
            using var command = connection.CreateCommand();
            var fields = string.Join(",", (columns ?? connection).Query($"PRAGMA table_info(\"{table}\")", r => r.GetString(1)));
            command.CommandText = $"SELECT {fields} FROM \"{table}\" ORDER BY rowid";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "∅" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            }

            result[table] = string.Join('\n', rows);
        }

        return result;
    }

    /// <summary>
    /// Applies the first pending migration and then dies, as the process does when it is killed.
    /// </summary>
    private sealed class KillingRunner(IMigrationRunner inner) : IMigrationRunner
    {
        public int LatestVersion => inner.LatestVersion;

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
        {
            return inner.GetPending(connection);
        }

        public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            // The first migration is half done when the process dies: its transaction never commits.
            await Task.Yield();
            using var command = connection.CreateCommand();
            command.CommandText = "BEGIN IMMEDIATE; CREATE TABLE half_done (x INTEGER);";
            command.ExecuteNonQuery();
            throw new SimulatedCrash("migration");
        }
    }

    private sealed class DyingRunner : IMigrationRunner
    {
        public int LatestVersion => MigrationRunner.LoadEmbedded().Max(m => m.Version);

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
        {
            return MigrationRunner.LoadEmbedded().Where(m => m.Version > 1).ToList();
        }

        public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            await Task.Yield();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE half_done (x INTEGER);";
            command.ExecuteNonQuery();
            throw new OutOfMemoryException("the process is gone");
        }
    }
}
