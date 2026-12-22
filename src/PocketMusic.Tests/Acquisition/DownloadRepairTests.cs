using System.Runtime.CompilerServices;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Analysis;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

public sealed class DownloadRepairTests
{
    [Test]
    public async Task RepairChecksOnlyDownloadsAndReplacesTheFileWithoutChangingTrackIdentity()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var damaged = await PublishAsync(h, "damaged", damaged: true);
        var healthy = await PublishAsync(h, "healthy", damaged: false);
        var local = await PublishAsync(h, "local", damaged: true, download: false);
        var originalHash = h.Files.Sha256(damaged.TargetPath!);
        var healthyHash = h.Files.Sha256(healthy.TargetPath!);
        var localHash = h.Files.Sha256(local.TargetPath!);
        await SeedTrackStateAsync(h, damaged.TrackId!.Value);
        var damagedFile = h.Library.Read(c => c.Scalar<long>("SELECT id FROM file WHERE path=@p", ("@p", damaged.TargetPath)));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE provenance SET original_format='webm',original_codec='Opus',original_bitrate=124.2,officiality='music_track',
                engine_version='2026.12',verification_json='{"quality":"Opus 124"}' WHERE file_id=@id
            """, ("@id", damagedFile)));
        string ProvenanceOf(long file) => h.Library.Read(c => c.Scalar<string>("""
            SELECT source_id||'|'||original_format||'|'||original_codec||'|'||original_bitrate||'|'||officiality||'|'||engine_version
                ||'|'||verification_json FROM provenance WHERE file_id=@id AND source='download'
            """, ("@id", file)))!;
        var provenance = ProvenanceOf(damagedFile);
        Assert.That(provenance, Does.Contain("Opus 124"));
        h.Settings.Set(DownloadCoordinator.WifiOnlyKey, "on");
        h.Network.IsUnmetered = false;

        var check = h.WebmCheck();
        var batches = Batches(h);
        Assert.That(await batches.RunAsync(check, default), Is.EqualTo(MaintenanceOutcome.Done));
        var job = (await h.Store.GetAllAsync()).Single();
        Assert.That(job.TrackId, Is.EqualTo(damaged.TrackId));
        Assert.That(job.State, Is.EqualTo(DownloadState.WaitingForNetwork));
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.WifiRequired));
        Assert.That(job.Url, Is.EqualTo("https://music.youtube.com/watch?v=damaged"));
        Assert.That(DownloadTexts.SourceLine(job), Does.StartWith("Исправление файла"));
        Assert.That(h.Files.Sha256(damaged.TargetPath!), Is.EqualTo(originalHash));

        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        h.Network.IsUnmetered = true;
        await h.Coordinator.RecheckAsync();
        await h.RunAsync();

        Assert.That((await h.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await h.JobAsync(job.Id)).TrackId, Is.EqualTo(damaged.TrackId));
        Assert.That(h.Engine.Units.Single().WifiOnly, Is.True);
        var repairedPath = PrimaryPath(h, job.TrackId!.Value);
        Assert.That(repairedPath, Is.Not.EqualTo(damaged.TargetPath));
        Assert.That(h.Files.Sha256(repairedPath), Is.EqualTo(healthyHash));
        Assert.That(h.Library.Read(c => c.Scalar<string>($"""
            SELECT a.name||'|'||rl.title FROM track t JOIN recording_artist ra ON ra.recording_id=t.recording_id AND ra.role='primary'
            JOIN artist a ON a.id=ra.artist_id JOIN release rl ON rl.id=t.release_id WHERE t.id={job.TrackId}
            """)), Is.EqualTo("An artist|An album"));
        Assert.That(ProvenanceOf(h.Library.Read(c => c.Scalar<long>(
            $"SELECT file_id FROM track_file WHERE track_id={job.TrackId} AND is_primary=1"))), Is.EqualTo(provenance));
        Assert.That(File.Exists(damaged.TargetPath), Is.False);
        var previous = h.Library.Read(c => h.Safety.Swaps().ReadTrash(c)).Single();
        Assert.That(previous.Damaged, Is.True);
        Assert.That(previous.TrackUndo, Is.Null);
        Assert.That(await h.Safety.Swaps().GetUpgradeTrashBytesAsync(), Is.Zero);
        Assert.That(h.Files.Sha256(healthy.TargetPath!), Is.EqualTo(healthyHash));
        Assert.That(h.Files.Sha256(local.TargetPath!), Is.EqualTo(localHash));
        Assert.That(h.Safety.TrackCount(), Is.EqualTo(3));
        Assert.That(h.Library.Count($"SELECT COUNT(*) FROM track_file WHERE file_id={job.RepairFileId} AND track_id={job.TrackId}"), Is.Zero);
        Assert.That(h.Library.Count($"SELECT COUNT(*) FROM play_event WHERE track_id={job.TrackId}"), Is.EqualTo(1));
        Assert.That(h.Library.Count($"SELECT COUNT(*) FROM feedback WHERE kind='like' AND context_track_id={job.TrackId}"), Is.EqualTo(1));
        Assert.That(h.Library.Count($"SELECT COUNT(*) FROM playlist_item WHERE track_id={job.TrackId} AND pos=4"), Is.EqualTo(1));
        Assert.That(h.Library.Count($"SELECT COUNT(*) FROM queue_entry q JOIN playback_state s ON q.entry_id=s.current_entry_id WHERE q.track_id={job.TrackId} AND s.position_ms=1300"), Is.EqualTo(1));
    }

    [Test]
    public async Task UnavailableSourceKeepsTheOldFileAndOffersSearchOnce()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "unavailable", damaged: true);
        var original = h.Files.Sha256(published.TargetPath!);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        h.Engine.Scripts.Enqueue(Unavailable);
        await h.RunAsync();

        var job = (await h.Store.GetAllAsync()).Single();
        Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.Unavailable));
        Assert.That(DownloadTexts.Status(job), Does.Contain("недоступен").IgnoreCase);
        var action = DownloadActions.For(job).First();
        Assert.That(action, Is.EqualTo(DownloadAction.FindAndDownload));
        Assert.That(DownloadTexts.ActionLabel(action), Is.EqualTo("Найти и скачать"));
        Assert.That(h.Files.Sha256(published.TargetPath!), Is.EqualTo(original));

        await h.Coordinator.RemoveAsync([job.Id]);
        h.BuildRunner();
        Assert.That(await Batches(h).RunAsync(h.WebmCheck(), default), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
        Assert.That(h.Engine.Units, Has.Count.EqualTo(1));

        static async IAsyncEnumerable<EngineEvent> Unavailable(DownloadUnit unit, string folder,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new ItemFailed(EngineError.Unavailable, "unavailable") { SourceId = unit.Owner.SourceId };
        }
    }

    [Test]
    public async Task FailedRepairOffersTheExtractorUpdateAndCanRetryTheSameTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "extractor", damaged: true);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        h.Engine.Scripts.Enqueue(BrokenExtractor);
        await h.RunAsync();

        var failed = (await h.Store.GetAllAsync()).Single();
        Assert.That(failed, Has.Property(nameof(DownloadJob.State)).EqualTo(DownloadState.Failed)
            .And.Property(nameof(DownloadJob.Reason)).EqualTo(DownloadReason.ExtractorBroken));
        Assert.That(DownloadActions.For(failed), Does.Contain(DownloadAction.UpdateExtractor).And.Contain(DownloadAction.Retry));
        Assert.That(DownloadActions.For(failed with { Reason = DownloadReason.Other }), Does.Contain(DownloadAction.Retry));

        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await h.Coordinator.RetryAsync(failed.Id);
        await h.RunAsync();

        var repaired = (await h.Store.GetAllAsync()).Single();
        Assert.That(repaired.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(repaired.TargetRef, Is.EqualTo(failed.TargetRef));
        Assert.That(repaired.TrackId, Is.EqualTo(published.TrackId));

        static async IAsyncEnumerable<EngineEvent> BrokenExtractor(DownloadUnit unit, string folder,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new ItemFailed(EngineError.ExtractorBroken, "js") { SourceId = unit.Owner.SourceId };
        }
    }

    [Test]
    public async Task RepairKeepsTheLyricsTheOldCopysTagsGave_AndTheyStaySearchable()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var damaged = await PublishAsync(h, "damaged", damaged: true);
        var fileId = h.Library.Read(c => c.Scalar<long>("SELECT file_id FROM track_file WHERE track_id=@t", ("@t", damaged.TrackId!.Value)));

        // The lyrics as the tags of the damaged copy gave them; the replacement has no lyrics tag.
        await h.Library.Writer.ExecuteAsync(c =>
        {
            var recording = c.Scalar<long>("SELECT recording_id FROM track WHERE id=@t", ("@t", damaged.TrackId!.Value));
            c.Execute("""
                INSERT INTO lyrics(recording_id, plain, source, fetched_at, outcome, file_id) VALUES (@r, 'Слова старой копии', 'tag', 1, 'plain', @f);
                INSERT OR REPLACE INTO lyrics_probe(file_id, mtime) SELECT id, mtime FROM file WHERE id=@f;
                """, ("@r", recording), ("@f", fileId));
        });

        await Batches(h).RunAsync(h.WebmCheck(), default);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await h.RunAsync();
        Assert.That((await h.Store.GetAllAsync()).Single().State, Is.EqualTo(DownloadState.Imported));

        // The background pass of the lyrics reads the repaired file afterwards.
        var repository = new PocketMusic.Core.Lyrics.LyricsRepository(h.Library.Database);
        using var indexer = new PocketMusic.Core.Lyrics.LyricsIndexer(h.Library.Writer, h.Library.Events,
            new PocketMusic.Core.Lyrics.LyricsTagReader(h.Library.Log.For<PocketMusic.Core.Lyrics.LyricsTagReader>(), new LocalFileSystem()),
            repository, h.Library.Time, h.Library.Log.For<PocketMusic.Core.Lyrics.LyricsIndexer>());
        await indexer.RunAsync();

        var found = await h.Library.Search.QueryAsync("слова старой копии", PocketMusic.Core.Search.SearchChip.All);
        Assert.Multiple(() =>
        {
            Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT plain FROM lyrics")), Is.EqualTo("Слова старой копии"), "the text stays with the recording");
            Assert.That(h.Library.Count($"SELECT count(*) FROM lyrics WHERE file_id={fileId}"), Is.Zero, "no later probe of the new copy takes it away");
            Assert.That(found.Lyrics.Select(hit => hit.Track.Id), Is.EqualTo(new[] { damaged.TrackId!.Value }), "and it is still found by a line");
        });
    }

    [TestCase(typeof(DirectoryNotFoundException))]
    [TestCase(typeof(IOException))]
    [TestCase(typeof(UnauthorizedAccessException))]
    public async Task UnreadableCopyDoesNotBlockLaterFiles(Type error)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = await PublishAsync(h, "first", damaged: true);
        var unreadable = await PublishAsync(h, "unreadable", damaged: true);
        var last = await PublishAsync(h, "last", damaged: true);
        h.Safety.Files.ReadFailure = path => path == unreadable.TargetPath ? (Exception)Activator.CreateInstance(error)! : null;

        var check = h.WebmCheck();
        var batches = Batches(h);
        Assert.That(await batches.RunAsync(check, default), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That((await h.Store.GetAllAsync()).Select(job => job.TrackId), Is.EquivalentTo(new[] { first.TrackId, last.TrackId }));
        Assert.That(await check.NextAsync(null, 50, default), Is.Empty);
    }

    [Test]
    public async Task IntactDownloadRefreshesItsTechnicalFieldsWithoutSchedulingAnotherCopy()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var healthy = await PublishAsync(h, "healthy", damaged: false);
        var hash = h.Files.Sha256(healthy.TargetPath!);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET duration_ms=8000,bitrate=17"));

        Assert.That(await Batches(h).RunAsync(h.WebmCheck(), default), Is.EqualTo(MaintenanceOutcome.Done));

        var details = await new ShellQueries(h.Library.Database).GetTrackDetailsAsync(healthy.TrackId!.Value);
        Assert.That(details!.BitrateKbps, Is.EqualTo(82));
        Assert.That(h.Library.Count("SELECT duration_ms FROM file"), Is.EqualTo(2008));
        Assert.That(h.Files.Sha256(healthy.TargetPath!), Is.EqualTo(hash));
        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RepairInvalidatesMeasurementsAndAnalyzesTheNewBytes(bool missingDigest)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var damaged = await PublishAsync(h, "analyze-repair", damaged: true);
        var path = damaged.TargetPath!;
        var originalHash = h.Files.Sha256(path);
        var source = AudioFiles.Fixture(DownloadContainerTests.CuedWebm);
        var tags = h.Library.Tags.Read(source, h.Library.Tags.Sniff(source));
        var file = h.Library.Count("SELECT id FROM file");
        const string mbid = "f19e6de3-c1ed-4a21-8344-15c7c05065a8";
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file SET sha256=@sha,bitrate=@bitrate,duration_ms=@duration,sample_rate=@rate,channels=@channels WHERE id=@file;
            UPDATE file_analysis SET content_sha=@sha,target_mbid=@mbid,priority=0 WHERE file_id=@file
            """, ("@sha", missingDigest ? null : originalHash), ("@bitrate", tags.Bitrate), ("@duration", tags.DurationMs),
            ("@rate", tags.SampleRate), ("@channels", tags.Channels), ("@file", file), ("@mbid", mbid)));
        var store = new AnalysisStore(h.Library.Writer, h.Library.Time, h.Library.Events);
        var measuredHashes = new List<string>();
        var decoder = new AnalysisWorkTests.Decoder
        {
            Measure = current =>
            {
                measuredHashes.Add(h.Files.Sha256(current));
                return AnalysisWorkTests.Measure();
            },
        };
        var device = new AnalysisWorkTests.Device { CanRead = true, Charging = true };
        var worker = new AnalysisWork(store, decoder, device, device.Power.Calm,
            h.Library.Time, h.Library.Log.For<AnalysisWork>());
        await worker.RunAsync(priority: false, default);
        Assert.That(await store.ProgressAsync(), Is.EqualTo((1L, 1L)));
        Assert.That(measuredHashes, Is.EqualTo(new[] { originalHash }));

        await Batches(h).RunAsync(h.WebmCheck(), default);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await h.RunAsync();

        var repair = (await h.Store.GetAllAsync()).Single();
        Assert.That(repair.State, Is.EqualTo(DownloadState.Imported), $"{repair.Reason}: {repair.ErrorDetail}");
        Assert.That(repair.TrackId, Is.EqualTo(damaged.TrackId));
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT target_recording_mbid FROM download_job")), Is.EqualTo(mbid));
        Assert.That(h.Library.Read(c => c.Scalar<string>(
            "SELECT target_mbid FROM file_analysis WHERE file_id=(SELECT file_id FROM track_file WHERE is_primary=1)")), Is.EqualTo(mbid));
        Assert.That(h.Library.Count("SELECT count(*) FROM file_analysis WHERE state='pending' AND fingerprint IS NULL AND lookup_requested=1 AND priority=1"),
            Is.EqualTo(1));
        device.Charging = false;
        await worker.RunAsync(priority: true, default);
        Assert.That(await store.ProgressAsync(), Is.EqualTo((1L, 1L)));
        Assert.That(measuredHashes, Is.EqualTo(new[] { originalHash, h.Files.Sha256(source) }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RepairCopiesOutsideTheWriterAndChecksTheTargetAgainBeforeReplacing(bool changeTargetRow)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "copy", damaged: true);
        var originalHash = h.Files.Sha256(published.TargetPath!);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var job = (await h.Store.GetAllAsync()).Single();
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(h.StagingOf(job.Id), "repair.webm"));

        var writeCompleted = false;
        h.Safety.Files.CopyHook = () =>
        {
            h.Safety.Files.CopyHook = null;
            h.Library.Writer.ExecuteAsync(c =>
            {
                if (changeTargetRow)
                    c.Execute("UPDATE file SET mtime=mtime+1 WHERE id=@id", ("@id", job.RepairFileId));
            }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            writeCompleted = true;
        };

        var result = await h.RepairPublisher().PublishAsync(job, staged);

        Assert.That(writeCompleted, Is.True);
        Assert.That(result.ErrorCode, Is.EqualTo(changeTargetRow ? PublishCodes.SourceChanged : null));
        Assert.That(h.Files.Sha256(PrimaryPath(h, job.TrackId!.Value)),
            Is.EqualTo(changeTargetRow ? originalHash : h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm))));
        Assert.That(File.Exists(PublishJob.PartPathOf(published.TargetPath!)), Is.False);
    }

    [Test]
    public async Task FolderScanCannotReadReplacedBytesUsingAnOldCatalogueSnapshot()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "repair race", damaged: true);
        var target = published.TargetPath!;
        var folder = Path.GetDirectoryName(target)!;
        var originalHash = h.Files.Sha256(target);
        var original = Metadata();
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var job = (await h.Store.GetAllAsync()).Single();
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(h.StagingOf(job.Id), "repair.webm"));
        // The journal takes a candidate only from a live job: the job is past its check, as the executor hands it over.
        if (job.State == DownloadState.Failed)
            await h.Store.ApplyAsync(job.Id, DownloadTrigger.Retry);
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Verified);
        job = await h.JobAsync(job.Id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Publishing));
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseListing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        var library = h.Library;
        using var scanner = new LibraryScanner(library.Writer, library.Tags, library.Storage, library.Reservations,
            library.Reconciliation, library.AppState, library.Events, library.Progress, library.Thumbnails,
            library.Time, library.Log.For<LibraryScanner>(),
            new BlockingListingFileSystem(folder, listing, releaseListing.Task, timeout), collectionScanGate: library.ScanGate);
        h.Safety.Files.CopyHook = () => copied.TrySetResult();

        var scope = ScanScope.ForFolders([folder]);
        var scan = scanner.ScanAsync(scope);
        Task<PublishResult>? replacement = null;
        try
        {
            await listing.Task.WaitAsync(timeout);
            replacement = h.RepairPublisher().PublishAsync(job, staged);
            await copied.Task.WaitAsync(timeout);
            Assert.That(await Task.WhenAny(replacement, Task.Delay(300)), Is.Not.SameAs(replacement));
            Assert.That(h.Files.Sha256(target), Is.EqualTo(originalHash));
        }
        finally
        {
            releaseListing.TrySetResult();
            await scan.WaitAsync(timeout);
            if (replacement is not null)
                await replacement.WaitAsync(timeout);
        }

        Assert.That((await replacement!).Outcome, Is.EqualTo(PublishOutcome.Published));
        Assert.That(h.Files.Sha256(PrimaryPath(h, job.TrackId!.Value)),
            Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm))));
        await scanner.ScanAsync(scope);
        Assert.That(Metadata(), Is.EqualTo(original));

        (long, long, string, string, string, string?, long?) Metadata() => h.Library.Read(c => c.Query("""
            SELECT t.id, r.id, rec.title, a.name, r.title, r.date, t.track_no
            FROM track t JOIN recording rec ON rec.id=t.recording_id
            JOIN recording_artist ra ON ra.recording_id=rec.id JOIN artist a ON a.id=ra.artist_id
            JOIN release r ON r.id=t.release_id WHERE t.id=@track
            """, r => (r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetStringOrNull(5), r.GetInt64OrNull(6)), ("@track", published.TrackId)).Single());
    }

    [Test]
    public async Task ScanningAndRepairingTwentyFourWebmDownloadsKeepsTheirAlbumCoverAndNumbers()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var library = h.Library;
        var published = new List<PublishResult>();
        foreach (var number in Enumerable.Range(1, 24))
            published.Add(await PublishAsync(h, "track" + number, damaged: true, number: number));

        var album = library.Count("SELECT id FROM release");
        var folder = Path.GetDirectoryName(published[0].TargetPath)!;
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES(99,'cover','folder',@path,'image/png');
            UPDATE release SET artwork_id=99,download_source_key='YouTubeMusic:MPREb_fixture' WHERE id=@album;
            INSERT INTO cover_origin(release_id,artwork_id,provider,ref,sha256,app_managed)
                VALUES(@album,99,'download-release','YouTubeMusic:MPREb_fixture','cover',1);
            """, ("@path", Path.Combine(folder, "cover.png")), ("@album", album)));
        Assert.That(await Batches(h).RunAsync(h.WebmCheck(), default), Is.EqualTo(MaintenanceOutcome.Done));
        var jobs = (await h.Store.GetAllAsync()).ToArray();
        Assert.That(jobs, Has.Length.EqualTo(24));
        new Random(24).Shuffle(jobs);
        var replacement = h.RepairPublisher();
        var scope = ScanScope.ForFolders([folder]);
        var scans = Task.Run(async () =>
        {
            for (int pass = 0; pass < 4; pass++) await library.Scanner.ScanAsync(scope);
        });
        var repairs = Task.Run(async () =>
        {
            foreach (var job in jobs)
            {
                var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(h.StagingOf(job.Id), "repair.webm"));
                Assert.That((await replacement.PublishAsync(job, staged)).IsSuccess, Is.True);
            }
        });
        await Task.WhenAll(scans, repairs);

        // Each repair is a logical replacement: the new copy has its own name in the album folder, the damaged one is in the trash.
        Assert.That(library.Count("SELECT count(*) FROM file_swap WHERE kind='repair' AND state='done'"), Is.EqualTo(24));
        var repaired = published.Select(item => PrimaryPath(h, item.TrackId!.Value)).ToArray();
        Assert.That(repaired.Select(Path.GetDirectoryName), Is.All.EqualTo(folder));
        Assert.That(published.Select(item => File.Exists(item.TargetPath)), Is.All.False);
        // A provider can report a changed mtime when it refreshes the replaced documents, forcing a tag reread.
        foreach (var path in repaired)
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        await library.Scanner.ScanAsync(scope);
        var actual = library.Read(c => c.Query("""
            SELECT t.id,t.track_no,t.release_id,a.name,r.artwork_id FROM track t
            JOIN release r ON r.id=t.release_id JOIN artist a ON a.id=r.album_artist_id ORDER BY t.track_no
            """, r => (r.GetInt64(0), r.GetInt32(1), r.GetInt64(2), r.GetString(3), r.GetInt64(4))));
        Assert.That(actual, Is.EqualTo(published.Select((item, index) => (item.TrackId!.Value, index + 1, album, "An artist", 99L))));
        Assert.That(library.Count("SELECT count(*) FROM release"), Is.EqualTo(1));
        Assert.That(library.Read(c => c.Scalar<string>("SELECT provider FROM cover_origin WHERE release_id=@release", ("@release", album))),
            Is.EqualTo("download-release"));
        Assert.That(library.Read(c => c.Scalar<string>("SELECT download_source_key FROM release WHERE id=@release", ("@release", album))),
            Is.EqualTo("YouTubeMusic:MPREb_fixture"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task IdentificationPromotesTheDownloadedAlbumWithoutMovingUnmatchedTracks(bool guestAlreadyDownloaded)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var library = h.Library;
        var matched = await PublishAsync(h, "matched", damaged: true, number: 1);
        var guest = guestAlreadyDownloaded ? await PublishAsync(h, "guest", damaged: true, number: 2) : null;
        var album = library.Count("SELECT id FROM release");
        var path = matched.TargetPath!;
        var edit = new PocketMusic.Core.Metadata.Enrichment.TagEdit
        {
            Title = "Matched", Album = "An album (remastered)", AlbumArtist = "An artist",
            ReleaseMbid = "aaaaaaaa-0000-4000-8000-000000000001", Date = "1983-05-21",
        };
        var sniff = library.Tags.Sniff(path);
        var facts = new PocketMusic.Core.Library.Indexing.FileFacts(path, new FileInfo(path).Length,
            new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff);
        var request = new PocketMusic.Core.Library.Indexing.IndexRequest(facts, edit.ApplyTo(library.Tags.Read(path, sniff)),
            null, PocketMusic.Core.Library.Indexing.Provenance.LocalScan);
        await library.Writer.ExecuteAsync(c => PocketMusic.Core.Metadata.Enrichment.EnrichmentStore.Reindex(c, request,
            c.Scalar<long>("SELECT id FROM file WHERE path=@path", ("@path", path)), library.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        guest ??= await PublishAsync(h, "guest", damaged: true, number: 2);
        var later = await PublishAsync(h, "later", damaged: true, number: 3);

        Assert.That(library.Read(c => c.Query("SELECT id,release_id,track_no FROM track ORDER BY track_no",
            row => (row.GetInt64(0), row.GetInt64(1), row.GetInt32(2)))), Is.EqualTo(new[]
        {
            (matched.TrackId!.Value, album, 1), (guest.TrackId!.Value, album, 2), (later.TrackId!.Value, album, 3),
        }));
        Assert.That(library.Read(c => c.Query("SELECT title,mbid,date FROM release",
            row => (row.GetString(0), row.GetString(1), row.GetString(2)))),
            Is.EqualTo(new[] { (guestAlreadyDownloaded ? "An album" : edit.Album, edit.ReleaseMbid, edit.Date) }));
    }

    [Test]
    public async Task ScanningAKnownWebmDownloadPicksUpANewFolderCover()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var library = h.Library;
        var published = await PublishAsync(h, "track", damaged: false, number: 7);
        var album = library.Count("SELECT id FROM release");
        var folder = Path.GetDirectoryName(published.TargetPath)!;
        var cover = AudioFiles.Copy("cover-red.jpg", Path.Combine(folder, "cover.jpg"));
        File.SetLastWriteTimeUtc(published.TargetPath!, DateTime.UtcNow.AddMinutes(1));

        await library.Scanner.ScanAsync(ScanScope.ForFolders([folder]));

        var indexed = library.Read(c => c.Query("""
            SELECT t.id,t.track_no,t.release_id,a.source_path FROM track t
            JOIN release r ON r.id=t.release_id JOIN artwork a ON a.id=r.artwork_id
            JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id AND f.folder_artwork_id=a.id
            """, r => (r.GetInt64(0), r.GetInt32(1), r.GetInt64(2), r.GetString(3)))).Single();
        Assert.That(indexed, Is.EqualTo((published.TrackId!.Value, 7, album, cover)));
    }

    private sealed class BlockingListingFileSystem(string target, TaskCompletionSource listing, Task release, TimeSpan timeout)
        : LocalFileSystem
    {
        public override IReadOnlyList<StorageEntry> List(string folder)
        {
            if (folder == target)
            {
                listing.TrySetResult();
                release.WaitAsync(timeout).GetAwaiter().GetResult();
            }
            return base.List(folder);
        }
    }

    [Test]
    public async Task InterruptedCheckResumesAtLastCompletedFileWithoutQueuingItAgain()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await PublishAsync(h, "one", damaged: true);
        await PublishAsync(h, "two", damaged: true);
        using var stop = new CancellationTokenSource();
        var check = h.WebmCheck();
        var batches = Batches(h);
        var items = await check.NextAsync(null, 50, default);
        Assert.That(await batches.RunAsync(new StopBeforeSecond(check, stop), stop.Token), Is.EqualTo(MaintenanceOutcome.Stopped));
        Assert.That(batches.CursorOf(check.Name), Is.EqualTo(items[0]));
        Assert.That(await h.Store.GetAllAsync(), Has.Count.EqualTo(1));

        h.BuildRunner();
        Assert.That(await Batches(h).RunAsync(h.WebmCheck(), default), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That((await h.Store.GetAllAsync()).Select(j => j.RepairFileId), Is.EquivalentTo(items.Select(i => (long?)i)));
    }

    [TestCase("file-swap-reserved")]
    [TestCase("file-swap-pending")]
    [TestCase("file-swap-switched")]
    [TestCase("file-swap-retire-deleted")]
    public async Task InterruptedRepairRecoversThroughTheLogicalJournal(string step)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "interrupted", damaged: true);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var job = (await h.Store.GetAllAsync()).Single();
        var folder = h.StagingOf(job.Id);
        Directory.CreateDirectory(folder);
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(folder, "repair.webm"));
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Verified);

        Assert.ThrowsAsync<SimulatedCrash>(async () =>
            await h.RepairPublisher(new ThrowingCrashPoint(step)).PublishAsync(await h.JobAsync(job.Id), staged));

        var reconciler = new Reconciler(h.Safety.Journal, h.Safety.Publisher, h.Safety.Files, h.Library.Storage,
            h.Library.Log.For<Reconciler>(), downloadRepairs: h.RepairPublisher(), swaps: h.Safety.Swaps());
        await reconciler.ReconcileAsync(default);

        Assert.That((await h.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await h.JobAsync(job.Id)).TrackId, Is.EqualTo(published.TrackId));
        Assert.That(h.Files.Sha256(PrimaryPath(h, published.TrackId!.Value)),
            Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm))));
        Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        Assert.That(h.Engine.Units, Is.Empty, "the verified staged copy suffices");
    }

    [TestCase(true, "?")]
    [TestCase(true, "99999999999")]
    [TestCase(false, "?")]
    [TestCase(false, "99999999999")]
    public async Task ADamagedReplacementRowStopsOnlyItsOwnDownload(bool start, string damage)
    {
        await using var h = await DownloadHarness.CreateAsync();
        await PublishAsync(h, "damaged", damaged: true, number: 1);
        await PublishAsync(h, "whole", damaged: true, number: 2);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var ids = (await h.Store.GetAllAsync()).Select(j => j.Id).Order().ToList();
        Assert.That(ids, Has.Count.EqualTo(2));
        foreach (var id in ids)
        {
            var folder = h.StagingOf(id);
            Directory.CreateDirectory(folder);
            var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(folder, "repair.webm"));
            await h.Store.ApplyAsync(id, DownloadTrigger.Start);
            await h.Store.ApplyAsync(id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
            await h.Store.ApplyAsync(id, DownloadTrigger.Verified);
            Assert.ThrowsAsync<SimulatedCrash>(async () =>
                await h.RepairPublisher(new ThrowingCrashPoint("file-swap-pending")).PublishAsync(await h.JobAsync(id), staged));
        }
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file_swap SET candidate_cutoff_hz=16000, candidate_transcode_confidence=@bad WHERE download_job_id=@id", ("@bad", damage), ("@id", ids[0])));

        if (start)
        {
            var reconciler = new Reconciler(h.Safety.Journal, h.Safety.Publisher, h.Safety.Files, h.Library.Storage,
                h.Library.Log.For<Reconciler>(), downloadRepairs: h.RepairPublisher(), swaps: h.Safety.Swaps());
            await reconciler.ReconcileAsync(default);
        }
        else
        {
            h.BuildRunner();
            await h.Runner.RecoverIfIdleAsync(await h.Store.GetAllAsync(), DownloadTrigger.Recover);
        }

        Assert.That((await h.JobAsync(ids[0])).State, Is.EqualTo(DownloadState.Publishing), "its row and its files wait");
        Assert.That((await h.JobAsync(ids[1])).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task ARepairCancelledWhileWaitingForAccessIsNotSwitchedLaterAndItsCandidateIsRemoved()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "cancelled", damaged: true);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var job = (await h.Store.GetAllAsync()).Single();
        var folder = h.StagingOf(job.Id);
        Directory.CreateDirectory(folder);
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(folder, "repair.webm"));
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Verified);

        // The candidate is published into the collection, then access is lost before the switch.
        Assert.ThrowsAsync<SimulatedCrash>(async () =>
            await h.RepairPublisher(new ThrowingCrashPoint("file-swap-pending")).PublishAsync(await h.JobAsync(job.Id), staged));
        var candidate = h.Library.Read(c => c.Scalar<string>("SELECT target_path FROM file_swap"))!;
        Assert.That(File.Exists(candidate), Is.True);
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.WaitForUser, DownloadReason.FileAccessRequired);
        Assert.That((await h.Store.ApplyAsync(job.Id, DownloadTrigger.Cancel))!.Accepted, Is.True);
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT state FROM file_swap")), Is.EqualTo("cancelled"),
            "the cancellation is journalled with the job");

        var reconciler = new Reconciler(h.Safety.Journal, h.Safety.Publisher, h.Safety.Files, h.Library.Storage,
            h.Library.Log.For<Reconciler>(), downloadRepairs: h.RepairPublisher(), swaps: h.Safety.Swaps());
        await reconciler.ReconcileAsync(default);

        Assert.That(PrimaryPath(h, published.TrackId!.Value), Is.EqualTo(published.TargetPath));
        Assert.That(File.Exists(candidate), Is.False);
        Assert.That(File.Exists(staged), Is.False);
        Assert.That((await h.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Cancelled));
        Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
    }

    [TestCase("replace-ready")]
    [TestCase("replace-deleted")]
    [TestCase("replace-renamed")]
    public async Task ARepairAnEarlierVersionLeftHalfDoneInPlaceIsFinished(string step)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "in-place", damaged: true);
        var damagedHash = h.Files.Sha256(published.TargetPath!);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var job = (await h.Store.GetAllAsync()).Single();
        var folder = h.StagingOf(job.Id);
        Directory.CreateDirectory(folder);
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(folder, "repair.webm"));
        var repairedHash = h.Files.Sha256(staged);
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await h.Store.ApplyAsync(job.Id, DownloadTrigger.Verified);

        // As the earlier version left it: its same-path replacement of the damaged copy ended at this step.
        var part = PublishJob.PartPathOf(published.TargetPath!);
        File.Copy(staged, part);
        EarlierReplacement.Write(h.Safety.Directories.NoBackupDirectory, step == "replace-renamed" ? EarlierReplacement.Removed : EarlierReplacement.Ready,
            part, published.TargetPath!, repairedHash, damagedHash);
        if (step != "replace-ready")
        {
            File.Delete(published.TargetPath!);
        }

        if (step == "replace-renamed")
        {
            File.Move(part, published.TargetPath!);
        }

        var recovery = new ReplacementJournal(h.Safety.Directories.NoBackupDirectory, new NoCrashPoint());
        h.Safety.Files.Replacements = recovery;
        await new Reconciler(h.Safety.Journal, h.Safety.Publisher, h.Safety.Files, h.Library.Storage, h.Library.Log.For<Reconciler>(),
            replacements: recovery, downloadRepairs: h.RepairPublisher(), swaps: h.Safety.Swaps()).ReconcileAsync(default);

        Assert.That((await h.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await h.JobAsync(job.Id)).TrackId, Is.EqualTo(published.TrackId));
        Assert.That(h.Files.Sha256(PrimaryPath(h, published.TrackId!.Value)), Is.EqualTo(repairedHash));
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT sha256 FROM file f JOIN track_file tf ON tf.file_id=f.id AND tf.is_primary=1")),
            Is.EqualTo(repairedHash));
        Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        Assert.That(h.Engine.Units, Is.Empty, "the verified staged copy suffices");
        // Bytes the earlier version already installed are finished in place, without the logical journal.
        if (step != "replace-ready")
            Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.Zero);
    }

    [Test]
    public async Task RepairQueuedBeforeTheJournalMigrationKeepsItsSourceAndCompletes()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "legacy-queued", damaged: true);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            DROP VIEW v_file_swap_scan_exclusion;
            DROP VIEW v_shareable_file;
            DROP TABLE file_swap;
            DROP TABLE lyrics_offset;
            DROP TRIGGER copy_measurement_stale;
            ALTER TABLE file_analysis DROP COLUMN effective_bitrate_kbps;
            ALTER TABLE file_analysis DROP COLUMN nominal_codec;
            ALTER TABLE file_analysis DROP COLUMN nominal_bitrate_kbps;
            ALTER TABLE file_analysis DROP COLUMN bitrate_mode;
            ALTER TABLE file_analysis DROP COLUMN transcode_cutoff_hz;
            ALTER TABLE file_analysis DROP COLUMN transcode_confidence;
            ALTER TABLE file_analysis DROP COLUMN transcode_reference_cutoff_hz;
            ALTER TABLE file_analysis DROP COLUMN local_replacement;
            DELETE FROM schema_migration WHERE name IN ('file_swap','copy_verification');
            PRAGMA user_version=25;
            """));
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var queued = (await h.Store.GetAllAsync()).Single();
        Assert.That(queued.State, Is.EqualTo(DownloadState.Queued));

        await h.Library.Writer.MigrateAsync(new MigrationRunner());

        // Later migrations, which this library already has, added these columns to the table that was dropped above.
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            ALTER TABLE file_swap ADD COLUMN copy_decision TEXT;
            ALTER TABLE file_swap ADD COLUMN copy_reason TEXT;
            ALTER TABLE file_swap ADD COLUMN copy_evidence TEXT;
            ALTER TABLE file_swap ADD COLUMN unattended INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE file_swap ADD COLUMN displaced INTEGER NOT NULL DEFAULT 0;
            """));
        h.BuildRunner();
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await h.RunAsync();

        var completed = await h.JobAsync(queued.Id);
        Assert.That(completed.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(completed.TrackId, Is.EqualTo(published.TrackId));
        Assert.That(h.Engine.Units.Single().Owner.SourceId, Is.EqualTo(queued.SourceId));
        Assert.That(YtDlpProtocol.Arguments(h.Engine.Units.Single(), h.Safety.Directories.StagingDirectory),
            Does.Contain("bestaudio[acodec=opus][ext=webm][format_id!*=-drc]"));
        var recorded = queued.RepairTarget!.Value with { Format = "250-drc" };
        var alternateProfile = h.Engine.Units.Single() with
        {
            Owner = queued with { RepairCodec = "vorbis", FormatId = null, TargetRef = recorded.ToString() },
        };
        Assert.That(YtDlpProtocol.Arguments(alternateProfile, h.Safety.Directories.StagingDirectory),
            Does.Contain("250[acodec=vorbis][ext=webm][format_id!*=-drc]"),
            "the recorded profile survives a cleared format ID, without a fallback; a -drc copy is repaired from the regular stream");
        Assert.That(h.Library.Count($"SELECT count(*) FROM file_swap WHERE download_job_id={queued.Id} AND kind='repair' AND state='done'"),
            Is.EqualTo(1));
        Assert.That(File.Exists(published.TargetPath), Is.False);
    }

    [TestCase(4000, false, true)]
    [TestCase(4001, false, false)]
    [TestCase(2000, true, false)]
    public async Task RepairRequiresACompleteDecodeWithinTwoSecondsOfTheSource(long duration, bool fail, bool accepted)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "duration", damaged: true);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var job = (await h.Store.GetAllAsync()).Single() with { ExpectedDurationMs = 2000 };
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(h.StagingOf(job.Id), "repair.webm"));
        h.RepairDecoder = new RepairDecode(duration, fail);
        var result = await h.RepairPublisher().PublishAsync(job, staged);
        Assert.That(result.IsSuccess, Is.EqualTo(accepted));
        Assert.That(PrimaryPath(h, job.TrackId!.Value) == published.TargetPath, Is.EqualTo(!accepted));
        Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.EqualTo(accepted ? 1 : 0));
    }

    [TestCase("251", "251", true)]
    [TestCase("251", "250", false)]
    [TestCase("251", null, false)]
    [TestCase("251-drc", "251", true)]
    [TestCase("251-drc", "251-drc", false)]
    public async Task RepairAcceptsOnlyTheOriginalSourceFormat(string recorded, string? downloaded, bool accepted)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "profile", damaged: true);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var queued = (await h.Store.GetAllAsync()).Single();
        // A copy an earlier version took from 251-drc is repaired from the regular 251: selection and check agree.
        var target = queued.RepairTarget!.Value with { Format = recorded };
        var job = queued with { TargetRef = target.ToString(), FormatId = downloaded, ExpectedDurationMs = 4000 };
        Assert.That(YtDlpProtocol.Arguments(new DownloadUnit(job, [job]), h.Safety.Directories.StagingDirectory),
            Does.Contain("251[acodec=opus][ext=webm][format_id!*=-drc]"));
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(h.StagingOf(job.Id), "repair.webm"));
        h.RepairDecoder = new RepairDecode(4000, fail: false);

        var result = await h.RepairPublisher().PublishAsync(job, staged);

        Assert.That(result.IsSuccess, Is.EqualTo(accepted));
        Assert.That(PrimaryPath(h, job.TrackId!.Value) == published.TargetPath, Is.EqualTo(!accepted));
    }

    [Test]
    public async Task RepairWithoutAKnownSourceDurationIsNotSwitched()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "no-duration", damaged: true);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var job = (await h.Store.GetAllAsync()).Single() with { ExpectedDurationMs = null };
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET duration_ms=NULL"));
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(h.StagingOf(job.Id), "repair.webm"));
        h.RepairDecoder = new RepairDecode(4000, fail: false);

        var result = await h.RepairPublisher().PublishAsync(job, staged);

        Assert.That(result.ErrorCode, Is.EqualTo(PublishCodes.Unsupported));
        Assert.That(PrimaryPath(h, job.TrackId!.Value), Is.EqualTo(published.TargetPath));
        Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.Zero);
    }

    [Test]
    public async Task ARepairTheAppDiedOnKeepsItsCopyAndIsDecodedOnlyOnRetry()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var published = await PublishAsync(h, "held", damaged: true);
        await Batches(h).RunAsync(h.WebmCheck(), default);
        var queued = (await h.Store.GetAllAsync()).Single();
        var job = queued with { ExpectedDurationMs = 4000 };
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(h.StagingOf(job.Id), "repair.webm"));
        // The previous process died while it decoded the staged copy.
        var marks = Path.Combine(h.Library.Root, "decode-guard");
        Directory.CreateDirectory(marks);
        File.WriteAllText(Path.Combine(marks, "active-dead.txt"), "analysis\n" + staged + "\n");
        var guard = DownloadCheckInterruptedTests.Guard(marks);
        var decoder = new GuardedRepairDecode(guard);
        h.RepairDecoder = decoder;

        var result = await h.RepairPublisher().PublishAsync(job, staged);
        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorCode, Is.EqualTo(PublishCodes.Interrupted));
            Assert.That(decoder.Calls, Is.Zero);
            Assert.That(File.Exists(staged), Is.True);
            Assert.That(PrimaryPath(h, job.TrackId!.Value), Is.EqualTo(published.TargetPath));
            Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.Zero);
        });

        // At the next start the candidate is still publishing: it ends «Проверка прервалась» and keeps the copy.
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE download_job SET state='publishing',staged_file=@staged,expected_duration_ms=4000 WHERE id=@id",
            ("@staged", staged), ("@id", job.Id)));
        await h.RepairPublisher().ReconcileAsync(default);
        var held = await h.JobAsync(job.Id);
        Assert.Multiple(() =>
        {
            Assert.That(held.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(held.Reason, Is.EqualTo(DownloadReason.CheckInterrupted));
            Assert.That(held.StagedFile, Is.EqualTo(staged));
            Assert.That(File.Exists(staged), Is.True);
            Assert.That(decoder.Calls, Is.Zero);
        });

        // «Повторить» releases the copy, and the repair finishes from the kept file.
        h.Verifier.Probe = _ => new MediaProbe(true, 4000);
        h.BuildRunner(decodes: guard);
        await h.Coordinator.RetryAsync(job.Id);
        Assert.That(guard.IsHeld(staged), Is.False);
        await h.RunAsync();
        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(decoder.Calls, Is.EqualTo(1));
            Assert.That(h.Engine.Units, Is.Empty, "the kept copy is not downloaded again");
        });
    }

    private sealed class GuardedRepairDecode(DecodeGuard guard) : IAudioAnalyzer
    {
        internal int Calls;

        public AudioMeasurements Analyze(string path, CancellationToken token)
        {
            // As the Android decoder does: the file is marked, or refused when it is held.
            using var mark = guard.Enter("analysis", path);
            Calls++;
            return new(null, 0, null, null, 4000, []);
        }
    }

    private sealed class RepairDecode(long duration, bool fail) : IAudioAnalyzer
    {
        public AudioMeasurements Analyze(string path, CancellationToken token) => fail
            ? throw new InvalidDataException("Malformed audio frames")
            : new(null, 0, null, null, duration, []);
    }

    private static string PrimaryPath(DownloadHarness h, long track) => h.Library.Read(c => c.Scalar<string>(
        "SELECT path FROM v_track_playable_file WHERE track_id=@track", ("@track", track)))!;

    private static async Task<PublishResult> PublishAsync(DownloadHarness h, string id, bool damaged, bool download = true, int number = 6)
    {
        var path = Path.Combine(h.Safety.Directories.StagingDirectory, id + ".webm");
        AudioFiles.Copy(DownloadContainerTests.CuedWebm, path);
        if (damaged)
        {
            var bytes = File.ReadAllBytes(path);
            // Vary the trailing data so distinct tracks do not share the same content hash.
            File.WriteAllBytes(path, [.. bytes, 0, .. System.Text.Encoding.UTF8.GetBytes(id)]);
        }
        var result = await h.Safety.Publisher.PublishAsync(new PublishRequest(download ? PublishKind.Download : PublishKind.Share,
            path, Staging: true, ProvenanceSourceId: download ? "YouTubeMusic:" + id : null,
            Hints: new TagHints(id, "An artist", "An album", TrackNumber: number, Year: 1983, AlbumArtist: "An artist")));
        Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
        return result;
    }

    private static MaintenanceBatches Batches(DownloadHarness h) => new(h.Settings, new FakeThermal(), h.Library.Log.For<MaintenanceBatches>());

    private static Task SeedTrackStateAsync(DownloadHarness h, long track) => h.Library.Writer.ExecuteAsync(c => c.Execute("""
        INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,initiated_by,route,last_checkpoint_at_utc)
            SELECT id,recording_id,'session',0,0,'tracks','user','speaker',0 FROM track WHERE id=@track;
        INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface,context_track_id)
            SELECT 'recording',recording_id,'like',0,'tracks',id FROM track WHERE id=@track;
        INSERT INTO playlist(id,name) VALUES(99,'Playlist');
        INSERT INTO playlist_item(playlist_id,pos,track_id) VALUES(99,4,@track);
        INSERT INTO queue_entry(entry_id,seq,track_id,part,source_index) VALUES(15,0,@track,'source',0);
        INSERT INTO playback_state(id,current_entry_id,position_ms,shuffle,shuffle_seed,repeat_mode,updated_at)
            VALUES(1,15,1300,0,0,0,0);
        """, ("@track", track)));

    private sealed class StopBeforeSecond(DownloadedWebmCheck check, CancellationTokenSource stop) : IMaintenanceWork
    {
        private int _processed;

        public string Name => check.Name;

        public Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken) =>
            check.NextAsync(after, count, cancellationToken);

        public Task ProcessAsync(long item, CancellationToken cancellationToken)
        {
            if (_processed++ == 1) stop.Cancel();
            return check.ProcessAsync(item, cancellationToken);
        }
    }
}
