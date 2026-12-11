using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Library;

/// <summary>
/// The record of applied schema scripts: changes made on separate branches take numbers out of order and are renumbered when they
/// are integrated, so scripts are told by their names, and no script is skipped because a higher number ran first. A database of
/// release 0.3.0, a fresh one, and both histories of the development builds of this change are upgraded here.
/// </summary>
public sealed class MigrationRecordTests
{
    private string _path = null!;

    [SetUp]
    public void Create()
    {
        _path = Path.Combine(Path.GetTempPath(), "pocketmusic-record-" + Guid.NewGuid().ToString("N") + ".db");
    }

    [TearDown]
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static List<Migration> Embedded() => MigrationRunner.LoadEmbedded().ToList();

    private static Migration Script(string name) => Embedded().Single(m => m.Name == name);

    // A development build of lyrics and credits before the integration: the scripts of stage/m2 (1 to 15) and the lyrics scripts
    // under the numbers they had then, 20 and 21.
    private static List<Migration> TheBuildBeforeTheIntegration() =>
        [.. Embedded().Where(m => m.Version <= 15), Script("lyrics_and_credits") with { Version = 20 }, Script("lyrics_steps") with { Version = 21 }];

    private static List<int> Recorded(SqliteConnection connection) =>
        connection.Query($"SELECT version FROM {MigrationRunner.RecordTable} ORDER BY version", r => r.GetInt32(0));

    private static bool HasTable(SqliteConnection connection, string name) =>
        connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = @n", ("@n", name)) == 1;

    /// <summary>
    /// A database as an earlier build left it: the scripts up to a version, <c>user_version</c>, and no record.
    /// </summary>
    private void MakeLegacy(int upTo)
    {
        using var connection = Open();
        new MigrationRunner(Embedded().Where(m => m.Version <= upTo)).ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
        connection.Execute($"DROP TABLE {MigrationRunner.RecordTable}");
        Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(upTo));
    }

    [Test]
    public async Task AFreshDatabase_RunsEveryScript_AndRecordsEachOne()
    {
        using var connection = Open();
        var runner = new MigrationRunner();

        await runner.ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Embedded().Select(m => m.Version)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(runner.LatestVersion));
            Assert.That(runner.GetPending(connection), Is.Empty);
            Assert.That(Embedded().Select(m => m.Name), Does.Contain("lyrics_and_credits").And.Contain("lyrics_steps").And.None.Contains("placeholder"));
        });
    }

    [Test]
    public async Task ADatabaseOfRelease030_GetsTheScriptsFrom20To27_AndKeepsItsLyrics()
    {
        // Release 0.3.0: scripts 1 to 19, user_version 19, no record.
        MakeLegacy(19);
        using var connection = Open();
        Assert.That(HasTable(connection, MigrationRunner.RecordTable), Is.False);
        connection.Execute("INSERT INTO recording (id, title) VALUES (1, 'A'); INSERT INTO lyrics (recording_id, plain, source, fetched_at) VALUES (1, 'слова', 'tag', 5);");

        var runner = new MigrationRunner();
        Assert.That(runner.GetPending(connection).Select(m => (m.Version, m.Name)), Is.EqualTo(new[]
        {
            (20, "history_imports"), (21, "audio_analysis"), (22, "lyrics_and_credits"), (23, "lyrics_steps"), (24, "cover_origin"), (25, "source_edition"),
            (26, "restore_webm_albums"), (27, "file_swap"),
        }));
        await runner.ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, 27)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(27));
            Assert.That(runner.GetPending(connection), Is.Empty);
            Assert.That(connection.Scalar<string>("SELECT outcome FROM lyrics WHERE recording_id = 1"), Is.EqualTo("plain"));
            Assert.That(new[] { "enrichment_step", "history_import", "file_analysis", "cover_origin", "file_swap" }.Select(t => HasTable(connection, t)), Is.All.True);
        });
    }

    [Test]
    public async Task ADatabaseOfTheBuildBeforeTheIntegration_GetsTheLowerNumbers_AndTheLyricsScriptsAreNotRunTwice()
    {
        // History A: this change before the integration recorded its scripts as 20 and 21 over the scripts 1 to 15.
        using (var connection = Open())
        {
            await new MigrationRunner(TheBuildBeforeTheIntegration()).ApplyAsync(connection, CancellationToken.None);
            connection.Execute("INSERT INTO recording (id, title) VALUES (1, 'A'); INSERT INTO lyrics (recording_id, plain, source, fetched_at, outcome) VALUES (1, 'слова', 'tag', 5, 'plain');");
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(21));
        }

        using (var connection = Open())
        {
            var merged = new MigrationRunner();
            Assert.That(merged.GetPending(connection).Select(m => m.Version), Is.EqualTo(new[] { 16, 17, 18, 19, 20, 21, 24, 25, 26, 27 }),
                "the scripts are told by their names: 20 and 21 of that build are the lyrics scripts, 22 and 23 now");
            await merged.ApplyAsync(connection, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, 27)));
                Assert.That(connection.Query($"SELECT name FROM {MigrationRunner.RecordTable} WHERE version>=20 ORDER BY version", r => r.GetString(0)),
                    Is.EqualTo(new[] { "history_imports", "audio_analysis", "lyrics_and_credits", "lyrics_steps", "cover_origin", "source_edition", "restore_webm_albums",
                        "file_swap" }));
                Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(27), "user_version stays the highest applied number");
                Assert.That(merged.GetPending(connection), Is.Empty);
                Assert.That(connection.Scalar<string>("SELECT outcome FROM lyrics WHERE recording_id = 1"), Is.EqualTo("plain"));
                Assert.That(new[] { "history_import", "file_analysis", "enrichment_step", "cover_origin" }.Select(t => HasTable(connection, t)), Is.All.True);
            });
        }
    }

    [Test]
    public async Task ADatabaseOfTheBuildWithEmptyScripts16And17_GetsTheRealOnes_AndTheLyricsScriptIsNotRunTwice()
    {
        // History B: an earlier build of this change held 16 and 17 with empty scripts and ran the lyrics script as number 18.
        MakeLegacy(15);
        using var connection = Open();
        connection.Execute("INSERT INTO recording (id, title) VALUES (1, 'A'); INSERT INTO lyrics (recording_id, plain, source, fetched_at) VALUES (1, 'слова', 'tag', 5);");
        connection.Execute("INSERT INTO file (id, path, size, mtime, container, codec, tags_read_at) VALUES (7, '/music/a.mp3', 1, 1, 'mp3', 'mp3', 1);");
        using (var transaction = connection.BeginTransaction())
        {
            connection.Execute(Script("lyrics_and_credits").Sql);
            connection.Execute("INSERT INTO enrichment_item (file_id, outcome, lyrics_step, credits_step, created_at, updated_at) VALUES (7, 'found', 'waiting', 'done', 1, 1)");
            connection.Execute("PRAGMA user_version = 18");
            transaction.Commit();
        }

        var merged = new MigrationRunner();
        Assert.That(merged.GetPending(connection).Select(m => m.Version), Is.EqualTo(new[] { 16, 17, 18, 19, 20, 21, 23, 24, 25, 26, 27 }),
            "the real 16 to 21 are still to come; the lyrics script, number 22 now, has run");
        await merged.ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, 27)), "nothing of the other changes is skipped");
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(27));
            Assert.That(connection.Scalar<string>("SELECT outcome FROM lyrics WHERE recording_id = 1"), Is.EqualTo("plain"), "the lyrics are kept");
            Assert.That(connection.Scalar<string>("SELECT lyrics_step || '/' || credits_step FROM enrichment_step WHERE file_id = 7"), Is.EqualTo("waiting/done"),
                "the steps of that build move to their own table");
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM pragma_table_info('enrichment_item') WHERE name IN ('lyrics_step', 'credits_step')"), Is.Zero);
            Assert.That(merged.GetPending(connection), Is.Empty);
        });
    }

    [Test]
    public async Task EarlierWebmRepairKeepsItsRecordWhenSourceEditionTakesItsOldNumber()
    {
        using var connection = Open();
        var oldRepair = new Migration(25, "restore_webm_albums", "CREATE TABLE release_download_origin (folder TEXT NOT NULL);");
        await new MigrationRunner(Embedded().Where(m => m.Version < 25).Append(oldRepair)).ApplyAsync(connection, default);

        var merged = new MigrationRunner();
        Assert.That(merged.GetPending(connection).Select(m => m.Name), Is.EqualTo(new[] { "source_edition", "file_swap" }));
        await merged.ApplyAsync(connection, default);

        Assert.That(connection.Query($"SELECT name FROM {MigrationRunner.RecordTable} WHERE version>=25 ORDER BY version", r => r.GetString(0)),
            Is.EqualTo(new[] { "source_edition", "restore_webm_albums", "file_swap" }));
        Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(27));
        Assert.That(merged.GetPending(connection), Is.Empty);
    }

    [Test]
    public async Task ADatabaseThatRanTheWebmAlbumRestore_GetsOnlyTheFileSwapJournal()
    {
        // stage/m3 with phone round 1: scripts 1 to 26, the last one 0026_restore_webm_albums.
        using var connection = Open();
        await new MigrationRunner(Embedded().Where(m => m.Version <= 26)).ApplyAsync(connection, default);
        Assert.That(connection.Scalar<string>($"SELECT name FROM {MigrationRunner.RecordTable} WHERE version=26"), Is.EqualTo("restore_webm_albums"));

        var merged = new MigrationRunner();
        Assert.That(merged.GetPending(connection).Select(m => (m.Version, m.Name)), Is.EqualTo(new[] { (27, "file_swap") }));
        await merged.ApplyAsync(connection, default);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, 27)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(27));
            Assert.That(HasTable(connection, "file_swap"), Is.True);
            Assert.That(merged.GetPending(connection), Is.Empty);
        });
    }

    [Test]
    public async Task ARecordThatWasEmptied_IsReadLikeADatabaseFromBeforeTheRecord_NotAsOneThatRanNothing()
    {
        using var connection = Open();
        var runner = new MigrationRunner();
        await runner.ApplyAsync(connection, CancellationToken.None);
        connection.Execute($"DELETE FROM {MigrationRunner.RecordTable}");

        Assert.That(runner.GetPending(connection), Is.Empty, "the scripts are not run a second time over a schema that has them");
        await runner.ApplyAsync(connection, CancellationToken.None);

        Assert.That(Recorded(connection), Is.EqualTo(Embedded().Select(m => m.Version)), "the record is filled again");
    }

    [Test]
    public void TheNumbers_MayLeaveGaps_ButStartAtOneAndNeverRepeat()
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => new MigrationRunner([new Migration(1, "a", ""), new Migration(3, "c", "")]), Throws.Nothing, "a number held by another branch");
            Assert.That(() => new MigrationRunner([new Migration(2, "b", "")]), Throws.ArgumentException);
            Assert.That(() => new MigrationRunner([new Migration(1, "a", ""), new Migration(1, "b", "")]), Throws.ArgumentException);
        });
    }
}
