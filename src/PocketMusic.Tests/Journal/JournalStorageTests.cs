using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// Migration <c>0005_listening_journal.sql</c>, journal/feedback/resume/stats repositories, and the backup part of each journal table.
/// </summary>
public sealed class JournalStorageTests
{
    private string _directory = string.Empty;

    [SetUp]
    public void CreateDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "pocketmusic-journal-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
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
    public async Task Migration0005_FromV1Fixture_CreatesTablesIndexesAndPreservesCatalogue()
    {
        var path = Path.Combine(_directory, "library.db");
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db"), path);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        var tracksBefore = connection.Query("SELECT id, recording_id, release_id FROM track ORDER BY id",
            r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64OrNull(2)));

        var runner = new MigrationRunner();
        await runner.ApplyAsync(connection, CancellationToken.None);

        var objects = connection.Query("SELECT type || ':' || name FROM sqlite_master", r => r.GetString(0));
        var queueColumns = connection.Query("PRAGMA table_info(queue_entry)", r => r.GetString(1));

        Assert.Multiple(() =>
        {
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(runner.LatestVersion));
            Assert.That(objects, Is.SupersetOf(new[]
            {
                "table:play_event",
                "table:feedback",
                "table:resume_point",
                "table:listen_stats",
                "index:ix_play_event_ended_at",
                "index:ix_play_event_track_ended",
                "index:ix_play_event_session",
                "index:ix_play_event_started_at",
                "index:ix_resume_point_updated",
            }));
            Assert.That(queueColumns, Is.SupersetOf(new[] { "origin_surface_type", "origin_surface_id", "origin_initiated_by" }));
            Assert.That(connection.Query("SELECT id, recording_id, release_id FROM track ORDER BY id",
                r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64OrNull(2))), Is.EqualTo(tracksBefore));
            Assert.That(connection.Scalar<long>("PRAGMA foreign_key_check"), Is.Zero);
        });
    }

    [Test]
    public async Task Migration0005_FromPopulatedV2Queue_BackfillsOriginForSourceAndManualEntries()
    {
        var path = Path.Combine(_directory, "v2.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        var allMigrations = MigrationRunner.LoadEmbedded();
        var v2Runner = new MigrationRunner(allMigrations.Where(m => m.Version <= 2));
        await v2Runner.ApplyAsync(connection, CancellationToken.None);

        connection.Execute(
            """
            INSERT INTO playback_state (id, current_entry_id, position_ms, shuffle, shuffle_seed, repeat_mode,
                source_type, source_id, source_title, updated_at, ended, stop_after_current)
            VALUES (1, 10, 45000, 0, 1, 0, 'album', '42', 'Группа крови', 1000, 0, 0);
            INSERT INTO queue_entry (entry_id, seq, track_id, part, source_index) VALUES
                (10, 0, 1, 'source', 0),
                (11, 1, 99, 'manual', -1),
                (12, 2, 2, 'source', 1);
            """);

        var fullRunner = new MigrationRunner(allMigrations);
        await fullRunner.ApplyAsync(connection, CancellationToken.None);

        var rows = connection.Query(
            "SELECT entry_id, origin_surface_type, origin_surface_id, origin_initiated_by FROM queue_entry ORDER BY seq",
            r => (EntryId: r.GetInt64(0), SurfaceType: r.GetString(1), SurfaceId: r.GetStringOrNull(2), InitiatedBy: r.GetString(3)));

        Assert.That(rows, Is.EqualTo(new (long, string, string?, string)[]
        {
            (10L, "album", "42", "auto"),
            (11L, "queue_manual", null, "user"),
            (12L, "album", "42", "auto"),
        }));
    }

    [Test]
    public async Task Repositories_OpenCheckpointCloseDanglingStatsResumeAndReactionUniqueness()
    {
        // Shared in-memory SQLite URI so multiple connections (writer + readers) see the same in-memory database.
        var memoryUri = $"file:pm_repo_{Guid.NewGuid():N}?mode=memory&cache=shared";
        using var keepAlive = new SqliteConnection($"Data Source={memoryUri}");
        keepAlive.Open();

        var database = new LibraryDatabase(memoryUri);
        await using var writer = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
        await writer.MigrateAsync(new MigrationRunner());

        var events = new PlayEventRepository(writer);
        var stats = new ListenStatsRepository(writer);
        var feedback = new FeedbackRepository(writer);
        var resume = new ResumePointRepository(writer);

        // 1. Open event -> checkpoint -> counted close (> 50% of 180s).
        var firstId = await events.InsertOpenAsync(new NewPlayEvent(
            TrackId: 10,
            RecordingId: 100,
            SessionId: "s1",
            StartedAtUtc: 1_000_000,
            TzOffsetMin: 180,
            DurationMs: 180_000,
            InitialPositionMs: 0,
            SurfaceType: "album",
            SurfaceId: "5",
            InitiatedBy: "user",
            Route: EventRoute.Wired,
            RouteName: null,
            PrevTrackId: null));

        var open = await events.GetAsync(firstId);
        Assert.Multiple(() =>
        {
            Assert.That(open, Is.Not.Null);
            Assert.That(open!.EndedAtUtc, Is.Null);
            Assert.That(open.EndReason, Is.Null);
            Assert.That(open.LastCheckpointAtUtc, Is.EqualTo(1_000_000));
        });

        await events.CheckpointAsync(firstId, playedMs: 95_000, maxPosMs: 95_000, checkpointAtUtc: 1_095_000,
            pauseReason: PauseReason.User, pausedAtUtc: 1_095_000);
        var paused = await events.GetAsync(firstId);
        Assert.Multiple(() =>
        {
            Assert.That(paused!.PlayedMs, Is.EqualTo(95_000));
            Assert.That(paused.MaxPosMs, Is.EqualTo(95_000));
            Assert.That(paused.PauseReason, Is.EqualTo(PauseReason.User));
            Assert.That(paused.PausedAtUtc, Is.EqualTo(1_095_000));
        });

        var counted = await events.CloseAsync(firstId, endedAtUtc: 1_180_000, playedMs: 180_000, maxPosMs: 180_000,
            endReason: PlayEndReason.Completed);
        var closed = await events.GetAsync(firstId);
        var trackStats = await stats.GetAsync(10);

        Assert.Multiple(() =>
        {
            Assert.That(counted, Is.True);
            Assert.That(closed!.EndReason, Is.EqualTo(PlayEndReason.Completed));
            Assert.That(closed.EndedAtUtc, Is.EqualTo(1_180_000));
            Assert.That(closed.Counted, Is.True);
            Assert.That(trackStats, Is.EqualTo(new TrackListenStats(10, 1, 1_180_000)));
        });

        // 2. Dangling open event -> CloseDanglingAsKilledAsync closes with killed + process_killed.
        var danglingId = await events.InsertOpenAsync(new NewPlayEvent(
            TrackId: 11,
            RecordingId: 101,
            SessionId: "s1",
            StartedAtUtc: 1_200_000,
            TzOffsetMin: 180,
            DurationMs: 200_000,
            InitialPositionMs: 0,
            SurfaceType: "album",
            SurfaceId: "5",
            InitiatedBy: "auto",
            Route: EventRoute.BtHeadphones,
            RouteName: "WH-1000XM4",
            PrevTrackId: 10));
        await events.CheckpointAsync(danglingId, playedMs: 40_000, maxPosMs: 40_000, checkpointAtUtc: 1_240_000);

        var killedCount = await events.CloseDanglingAsKilledAsync();
        var killed = await events.GetAsync(danglingId);
        var stats11 = await stats.GetAsync(11);
        Assert.Multiple(() =>
        {
            Assert.That(killedCount, Is.EqualTo(1));
            Assert.That(killed!.EndReason, Is.EqualTo(PlayEndReason.Killed));
            Assert.That(killed.EndedAtUtc, Is.EqualTo(1_240_000));
            Assert.That(killed.SignalIgnore, Is.EqualTo(SignalIgnoreReason.ProcessKilled));
            Assert.That(killed.Counted, Is.False);
            Assert.That(stats11, Is.Null);
        });

        // 3. Feedback uniqueness and undo restore preserving id + created_at_utc.
        var reaction = await feedback.InsertAsync(FeedbackTargetType.Recording, 100, FeedbackKind.Like, 2_000_000, "now_playing", 10);
        Assert.ThrowsAsync<SqliteException>(() =>
            feedback.InsertAsync(FeedbackTargetType.Recording, 100, FeedbackKind.Like, 2_500_000, "menu", 10));

        var (_, addedAgain) = await feedback.AddIfMissingAsync(FeedbackTargetType.Recording, 100, FeedbackKind.Like, 2_900_000, "cover", 10);
        Assert.That(addedAgain, Is.False);

        var removed = await feedback.RemoveAsync(FeedbackTargetType.Recording, 100, FeedbackKind.Like);
        Assert.That(removed, Is.EqualTo(reaction));
        Assert.That(await feedback.GetAsync(FeedbackTargetType.Recording, 100, FeedbackKind.Like), Is.Null);

        // Like another recording while reaction 1 is removed: ID must NOT be reused, and restoring reaction 1 preserves both!
        var secondReaction = await feedback.InsertAsync(FeedbackTargetType.Recording, 200, FeedbackKind.Like, 2_750_000, "tracks", 20);
        Assert.That(secondReaction.Id, Is.Not.EqualTo(removed!.Id));

        var restored = await feedback.RestoreAsync(removed);
        var afterRestore = await feedback.GetAsync(FeedbackTargetType.Recording, 100, FeedbackKind.Like);
        var secondAfterRestore = await feedback.GetAsync(FeedbackTargetType.Recording, 200, FeedbackKind.Like);
        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            Assert.That(afterRestore, Is.EqualTo(reaction));
            Assert.That(secondAfterRestore, Is.EqualTo(secondReaction));
        });

        // 4. ResumePoint upsert + checkpoint preserving source_track_ids without rewriting JSON.
        await resume.UpsertAsync(new ResumePointRecord(
            ResumeObjectType.Queue, 0, TrackId: 10, SourceIndex: 0, PositionMs: 5_000, Finished: false,
            SourceTrackIds: [10, 11, 12], UpdatedAtUtc: 3_000_000), writeSourceTracks: true);
        await resume.UpsertAsync(new ResumePointRecord(
            ResumeObjectType.Queue, 0, TrackId: 10, SourceIndex: 0, PositionMs: 15_000, Finished: false,
            SourceTrackIds: null, UpdatedAtUtc: 3_010_000), writeSourceTracks: false);

        var savedResume = await resume.GetAsync(ResumeObjectType.Queue, 0);
        Assert.Multiple(() =>
        {
            Assert.That(savedResume, Is.Not.Null);
            Assert.That(savedResume!.PositionMs, Is.EqualTo(15_000));
            Assert.That(savedResume.SourceTrackIds, Is.EqualTo(new long[] { 10, 11, 12 }));
            Assert.That(savedResume.UpdatedAtUtc, Is.EqualTo(3_010_000));
        });
    }

    [Test]
    public async Task BackupParts_LikesAreOpen_HistoryStatsAndResumePointsArePrivate()
    {
        await using var library = await TempLibrary.CreateAsync();
        var outcome = await library.IndexAsync(library.Lib("Album", "01.mp3"), new()
        {
            Title = "Группа крови",
            Artists = ["Кино"],
            Album = "Группа крови",
            TrackNumber = 1,
            DurationMs = 240_000,
        });
        var track = (await library.Queries.GetTrackAsync(outcome.TrackId!.Value))!;

        // Every table of the migrated database has a class in the data-safety registry.
        Assert.Multiple(() =>
        {
            Assert.That(library.Read(TableClasses.FindUnclassified), Is.Empty);
            Assert.That(TableClasses.Classify("feedback"), Is.EqualTo(TableClass.Open));
            Assert.That(TableClasses.Classify("play_event"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("resume_point"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("listen_stats"), Is.EqualTo(TableClass.Private));
        });

        var events = new PlayEventRepository(library.Writer);
        var feedback = new FeedbackRepository(library.Writer);
        var resume = new ResumePointRepository(library.Writer);
        var stats = new ListenStatsRepository(library.Writer);

        var eventId = await events.InsertOpenAsync(new NewPlayEvent(
            track.Id, track.RecordingId, "s1", 1_000_000, 180, 240_000, 0,
            "album", track.ReleaseId?.ToString(), "user", EventRoute.Speaker, null, null));
        await events.CloseAsync(eventId, 1_200_000, 200_000, 200_000, PlayEndReason.Completed);
        await stats.RecordCountedPlayAsync(track.Id, 1_200_000);
        await feedback.InsertAsync(FeedbackTargetType.Recording, track.RecordingId, FeedbackKind.Like, 1_300_000, "now_playing", track.Id);
        await resume.UpsertAsync(new ResumePointRecord(
            ResumeObjectType.Album, track.ReleaseId!.Value, track.Id, 0, 50_000, false, null, 1_300_000));

        var openPath = Path.Combine(_directory, "open.db");
        var privatePath = Path.Combine(_directory, "private.db");
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, openPath);
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Private, privatePath);

        Assert.Multiple(() =>
        {
            Assert.That(Count(openPath, "SELECT count(*) FROM track"), Is.EqualTo(1));
            Assert.That(Count(openPath, "SELECT count(*) FROM feedback WHERE kind = 'like'"), Is.EqualTo(1));
            Assert.That(Count(openPath, "SELECT count(*) FROM play_event"), Is.Zero);
            Assert.That(Count(openPath, "SELECT count(*) FROM resume_point"), Is.Zero);
            Assert.That(Count(openPath, "SELECT count(*) FROM listen_stats"), Is.Zero);

            Assert.That(Count(privatePath, "SELECT count(*) FROM feedback"), Is.Zero);
            Assert.That(Count(privatePath, "SELECT count(*) FROM play_event"), Is.EqualTo(1));
            Assert.That(Count(privatePath, "SELECT count(*) FROM resume_point"), Is.EqualTo(1));
            Assert.That(Count(privatePath, "SELECT count(*) FROM listen_stats"), Is.EqualTo(1));
        });
    }

    private static long Count(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection.Scalar<long>(sql);
    }
}
