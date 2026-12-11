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
        Assert.That(h.Files.Sha256(damaged.TargetPath!), Is.EqualTo(healthyHash));
        Assert.That(h.Files.Sha256(healthy.TargetPath!), Is.EqualTo(healthyHash));
        Assert.That(h.Files.Sha256(local.TargetPath!), Is.EqualTo(localHash));
        Assert.That(h.Safety.TrackCount(), Is.EqualTo(3));
        Assert.That(h.Library.Count($"SELECT COUNT(*) FROM track_file WHERE file_id={job.RepairFileId} AND track_id={job.TrackId}"), Is.EqualTo(1));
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
        var generation = h.Library.Count("SELECT generation FROM file_analysis");
        var device = new AnalysisWorkTests.Device { CanRead = true, Charging = true };
        var worker = new AnalysisWork(store, decoder, device, new(new MemorySettings()),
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
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT target_mbid FROM file_analysis")), Is.EqualTo(mbid));
        Assert.That(h.Library.Count("SELECT generation FROM file_analysis"), Is.EqualTo(generation + 1));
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
        Assert.That(h.Files.Sha256(published.TargetPath!), Is.EqualTo(changeTargetRow ? originalHash : h.Files.Sha256(staged)));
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
        Assert.That(h.Files.Sha256(target), Is.EqualTo(h.Files.Sha256(staged)));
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
            UPDATE release SET artwork_id=99 WHERE id=@album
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

        // A provider can report a changed mtime when it refreshes the replaced documents, forcing a tag reread.
        foreach (var item in published)
            File.SetLastWriteTimeUtc(item.TargetPath!, DateTime.UtcNow.AddMinutes(1));
        await library.Scanner.ScanAsync(scope);
        var actual = library.Read(c => c.Query("""
            SELECT t.id,t.track_no,t.release_id,a.name,r.artwork_id FROM track t
            JOIN release r ON r.id=t.release_id JOIN artist a ON a.id=r.album_artist_id ORDER BY t.track_no
            """, r => (r.GetInt64(0), r.GetInt32(1), r.GetInt64(2), r.GetString(3), r.GetInt64(4))));
        Assert.That(actual, Is.EqualTo(published.Select((item, index) => (item.TrackId!.Value, index + 1, album, "An artist", 99L))));
        Assert.That(library.Count("SELECT count(*) FROM release"), Is.EqualTo(1));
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

    [TestCase("replace-ready")]
    [TestCase("replace-deleted")]
    [TestCase("replace-renamed")]
    public async Task InterruptedReplacementRecoversThroughTheCollectionJournal(string step)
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

        h.Safety.Files.Replacements = new ReplacementJournal(h.Safety.Directories.NoBackupDirectory, new ThrowingCrashPoint(step));
        Assert.ThrowsAsync<SimulatedCrash>(async () => await h.RepairPublisher().PublishAsync(await h.JobAsync(job.Id), staged));

        var recovery = new ReplacementJournal(h.Safety.Directories.NoBackupDirectory, new NoCrashPoint());
        h.Safety.Files.Replacements = recovery;
        var reconciler = new Reconciler(h.Safety.Journal, h.Safety.Publisher, h.Safety.Files, h.Library.Storage,
            h.Library.Log.For<Reconciler>(), replacements: recovery, downloadRepairs: h.RepairPublisher());
        await reconciler.ReconcileAsync(default);
        Assert.That(File.Exists(published.TargetPath), Is.True);

        if (step == "replace-ready")
        {
            Assert.That((await h.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Publishing));
            await h.Runner.RecoverAsync(await h.JobAsync(job.Id), DownloadTrigger.Recover);
            await h.RunAsync();
        }

        Assert.That((await h.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await h.JobAsync(job.Id)).TrackId, Is.EqualTo(published.TrackId));
        Assert.That(h.Files.Sha256(published.TargetPath!), Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm))));
        Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        Assert.That(h.Engine.Units, Is.Empty, "the verified staged copy suffices");
    }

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
