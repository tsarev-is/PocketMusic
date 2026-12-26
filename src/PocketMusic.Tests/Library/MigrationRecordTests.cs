using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Library;

/// <summary>
/// The record of applied schema scripts: changes made on separate branches take numbers out of order and are renumbered when they
/// are integrated, so scripts are told by their names, and no script is skipped because a higher number ran first. A database of
/// release 0.3.0, a fresh one, and databases from earlier development and stage builds are upgraded here.
/// </summary>
public sealed class MigrationRecordTests
{
    private string _path = null!;

    private static readonly (int Version, string Name)[] CoverScripts =
    [
        (31, "download_artwork"), (32, "recheck_youtube_album_artwork"), (33, "repair_collection_path_case"),
    ];

    // The scripts of the Telegram source, after every script of stage.
    private static readonly (int Version, string Name)[] TelegramScripts = [(34, "telegram_source")];

    private static readonly (int Version, string Name)[] HealthScripts = [(35, "library_health"), (36, "library_health_replace")];

    // The script of artist follow.
    private static readonly (int Version, string Name)[] FollowScripts = [(37, "artist_follow")];

    // The script of the recommendations.
    private static readonly (int Version, string Name)[] RecommendationScripts = [(38, "recommendations")];

    // The script of quality upgrades.
    private static readonly (int Version, string Name)[] UpgradeScripts = [(39, "quality_upgrades")];

    // The scripts that follow M3.
    private static readonly (int Version, string Name)[] PostM3Scripts = [(40, "remove_telegram"), (41, "m3_leftovers")];

    // The script of generated playlists.
    private static readonly (int Version, string Name)[] EditionScripts = [(42, "generated_playlists")];

    private static readonly (int Version, string Name)[] RecheckScripts = [(43, "wishlist_recheck")];

    // The script of home surfaces.
    private static readonly (int Version, string Name)[] HomeScripts = [(44, "home_surfaces")];

    // The script of listening recaps.
    private static readonly (int Version, string Name)[] RecapScripts = [(45, "listening_recaps")];

    private static readonly (int Version, string Name)[] SmartScripts = [(46, "smart_playlists")];

    // The script of audio embeddings.
    private static readonly (int Version, string Name)[] SoundScripts = [(47, "audio_embeddings")];
    // The script of internet radio.
    private static readonly (int Version, string Name)[] RadioScripts = [(48, "internet_radio")];
    // The script of smooth transitions.
    private static readonly (int Version, string Name)[] TransitionScripts = [(49, "smooth_transitions")];
    // The script of discovery.
    private static readonly (int Version, string Name)[] DiscoveryScripts = [(50, "discovery_by_sound")];
    // The script of the recommendations by sound.
    private static readonly (int Version, string Name)[] FacetScripts = [(51, "recommendations_v2")];

    // The script of podcasts.
    private static readonly (int Version, string Name)[] PodcastScripts = [(52, "podcasts")];
    private static readonly (int Version, string Name)[] NetworkTrackScripts = [(53, "network_tracks"), (54, "network_search")];
    private static readonly (int Version, string Name)[] JointCreditScripts = [(55, "joint_credits"), (56, "album_quality_check")];
    private static readonly (int Version, string Name)[] LoudnessAndOfferScripts = [(57, "network_loudness"), (58, "mix_family"), (59, "quality_offers"), (60, "quality_replacement"), (61, "copy_edition"), (62, "tidy_names"), (63, "album_changes"), (64, "mix_replaced"), (65, "artist_joins"), (66, "lyrics_of_every_file"), (67, "podcast_videos"), (68, "device_sync"), (69, "device_link"), (70, "sync_marks"), (71, "shared_player_settings"), (72, "sync_repairs"), (73, "sure_copies")];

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
    public async Task HomeKeepsTheOldQueueAndGivesExistingEditionsAnUnreadState()
    {
        using var connection = Open();
        await new MigrationRunner(Embedded().Where(m => m.Version <= 43)).ApplyAsync(connection, default);
        connection.Execute("""
            INSERT INTO resume_point VALUES ('queue',0,8,1,42000,0,'[7,8]',123);
            INSERT INTO generated_issue(generator, slot, issue_date, visible_from, visible_utc, state, created_at)
            VALUES ('mix',1,'2026-03-01','2026-03-01T04:00',0,'ready',0);
            """);
        await new MigrationRunner().ApplyAsync(connection, default);
        Assert.That(connection.Scalar<long>("SELECT count(*) FROM resume_point WHERE object_type='queue' AND position_ms=42000 AND source_track_ids='[7,8]'"), Is.EqualTo(1));
        Assert.That(connection.Scalar<long>("SELECT count(*) FROM generated_issue WHERE seen_at IS NULL"), Is.EqualTo(1));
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
    public async Task ADatabaseOfRelease030_GetsTheScriptsFrom20To34_AndKeepsItsLyrics()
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
            (26, "restore_webm_albums"), (27, "file_swap"), (28, "account_transfer"), (29, "copy_verification"), (30, "download_target"),
        }.Concat(CoverScripts).Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts)));
        await runner.ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, runner.LatestVersion)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(runner.LatestVersion));
            Assert.That(runner.GetPending(connection), Is.Empty);
            Assert.That(connection.Scalar<string>("SELECT outcome FROM lyrics WHERE recording_id = 1"), Is.EqualTo("plain"));
            Assert.That(new[] { "enrichment_step", "history_import", "file_analysis", "cover_origin", "file_swap", "transfer_batch", "lyrics_offset" }
                .Select(t => HasTable(connection, t)), Is.All.True);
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
            Assert.That(merged.GetPending(connection).Select(m => m.Version), Is.EqualTo(Enumerable.Range(16, merged.LatestVersion - 15).Except([22, 23])),
                "the scripts are told by their names: 20 and 21 of that build are the lyrics scripts, 22 and 23 now");
            await merged.ApplyAsync(connection, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, merged.LatestVersion)));
                Assert.That(connection.Query($"SELECT name FROM {MigrationRunner.RecordTable} WHERE version>=20 ORDER BY version", r => r.GetString(0)),
                    Is.EqualTo(new[] { "history_imports", "audio_analysis", "lyrics_and_credits", "lyrics_steps", "cover_origin", "source_edition", "restore_webm_albums",
                        "file_swap", "account_transfer", "copy_verification", "download_target" }.Concat(CoverScripts.Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts).Select(m => m.Name))));
                Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(merged.LatestVersion), "user_version stays the highest applied number");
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
        Assert.That(merged.GetPending(connection).Select(m => m.Version), Is.EqualTo(Enumerable.Range(16, merged.LatestVersion - 15).Except([22])),
            "the real 16 to 21 are still to come; the lyrics script, number 22 now, has run");
        await merged.ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, merged.LatestVersion)), "nothing of the other changes is skipped");
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(merged.LatestVersion));
            Assert.That(connection.Scalar<string>("SELECT outcome FROM lyrics WHERE recording_id = 1"), Is.EqualTo("plain"), "the lyrics are kept");
            Assert.That(connection.Scalar<string>("SELECT lyrics_step || '/' || credits_step FROM enrichment_step WHERE file_id = 7"), Is.EqualTo("waiting/done"),
                "the steps of that build move to their own table");
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM pragma_table_info('enrichment_item') WHERE name IN ('lyrics_step', 'credits_step')"), Is.Zero);
            Assert.That(merged.GetPending(connection), Is.Empty);
        });
    }

    [Test]
    public async Task CopyVerificationBackfillPreservesExistingTrackAndAlbumGainAndRecognition()
    {
        using var connection = Open();
        await new MigrationRunner(Embedded().Where(m => m.Version < 29)).ApplyAsync(connection, default);
        var histogram = new uint[AnalysisTuning.HistogramBins];
        histogram[500] = 50;
        connection.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name) VALUES(1,'Artist','artist','artist');
            INSERT INTO recording(id,title) VALUES(1,'Song');
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at) VALUES(1,'Album','album',1,1);
            INSERT INTO track(id,recording_id,release_id,title_norm,added_at) VALUES(1,1,1,'song',1);
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at) VALUES(1,'/music/song.mp3',1,1,'mp3','mp3',1);
            INSERT INTO track_file(track_id,file_id,is_primary) VALUES(1,1,1);
            UPDATE file_analysis SET state='done',generation=7,loudness_lufs=-20,rg_track_gain_calc=2,true_peak=0.8,
                r128_hist=@hist,fingerprint='saved',fp_duration_ms=80000,lookup_requested=1 WHERE file_id=1;
            """, ("@hist", AlbumHistogram.Pack(histogram)));
        var albums = new AlbumAnalysisRefresh(NullLogger<AlbumAnalysisRefresh>.Instance);
        albums.Flush(connection);
        var albumGain = connection.Scalar<double>("SELECT rg_album_gain_calc FROM release WHERE id=1");
        await new MigrationRunner().ApplyAsync(connection, default);
        albums.Flush(connection);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Query("""
                SELECT state,generation,rg_track_gain_calc,true_peak,fingerprint,lookup_requested,effective_bitrate_kbps
                FROM file_analysis WHERE file_id=1
                """, r => (r.GetString(0), r.GetInt64(1), r.GetDouble(2), r.GetDouble(3), r.GetString(4),
                    r.GetBoolean(5), r.GetInt32OrNull(6))).Single(), Is.EqualTo(("done", 7L, 2d, 0.8, "saved", true, (int?)null)));
            Assert.That(connection.Scalar<double?>("SELECT rg_album_gain_calc FROM release WHERE id=1"), Is.EqualTo(albumGain));
            Assert.That(connection.Scalar<double?>("SELECT rg_album_peak_calc FROM release WHERE id=1"), Is.EqualTo(0.8));
            Assert.That(connection.Scalar<int>("SELECT analysis_dirty FROM release WHERE id=1"), Is.Zero);
        });
    }

    [TestCase(25)]
    [TestCase(26)]
    public async Task ADevelopmentDatabaseWithAnEarlierAccountTransferNumberKeepsItsRows(int previousVersion)
    {
        using var connection = Open();
        var scripts = Embedded();
        var previous = new MigrationRunner([.. scripts.Where(m => m.Version < previousVersion),
            Script("account_transfer") with { Version = previousVersion }]);
        await previous.ApplyAsync(connection, default);
        connection.Execute("""
            INSERT INTO transfer_batch(batch_key,source,file_hash,created_at,state)
            VALUES('old','spotify','sample',1,'applied')
            """);

        var merged = new MigrationRunner();
        var expected = previousVersion == 25
            ? new[] { (25, "source_edition"), (26, "restore_webm_albums"), (27, "file_swap"), (29, "copy_verification"), (30, "download_target") }
            : new[] { (26, "restore_webm_albums"), (27, "file_swap"), (29, "copy_verification"), (30, "download_target") };
        Assert.That(merged.GetPending(connection).Select(m => (m.Version, m.Name)), Is.EqualTo(expected.Concat(CoverScripts).Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts)));
        await merged.ApplyAsync(connection, default);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, merged.LatestVersion)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(merged.LatestVersion));
            Assert.That(connection.Scalar<string>("SELECT state FROM transfer_batch WHERE batch_key='old'"), Is.EqualTo("applied"));
            Assert.That(connection.Scalar<string>($"SELECT name FROM {MigrationRunner.RecordTable} WHERE version=28"), Is.EqualTo("account_transfer"));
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
        Assert.That(merged.GetPending(connection).Select(m => m.Name), Is.EqualTo(
            new[] { "source_edition", "file_swap", "account_transfer", "copy_verification", "download_target" }.Concat(CoverScripts.Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts).Select(m => m.Name))));
        await merged.ApplyAsync(connection, default);

        Assert.That(connection.Query($"SELECT name FROM {MigrationRunner.RecordTable} WHERE version>=25 ORDER BY version", r => r.GetString(0)),
            Is.EqualTo(new[] { "source_edition", "restore_webm_albums", "file_swap", "account_transfer", "copy_verification", "download_target" }
                .Concat(CoverScripts.Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts).Select(m => m.Name))));
        Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(merged.LatestVersion));
        Assert.That(merged.GetPending(connection), Is.Empty);
    }

    [TestCase(26)]
    [TestCase(27)]
    [TestCase(28)]
    [TestCase(29)]
    [TestCase(30)]
    public async Task AStageDatabaseGetsTheRemainingScriptsAndKeepsItsRows(int stageVersion)
    {
        using var connection = Open();
        await new MigrationRunner(Embedded().Where(m => m.Version <= Math.Min(stageVersion, 27))).ApplyAsync(connection, default);
        Assert.That(connection.Scalar<string>($"SELECT name FROM {MigrationRunner.RecordTable} WHERE version=26"), Is.EqualTo("restore_webm_albums"));
        connection.Execute("""
            INSERT INTO playlist(id,name,created_at,import_batch) VALUES(1,'Road',10,'history');
            INSERT INTO playlist_item(playlist_id,pos,added_at,title) VALUES(1,0,10,'Song');
            """);
        if (stageVersion >= 27)
            connection.Execute("INSERT INTO file_swap(id,kind,state,created_at) VALUES(7,'manual','review',15)");
        if (stageVersion >= 28)
        {
            await new MigrationRunner(Embedded().Where(m => m.Version <= stageVersion)).ApplyAsync(connection, default);
            connection.Execute("""
                INSERT INTO transfer_batch(batch_key,source,file_hash,created_at,state)
                VALUES('stage','spotify','sample',1,'applied')
                """);
        }
        if (stageVersion >= 29)
            connection.Execute("UPDATE file_swap SET verifier_version=1,alignment_ms=250 WHERE id=7");
        if (stageVersion == 30)
            connection.Execute("""
                INSERT INTO download_job(id,kind,target_ref,title,state,created_at,updated_at,target_kind,target_track_id,expected_file_id,expected_sha256,swap_kind)
                VALUES(1,'track','stage-track','Song','queued',1,1,'replacement',4,5,lower(hex(zeroblob(32))),'manual');
                """);

        var merged = new MigrationRunner();
        var expected = new[] { (27, "file_swap"), (28, "account_transfer"), (29, "copy_verification"), (30, "download_target") }
            .Where(m => m.Item1 > stageVersion).Concat(CoverScripts).Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts);
        Assert.That(merged.GetPending(connection).Select(m => (m.Version, m.Name)), Is.EqualTo(expected));
        await merged.ApplyAsync(connection, default);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, merged.LatestVersion)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(merged.LatestVersion));
            Assert.That(HasTable(connection, "file_swap"), Is.True);
            Assert.That(HasTable(connection, "transfer_batch"), Is.True);
            Assert.That(HasTable(connection, "lyrics_offset"), Is.True);
            Assert.That(connection.Query("SELECT title,legacy_batch,entry_id FROM playlist_item WHERE playlist_id=1",
                row => (row.GetString(0), row.GetString(1), row.GetInt64(2))), Is.EqualTo(new[] { ("Song", "history", 1L) }));
            if (stageVersion >= 27)
                Assert.That(connection.Scalar<string>("SELECT state FROM file_swap WHERE id=7"), Is.EqualTo("review"));
            if (stageVersion >= 28)
                Assert.That(connection.Scalar<string>("SELECT state FROM transfer_batch WHERE batch_key='stage'"), Is.EqualTo("applied"));
            if (stageVersion >= 29)
                Assert.That(connection.Query("SELECT verifier_version,alignment_ms FROM file_swap WHERE id=7",
                    row => (row.GetInt32(0), row.GetInt32(1))).Single(), Is.EqualTo((1, 250)));
            if (stageVersion == 30)
                Assert.That(connection.Query("SELECT target_kind,target_track_id,expected_file_id,swap_kind FROM download_job WHERE id=1",
                    row => (row.GetString(0), row.GetInt32(1), row.GetInt32(2), row.GetString(3))).Single(), Is.EqualTo(("replacement", 4, 5, "manual")));
            Assert.That(merged.GetPending(connection), Is.Empty);
        });
    }

    [TestCase(25, 1)]
    [TestCase(26, 1)]
    [TestCase(26, 2)]
    [TestCase(26, 3)]
    [TestCase(29, 1)]
    [TestCase(29, 2)]
    [TestCase(29, 3)]
    [TestCase(30, 1)]
    [TestCase(30, 2)]
    [TestCase(30, 3)]
    public async Task ADownloadCoverDevelopmentDatabaseKeepsItsMigrationsAndArtwork(int firstCoverVersion, int coverScriptCount)
    {
        using var connection = Open();
        var previous = CoverScripts.Take(coverScriptCount)
            .Select((m, index) => Script(m.Name) with { Version = firstCoverVersion + index });
        await new MigrationRunner([.. Embedded().Where(m => m.Version < firstCoverVersion), .. previous])
            .ApplyAsync(connection, default);
        connection.Execute("""
            INSERT INTO download_job (id,kind,target_ref,title,state,created_at,updated_at,artwork_json)
            VALUES (1,'track','stage-track','Song','queued',1,1,'{"trackCount":1}')
            """);

        var merged = new MigrationRunner();
        var missingCovers = CoverScripts.Skip(coverScriptCount).Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts);
        var stageScripts = new[] { (25, "source_edition"), (26, "restore_webm_albums"), (27, "file_swap"), (28, "account_transfer"), (29, "copy_verification"), (30, "download_target") }
            .Where(m => m.Item1 >= firstCoverVersion);
        Assert.That(merged.GetPending(connection).Select(m => (m.Version, m.Name)), Is.EqualTo(stageScripts.Concat(missingCovers)));
        await merged.ApplyAsync(connection, default);

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(connection), Is.EqualTo(Enumerable.Range(1, merged.LatestVersion)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(merged.LatestVersion));
            Assert.That(connection.Query($"SELECT version,name FROM {MigrationRunner.RecordTable} WHERE version>=29 ORDER BY version",
                row => (row.GetInt32(0), row.GetString(1))), Is.EqualTo(new[] { (29, "copy_verification"), (30, "download_target") }.Concat(CoverScripts).Concat(TelegramScripts).Concat(HealthScripts).Concat(FollowScripts).Concat(RecommendationScripts).Concat(UpgradeScripts).Concat(PostM3Scripts).Concat(EditionScripts).Concat(RecheckScripts).Concat(HomeScripts).Concat(RecapScripts).Concat(SmartScripts).Concat(SoundScripts).Concat(RadioScripts).Concat(TransitionScripts).Concat(DiscoveryScripts).Concat(FacetScripts).Concat(PodcastScripts).Concat(NetworkTrackScripts).Concat(JointCreditScripts).Concat(LoudnessAndOfferScripts)));
            Assert.That(connection.Scalar<long>("SELECT json_extract(artwork_json,'$.trackCount') FROM download_job WHERE id=1"), Is.EqualTo(1));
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
