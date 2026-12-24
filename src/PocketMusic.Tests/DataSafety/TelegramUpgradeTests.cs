using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Player;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

public sealed class TelegramUpgradeTests
{
    private TempLibrary _library = null!;
    private AppDirectories _directories = null!;
    private Secrets _secrets = null!;
    private FakeDownloadFiles _files = null!;

    private sealed class Secrets : ISecretStore
    {
        public HashSet<string> Stored { get; } = [];
        public List<string> Removed { get; } = [];
        public Action? BeforeRemove { get; set; }
        public Action? AfterRemove { get; set; }
        public bool Readable { get; set; } = true;
        public int Reads { get; private set; }

        public string Save(string value) => throw new NotSupportedException();

        public string? Read(string reference)
        {
            Reads++;
            return Readable && Stored.Contains(reference) ? "session" : null;
        }

        public void Remove(string reference)
        {
            BeforeRemove?.Invoke();
            Removed.Add(reference);
            Stored.Remove(reference);
            AfterRemove?.Invoke();
        }
    }

    [SetUp]
    public void Create()
    {
        _library = TempLibrary.CreateUnmigrated();
        _directories = new AppDirectories(Path.Combine(_library.Root, "files"), Path.Combine(_library.Root, "nobackup"));
        _files = new FakeDownloadFiles();
        _secrets = new Secrets();
    }

    [TearDown]
    public async Task Dispose() => await _library.DisposeAsync();

    private async Task SeedAsync(int version = 36, bool signedIn = true)
    {
        using var c = _library.Database.OpenWriteConnection();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= version)).ApplyAsync(c, CancellationToken.None);
        Assert.That(MigrationRunner.GetVersion(c), Is.EqualTo(version));
        File.WriteAllBytes(_library.Lib("Song.mp3"), [1, 2, 3]);
        c.Execute("""
            INSERT INTO recording(id,title) VALUES(1,'Song');
            INSERT INTO track(id,recording_id,title_norm,added_at) VALUES(1,1,'song',100);
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at) VALUES(1,@path,3,100,'mp3','mp3',100);
            INSERT INTO track_file(track_id,file_id,is_primary) VALUES(1,1,1);
            INSERT INTO playlist(id,name,kind,created_at) VALUES(1,'Дорога','manual',100);
            INSERT INTO playlist_item(playlist_id,pos,track_id) VALUES(1,0,1);
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface,context_track_id)
                VALUES('recording',1,'like',100,'now_playing',1);
            INSERT INTO app_setting(key,value,updated_at) VALUES('privacy.new-releases','off',100);
            INSERT INTO source_account(source,secret_ref) VALUES('Soulseek','keep');
            """, ("@path", _library.Lib("Song.mp3")));
        _secrets.Stored.Add("keep");
        if (version < 34 || !signedIn) return;

        _secrets.Stored.Add("old");
        c.Execute("""
            INSERT INTO provenance(file_id,source,source_id,fetched_at,verification_json)
                VALUES(1,'download','Telegram:c100/5',1773316800000,
                '{"account":"Канал","messageDate":1678622400000,"sourcePage":"https://t.me/music_channel/5"}');
            INSERT INTO telegram_feed_state(channel_id,newest_id) VALUES(100,5),(101,6);
            INSERT INTO telegram_feed_item VALUES(100,5,100,'{}'),(101,6,100,'{}');
            INSERT INTO app_setting(key,value,updated_at) VALUES('privacy.telegram-feed','off',100);
            INSERT INTO source_account(source,settings_json,secret_ref,retry_after_utc)
                VALUES('Telegram','{"channels":[{"id":100},{"id":101}]}','old',200);
            """);
    }

    private TelegramLeftovers Cleanup(LibraryDbWriter writer) =>
        new(writer, _secrets, _directories, _files, _library.Log.For<TelegramLeftovers>(), _library.Time);

    private async Task StartAsync(LibraryDbWriter writer, TelegramLeftovers? cleanup = null)
    {
        // With collection access pending the real startup still migrates and releases the writer, without a scan.
        _library.Storage.HasCollectionAccess = false;
        var runner = new MigrationRunner();
        var disk = new LocalFileSystem();
        using var startup = new LibraryStartup(writer, runner, _library.Reconciliation, _library.Storage, _library.AppState,
            new CollectionFolders(_library.Storage, _library.Log.For<CollectionFolders>(), disk), _library.Scanner, _library.Purger,
            _library.Log.For<LibraryStartup>(), new SafeMigrator(_library.Database, runner, disk, _library.Log.For<SafeMigrator>()),
            leftovers: cleanup ?? Cleanup(writer));
        await startup.StartAsync();
        Assert.That(startup.Status, Is.EqualTo(CollectionStatus.WaitingForAccess));
        Assert.That(writer.Ready.IsCompletedSuccessfully, Is.True);
    }

    private static async Task AssertLibraryAsync(LibraryDatabase database, bool hasOrigin)
    {
        using var c = database.OpenConnection();
        Assert.That(MigrationRunner.GetVersion(c), Is.EqualTo(new MigrationRunner().LatestVersion));
        Assert.That(TableClasses.FindUnclassified(c), Is.Empty);
        Assert.That(TableClasses.ListTables(c), Does.Not.Contain("telegram_feed_state").And.Not.Contain("telegram_feed_item"));
        Assert.That(c.Scalar<int>("SELECT count(*) FROM source_account WHERE source='Telegram'"), Is.Zero);
        Assert.That(c.Scalar<int>("SELECT count(*) FROM app_setting WHERE key='privacy.telegram-feed'"), Is.Zero);
        Assert.That(c.Scalar<string>("SELECT value FROM app_setting WHERE key='privacy.new-releases'"), Is.EqualTo("off"));
        Assert.That(c.Scalar<int>("SELECT count(*) FROM track"), Is.EqualTo(1));
        Assert.That(c.Scalar<int>("SELECT count(*) FROM v_track_playable_file"), Is.EqualTo(1));
        Assert.That(c.Scalar<int>("SELECT count(*) FROM playlist WHERE kind='manual'"), Is.EqualTo(1));
        Assert.That(c.Scalar<int>("SELECT count(*) FROM feedback WHERE kind='like'"), Is.EqualTo(1));
        var details = await new ShellQueries(database).GetTrackDetailsAsync(1);
        Assert.That(File.ReadAllBytes(details!.Path), Is.EqualTo(new byte[] { 1, 2, 3 }));
        if (!hasOrigin) return;
        var info = TrackInfo.Build(details, null, LoudnessMode.Off);
        Assert.That(info.Origin, Is.EqualTo("Telegram · Канал · сообщение 5 · 12 марта 2023"));
        Assert.That(info.SourceUri, Is.EqualTo(new Uri("https://t.me/music_channel/5")));
    }

    [TestCase(33, false, false)]
    [TestCase(36, false, false)]
    [TestCase(36, true, true)]
    [TestCase(36, true, false)]
    public async Task StartupRemovesTheSecretBeforeItsReferenceAndKeepsTheLibrary(int version, bool signedIn, bool readable)
    {
        await SeedAsync(version, signedIn);
        if (version == 36)
        {
            using var c = _library.Database.OpenConnection();
            Assert.That(TableClasses.FindUnclassified(c), Is.Empty);
            Assert.That(TableClasses.TablesOutside(c, TableClass.Open), Is.SupersetOf(new[] { "telegram_feed_item", "telegram_feed_state" }));
            Assert.That(TableClasses.Classify("telegram_feed_item"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("telegram_feed_state"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("source_account"), Is.EqualTo(TableClass.Open));
        }
        _secrets.Readable = readable;
        _secrets.BeforeRemove = () =>
        {
            Assert.That(_library.Writer.Ready.IsCompleted, Is.False);
            Assert.That(_library.Count("SELECT count(*) FROM source_account WHERE source='Telegram' AND secret_ref='old'"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT count(*) FROM sqlite_master WHERE name='telegram_feed_item'"), Is.Zero);
        };

        await StartAsync(_library.Writer);

        Assert.That(_secrets.Stored, Is.EquivalentTo(new[] { "keep" }));
        Assert.That(_secrets.Removed, Is.EqualTo(signedIn ? new[] { "old" } : Array.Empty<string>()));
        Assert.That(_secrets.Reads, Is.Zero);
        Assert.That(_library.Count("SELECT count(*) FROM source_account WHERE source='Soulseek' AND secret_ref='keep'"), Is.EqualTo(1));
        await AssertLibraryAsync(_library.Database, signedIn);
    }

    [Test]
    public async Task AccountWithoutASecretIsRemovedWithoutTouchingTheStore()
    {
        await SeedAsync(signedIn: false);
        using (var c = _library.Database.OpenConnection())
            c.Execute("INSERT INTO source_account(source) VALUES('Telegram')");

        await StartAsync(_library.Writer);

        Assert.That(_secrets.Removed, Is.Empty);
        await AssertLibraryAsync(_library.Database, false);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task InterruptionOnEitherSideOfSecretRemovalLeavesTheReferenceForNextStart(bool before)
    {
        await SeedAsync();
        static void Interrupt() => throw new IOException("private data");
        if (before) _secrets.BeforeRemove = Interrupt;
        else _secrets.AfterRemove = Interrupt;
        await StartAsync(_library.Writer);
        Assert.That(_library.Count("SELECT count(*) FROM source_account WHERE source='Telegram' AND secret_ref='old'"), Is.EqualTo(1));
        Assert.That(_secrets.Stored.Contains("old"), Is.EqualTo(before));
        Assert.That(_library.Log.Entries.Select(e => e.Message), Has.Some.Contains("IOException").And.None.Contains("private data"));
        _secrets.BeforeRemove = _secrets.AfterRemove = null;
        await _library.Writer.RunDetachedAsync(() => Task.CompletedTask);
        await using var restarted = new LibraryDbWriter(_library.Database, _library.Log.For<LibraryDbWriter>());
        await StartAsync(restarted);
        Assert.That(_secrets.Stored, Is.EquivalentTo(new[] { "keep" }));
        await AssertLibraryAsync(_library.Database, true);
    }

    [Test]
    public async Task OnlyUnfinishedTransfersAndTheirStagingAreDeleted()
    {
        await SeedAsync();
        using (var c = _library.Database.OpenConnection())
        {
            c.Execute("""
                INSERT INTO download_job(id,kind,target_ref,source,title,state,reason,created_at,updated_at) VALUES
                    (1,'track','1','Telegram','One','queued',NULL,100,100),
                    (2,'track','2','Telegram','Two','paused',NULL,100,100),
                    (3,'track','3','Telegram','Three','waiting_for_user','sign_in_required',100,100),
                    (4,'track','4','Telegram','Four','waiting_for_user','source_wait',100,100),
                    (5,'track','5','Telegram','Five','waiting_for_network','no_network',100,100),
                    (6,'track','6','Telegram','Six','downloading',NULL,100,100),
                    (7,'track','7','Telegram','Seven','resolving',NULL,100,100),
                    (8,'track','8','Telegram','Eight','verifying',NULL,100,100),
                    (9,'track','9','Telegram','Nine','publishing',NULL,100,100),
                    (10,'track','10','Soulseek','Ten','queued',NULL,100,100),
                    (11,'track','11','Telegram','Song','imported',NULL,100,100),
                    (12,'track','12','Telegram','Archive','failed','archive_rejected',100,100),
                    (13,'track','13','Telegram','Cancelled','cancelled',NULL,100,100),
                    (14,'track','14','Telegram','Failed','failed','sign_in_required',100,100);
                UPDATE download_job SET error_detail='zip_corrupt' WHERE id=12;
                INSERT INTO download_cover(job_id,album_id,tracks) VALUES(6,'a','[]');
                INSERT INTO better_copy_job(job_id,track_id,candidate_key,codec,created_at) VALUES(8,1,'copy','mp3',100);
                """);
        }
        string Folder(long id) => DownloadStaging.Of(_directories.StagingDirectory, id);
        for (var id = 1; id <= 10; id++)
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Folder(id)).FullName, "audio.part"), "part");

        await StartAsync(_library.Writer);

        var store = new DownloadJobStore(_library.Writer, _library.Time, _library.Log.For<DownloadJobStore>());
        var jobs = await store.GetAllAsync();
        Assert.That(jobs.Select(j => j.Id), Is.EqualTo(new long[] { 10, 11, 12, 13, 14 }));
        Assert.That(jobs[0].State, Is.EqualTo(DownloadState.Queued));
        Assert.That(jobs[2].ErrorDetail, Is.EqualTo("archive_rejected/zip_corrupt"));
        Assert.That(PocketMusic.Texts.DownloadTexts.Status(jobs[2]), Is.EqualTo("Архив не импортирован"));
        foreach (var job in jobs.Skip(1))
            Assert.That(DownloadActions.For(job), Does.Not.Contain(DownloadAction.SignIn).And.Not.Contain(DownloadAction.Retry));
        Assert.That(_library.Count("SELECT count(*) FROM download_job"), Is.EqualTo(5));
        Assert.That(_library.Count("SELECT count(*) FROM download_cover"), Is.Zero);
        Assert.That(_library.Count("SELECT count(*) FROM better_copy_job"), Is.Zero);
        Assert.That(Directory.GetDirectories(DownloadStaging.Root(_directories.StagingDirectory)), Is.EqualTo(new[] { Folder(10) }));
        await AssertLibraryAsync(_library.Database, true);
    }

    [TestCase(CrashSteps.Copying, "download")]
    [TestCase(CrashSteps.Copying, "lost")]
    [TestCase(CrashSteps.Renamed, "download")]
    [TestCase(CrashSteps.Published, "download")]
    [TestCase("file-swap-recorded", "replacement")]
    [TestCase("file-swap-recorded", "review")]
    [TestCase("file-swap-switched", "replacement")]
    public async Task ReconciliationSettlesInterruptedPublicationAndKeepsTheOriginalMessage(string step, string scenario)
    {
        var replacement = scenario is "replacement" or "review";
        await _library.Writer.MigrateAsync(new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 36)));
        // The indexer and the replacement of today work on the old database too.
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            ALTER TABLE file ADD COLUMN fact_watermark INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE file_swap ADD COLUMN displaced INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE file_swap ADD COLUMN copy_evidence TEXT;
            ALTER TABLE file_swap ADD COLUMN unattended INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE publish_job ADD COLUMN into_file_id INTEGER;
            ALTER TABLE publish_job ADD COLUMN is_own_track INTEGER NOT NULL DEFAULT 0;
            """));
        var data = DataSafetyFixture.Over(_library);
        var folder = DownloadStaging.Of(_directories.StagingDirectory, 1);
        var staged = AudioFiles.Tagged(Path.Combine(folder, "new.mp3"), "Песня", "Исполнитель");
        var hash = data.Files.ComputeSha256(staged);
        var crash = new ThrowingCrashPoint(step);
        var previous = replacement ? await data.Publisher.PublishAsync(data.Share(data.Stage("Старая копия"))) : null;
        var swaps = data.Swaps(crash);
        var version = previous is null ? null : await swaps.GetVersionAsync(previous.TrackId!.Value);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO download_job(id,kind,target_ref,source,source_id,url,title,state,staged_file,link_json,
                target_kind,target_track_id,expected_file_id,expected_sha256,swap_kind,created_at,updated_at)
            VALUES(1,'track','message','Telegram','c100/5','telegram:c100:7100/5','Песня',@state,@staged,
                '{"type":0,"account":"Канал","messageDate":1678622400000,"sourcePage":"https://t.me/music_channel/5"}',
                @kind,@track,@expected,@sha,@swap,100,100)
            """, ("@state", step == CrashSteps.Copying ? "verifying" : "publishing"), ("@staged", staged),
            ("@kind", replacement ? "replacement" : "new_track"), ("@track", previous?.TrackId),
            ("@expected", version?.FileId), ("@sha", version?.Sha256), ("@swap", replacement ? "manual" : null)));
        if (previous is not null)
        {
            var candidate = new FileSwapCandidate(previous.TrackId!.Value, version!, staged, NeedsReview: scenario == "review");
            Assert.ThrowsAsync<SimulatedCrash>(() => swaps.ReplaceAsync(
                new FileSwapRequest(FileSwapKind.Manual, [candidate]) { DownloadJobId = 1 }));
        }
        else
        {
            data.Restart(crash);
            Assert.ThrowsAsync<SimulatedCrash>(() => data.Publisher.PublishAsync(new PublishRequest(PublishKind.Download,
                staged, Staging: true, ProvenanceSourceId: "Telegram:c100/5", ProvenanceUrl: "telegram:c100:7100/5")));
        }

        // The 0.4.0 switch wrote the source ID and URL before the download could add its message metadata.
        if (step == "file-swap-switched")
            await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE provenance SET verification_json=NULL WHERE source='download'"));
        await _library.Writer.ExecuteAsync(c => c.Execute(
            "ALTER TABLE file DROP COLUMN fact_watermark; ALTER TABLE file_swap DROP COLUMN displaced; ALTER TABLE file_swap DROP COLUMN copy_evidence; ALTER TABLE file_swap DROP COLUMN unattended; "
            + "ALTER TABLE publish_job DROP COLUMN into_file_id; ALTER TABLE publish_job DROP COLUMN is_own_track;"));
        Assert.That(_library.Count("PRAGMA user_version"), Is.EqualTo(36));
        await _library.Writer.RunDetachedAsync(() => Task.CompletedTask);
        data.Restart();
        var cleanup = Cleanup(_library.Writer);
        await StartAsync(_library.Writer, cleanup);
        var store = new DownloadJobStore(_library.Writer, _library.Time, _library.Log.For<DownloadJobStore>());
        Assert.That(await store.GetAllAsync(), Is.Empty, "the queue cannot resume a retired transfer");
        Assert.That(_library.Count("SELECT count(*) FROM download_job"), Is.EqualTo(1));
        Assert.That(File.Exists(staged), Is.True, "the journal still owns the file until disk access returns");

        if (scenario == "lost")
        {
            File.Delete(staged);
            File.Delete(_library.Read(c => PublishJob.PartPathOf(c.Scalar<string>("SELECT target_path FROM publish_job")!)));
        }
        _library.Storage.HasCollectionAccess = true;
        var restoredSwaps = data.Swaps();
        var reconciler = new Reconciler(data.Journal, data.Publisher, data.Files, _library.Storage, _library.Log.For<Reconciler>(),
            swaps: restoredSwaps, leftovers: cleanup);
        await reconciler.ReconcileAsync(default);
        await reconciler.ReconcileAsync(default);

        if (scenario == "lost")
        {
            Assert.That(data.JobCount("failed"), Is.EqualTo(1));
            Assert.That(_library.Count("SELECT count(*) FROM download_job"), Is.Zero);
            Assert.That(Directory.Exists(folder), Is.False);
            Assert.That(data.TrackCount(), Is.Zero);
            return;
        }
        var job = (await store.GetAllAsync()).Single();
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(job.PublishJobId.HasValue, Is.EqualTo(!replacement));
        Assert.That(job.TrackId, Is.Not.Null);
        if (previous is not null) Assert.That(job.TrackId, Is.EqualTo(previous.TrackId));
        if (scenario == "review")
        {
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.AwaitingReview));
            Assert.That(File.Exists(staged), Is.True);
            var review = (await restoredSwaps.GetReviewsAsync()).Single();
            Assert.That((await restoredSwaps.ApproveReviewAsync(review.Id)).Switched, Is.True);
            Assert.That(File.Exists(staged), Is.False);
        }
        else Assert.That(Directory.Exists(folder), Is.False);
        Assert.That(data.TrackCount(), Is.EqualTo(1));
        var details = await new ShellQueries(_library.Database).GetTrackDetailsAsync(job.TrackId!.Value);
        Assert.That(data.Files.ComputeSha256(details!.Path), Is.EqualTo(hash));
        Assert.That(details.OriginId, Is.EqualTo("Telegram:c100/5"));
        var info = TrackInfo.Build(details, null, LoudnessMode.Off);
        Assert.That(info.Origin, Is.EqualTo("Telegram · Канал · сообщение 5 · 12 марта 2023"));
        Assert.That(info.SourceUri, Is.EqualTo(new Uri("https://t.me/music_channel/5")));
    }

    [Test]
    public async Task BusyStagingFolderIsRetriedWithoutResumingTheDownload()
    {
        await SeedAsync();
        using (var c = _library.Database.OpenConnection())
            c.Execute("""
                INSERT INTO download_job(kind,target_ref,source,title,state,created_at,updated_at)
                VALUES('track','1','Telegram','One','queued',100,100)
                """);
        _files.FailDelete = _ => true;
        await StartAsync(_library.Writer);
        var store = new DownloadJobStore(_library.Writer, _library.Time, _library.Log.For<DownloadJobStore>());
        Assert.That(await store.GetAllAsync(), Is.Empty);
        Assert.That(_library.Count("SELECT count(*) FROM download_job"), Is.EqualTo(1));
        _files.FailDelete = null;
        await StartAsync(_library.Writer);
        Assert.That(_library.Count("SELECT count(*) FROM download_job"), Is.Zero);
    }

    [TestCase("primary")]
    [TestCase("alternative")]
    [TestCase("status")]
    [TestCase("none")]
    [TestCase("malformed")]
    [TestCase("invalidStatus")]
    public async Task OnlySearchesWithRetiredCopiesAreDiscarded(string kind)
    {
        await SeedAsync();
        var results = new OnlineResultsBuilder(1, "Telegram");
        results.Add(new RawResult(RawKind.Track, kind == "primary" ? "Telegram" : "YouTubeMusic", "1", "Telegram", ["Artist"],
            null, 180000, Officiality.Release));
        results.Add(new RawResult(RawKind.Track, kind == "alternative" ? "Telegram" : "Soulseek", "2", "Telegram", ["Artist"],
            null, 180000, Officiality.TaggedFile));
        results.SetSource(new SourceState("Soulseek", SourceStatus.Failed, SourceFailure.ConnectionLost, 0));
        if (kind == "status") results.SetSource(new SourceState("Telegram", SourceStatus.Done, null, 0) { Id = "Telegram" });
        var json = kind switch
        {
            "malformed" => "{",
            "invalidStatus" => """{"sources":["invalid"]}""",
            _ => JsonSerializer.Serialize(results.Publish(), OnlineJson.Default.OnlineResults),
        };
        using (var c = _library.Database.OpenConnection())
            c.Execute("INSERT INTO search_session VALUES(1,'Telegram','tracks',72,@json,100)", ("@json", json));

        await StartAsync(_library.Writer);
        var saved = await new SearchSessionStore(_library.Writer, _library.Time).LoadAsync();

        if (kind is "primary" or "alternative")
        {
            Assert.That(saved, Is.Null);
            return;
        }
        Assert.That((saved!.Query, saved.Chip, saved.Scroll), Is.EqualTo(("Telegram", "tracks", 72d)));
        if (kind is "malformed" or "invalidStatus") Assert.That(saved.Results, Is.Null);
        else
        {
            Assert.That(saved.Results!.Sources.Single().Failure, Is.EqualTo(SourceFailure.ConnectionLost));
            Assert.That(ResultFilter.SourcesOf(saved.Results), Is.EquivalentTo(new[] { "YouTubeMusic", "Soulseek" }));
        }
    }

    [TestCase(33)]
    [TestCase(36)]
    public async Task RestoreMigratesTheRealOpenPartAndCleansTheSwitchedDatabase(int version)
    {
        await SeedAsync(version);
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var target = fixture.Data.Library;
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(fixture.BackupDirectory);
        File.Copy(_library.Lib("Song.mp3"), target.Lib("Song.mp3"));
        var openDb = Path.Combine(work, "open.db");
        var counts = PartBuilder.BuildDatabase(_library.Database.Path, TableClass.Open, openDb);
        Assert.That(counts.UserVersion, Is.EqualTo(version));
        if (version == 36)
        {
            Assert.That(BackupFixture.Count(openDb, "SELECT count(*) FROM telegram_feed_state"), Is.Zero);
            Assert.That(BackupFixture.Text(openDb, "SELECT secret_ref FROM source_account WHERE source='Telegram'"), Is.EqualTo("needs-login"));
        }
        PartBuilder.WriteOpenPart(openDb, Path.Combine(fixture.BackupDirectory, "library-2026-03-01.pmbak"), "legacy",
            target.Time.GetUtcNow(), counts, privateExpected: false, work, new LocalFileSystem());
        var rig = RestoreRig.For(fixture, migrations: MigrationRunner.LoadEmbedded());
        var cleanup = new TelegramLeftovers(target.Writer, _secrets, fixture.Data.Directories, _files, target.Log.For<TelegramLeftovers>(), target.Time);
        var switcher = new RestoreSwitcher(target.Writer, fixture.Data.Directories, fixture.Keys, [cleanup], new NoCrashPoint(),
            target.Log.For<RestoreSwitcher>());
        var service = new RestoreService(fixture.Catalog, rig.Builder, switcher, target.Storage, fixture.Data.Directories,
            fixture.Data.Files, target.Database);

        var status = await service.RestoreAsync(rig.Latest(), password: null, includeHistory: false);

        Assert.That(status, Is.EqualTo(RestoreStatus.Ready));
        Assert.That(_secrets.Removed, Is.EqualTo(version == 36 ? new[] { "needs-login" } : Array.Empty<string>()));
        await AssertLibraryAsync(target.Database, version == 36);
    }
}
