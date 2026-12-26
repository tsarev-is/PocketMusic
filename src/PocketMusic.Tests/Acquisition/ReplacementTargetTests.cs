using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Downloads;
using PocketMusic.Shell;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Sources;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The «replacement candidate» target of a download: the file stays in staging and goes to
/// the logical replacement journal, a stale target stops the job before any request, and a restart continues from the confirmed step.
/// </summary>
public sealed class ReplacementTargetTests
{
    // 1.1: the migration of a database of release 0.3.0, and of a repair an earlier build queued with its target in target_ref.

    [Test]
    public async Task JobsOfRelease030BecomeNewTrackTargets_AndQueuedRepairsKeepTheirTarget()
    {
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-target-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var embedded = MigrationRunner.LoadEmbedded();
            using (var connection = Open(path))
            {
                // Release 0.3.0: scripts 1 to 19, user_version 19, no record of the scripts.
                await new MigrationRunner(embedded.Where(m => m.Version <= 19)).ApplyAsync(connection, CancellationToken.None);
                connection.Execute($"DROP TABLE {MigrationRunner.RecordTable}");
                connection.Execute("""
                    INSERT INTO download_job(id,kind,target_ref,source,source_id,title,state,created_at,updated_at)
                    VALUES(12,'track','YouTubeMusic:v1','YouTubeMusic','v1','Кукушка','queued',100,100);
                    """);
                // A repair queued by the build before this script, with the format of the damaged copy in its reference.
                await new MigrationRunner(embedded.Where(m => m.Version <= 29)).ApplyAsync(connection, CancellationToken.None);
                connection.Execute($"""
                    INSERT INTO download_job(id,kind,target_ref,source,source_id,title,state,created_at,updated_at,track_id)
                    VALUES(13,'track','pocketmusic-repair:9:{new string('a', 64)}:251','YouTubeMusic','v2','Repair','queued',100,100,5);
                    """);
            }

            using (var connection = Open(path))
            {
                var runner = new MigrationRunner();
                Assert.That(runner.GetPending(connection).Select(m => (m.Version, m.Name)), Is.EqualTo(new[]
                {
                    (30, "download_target"), (31, "download_artwork"), (32, "recheck_youtube_album_artwork"), (33, "repair_collection_path_case"),
                    (34, "telegram_source"), (35, "library_health"), (36, "library_health_replace"), (37, "artist_follow"),
                    (38, "recommendations"), (39, "quality_upgrades"), (40, "remove_telegram"), (41, "m3_leftovers"), (42, "generated_playlists"), (43, "wishlist_recheck"), (44, "home_surfaces"),
                    (45, "listening_recaps"), (46, "smart_playlists"), (47, "audio_embeddings"), (48, "internet_radio"), (49, "smooth_transitions"), (50, "discovery_by_sound"), (51, "recommendations_v2"), (52, "podcasts"), (53, "network_tracks"), (54, "network_search"), (55, "joint_credits"), (56, "album_quality_check"),
                    (57, "network_loudness"), (58, "mix_family"), (59, "quality_offers"), (60, "quality_replacement"), (61, "copy_edition"), (62, "tidy_names"), (63, "album_changes"), (64, "mix_replaced"), (65, "artist_joins"), (66, "lyrics_of_every_file"), (67, "podcast_videos"), (68, "device_sync"), (69, "device_link"), (70, "sync_marks"), (71, "shared_player_settings"), (72, "sync_repairs"), (73, "sure_copies"),
                }));
                await runner.ApplyAsync(connection, CancellationToken.None);

                Assert.Multiple(() =>
                {
                    Assert.That(connection.Query("""
                        SELECT target_kind, target_track_id, expected_file_id, expected_sha256, swap_kind FROM download_job ORDER BY id
                        """, r => (r.GetString(0), r.GetInt64OrNull(1), r.GetInt64OrNull(2), r.GetStringOrNull(3), r.GetStringOrNull(4))),
                        Is.EqualTo(new[]
                        {
                            ("new_track", (long?)null, (long?)null, (string?)null, (string?)null),
                            ("replacement", 5L, 9L, new string('a', 64), "repair"),
                        }));
                    Assert.That(TableClasses.Classify("download_job"), Is.EqualTo(TableClass.Excluded),
                        "the targets are work state of this phone and stay out of backups");
                    Assert.That(TableClasses.FindUnclassified(connection), Is.Empty);
                    Assert.That(() => connection.Execute("UPDATE download_job SET target_kind='album' WHERE id=12"), Throws.InstanceOf<SqliteException>());
                });
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Test]
    public async Task AnOrdinaryJobStillAddsANewTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.Replacement, Is.Null);
            Assert.That(h.Library.Read(c => c.Scalar<string>($"SELECT target_kind FROM download_job WHERE id={id}")), Is.EqualTo("new_track"));
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
            Assert.That(DownloadTexts.RowTitle(job), Is.EqualTo("Кукушка"));
        });
    }

    // 1.2: the candidate goes to the journal; the track keeps its identity, nothing is added.

    [Test]
    public async Task ACandidateIsHandedToTheJournalAndNoTrackIsAdded()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));

        var candidate = Candidate("better");
        candidate = candidate with { Item = candidate.Item with { Artwork = new("YouTubeMusic", "MPREb_candidate") } };
        var id = await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, candidate);
        var queued = await h.JobAsync(id!.Value);
        Assert.That(queued.Artwork?.AlbumId, Is.EqualTo("MPREb_candidate"));
        Assert.That((await h.Store.GetOverviewAsync()).Single(job => job.Id == id).Replacement, Is.EqualTo(queued.Replacement));
        Assert.That(DownloadTexts.RowTitle(queued), Is.EqualTo("Копия лучше для: An artist - Кукушка"));
        await h.RunAsync();

        var job = await h.JobAsync(id.Value);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.TrackId, Is.EqualTo(target));
            Assert.That(job.Replacement, Is.EqualTo(new DownloadReplacement(target, version, FileSwapKind.Manual)));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1), "no new track");
            Assert.That(h.Publishing.Requests, Is.Empty, "the candidate is never published as a new file");
            Assert.That(h.Files.Sha256(PrimaryPath(h, target)), Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm))),
                "the track has the new primary file");
            Assert.That(PrimaryFile(h, target), Is.Not.EqualTo(version.FileId));
            Assert.That(h.Library.Count($"SELECT count(*) FROM file_swap WHERE download_job_id={id} AND kind='manual' AND state='done'"), Is.EqualTo(1));
            Assert.That(Directory.Exists(h.StagingOf(id.Value)), Is.False);
            Assert.That(DownloadTexts.Status(job), Is.EqualTo("Готово"));
            Assert.That(DownloadActions.For(job).First(), Is.EqualTo(DownloadAction.Open));
        });
    }

    [Test]
    public async Task ACandidateEqualToTheCurrentFileEndsAlreadyThisCopy()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка", differ: false);
        var version = await Version(h, target);
        var before = PrimaryPath(h, target);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));

        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("same")))!.Value;
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.AlreadyThisCopy));
            Assert.That(DownloadTexts.Status(job), Is.EqualTo("Уже эта копия"));
            Assert.That(DownloadActions.For(job), Is.EqualTo(new[] { DownloadAction.Open }));
            Assert.That(PrimaryPath(h, target), Is.EqualTo(before));
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId));
            Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.Zero, "no replacement");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    // 1.3: a stale or withdrawn target stops the job with no request to the source.

    [TestCase("changed")]
    [TestCase("trashed")]
    [TestCase("revoked")]
    public async Task AStaleTargetCancelsTheQueuedCandidateWithoutRequests(string change)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;

        switch (change)
        {
            case "changed":
                await ReplaceManuallyAsync(h, target, version);
                break;
            case "trashed":
                await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state='trashed' WHERE id=@t", ("@t", target)));
                break;
            default:
                Assert.That(await h.Coordinator.RevokeReplacementsAsync(target), Is.EqualTo(1));
                break;
        }
        await h.RunAsync();

        var job = await h.JobAsync(id);
        var (reason, text) = change switch
        {
            "changed" => (DownloadReason.TargetChanged, "Файл трека изменился"),
            "trashed" => (DownloadReason.TargetRemoved, "Трек удалён"),
            _ => (DownloadReason.TargetRevoked, "Замена отозвана"),
        };
        Assert.Multiple(() =>
        {
            Assert.That(h.Engine.Units, Is.Empty, "no request to the source after the cancellation");
            Assert.That(job.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(job.Reason, Is.EqualTo(reason));
            Assert.That(DownloadTexts.Status(job), Is.EqualTo(text));
            Assert.That(DownloadActions.SectionOf(job), change == "revoked" ? Is.Null : Is.EqualTo(DownloadSection.Done),
                "the owner sees why a candidate stopped by itself");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
            Assert.That(h.Library.Count($"SELECT count(*) FROM file_swap WHERE download_job_id={id}"), Is.Zero);
        });
    }

    [Test]
    public async Task AStaleVersionIsRefusedWhenQueued()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);

        var stale = await h.Coordinator.EnqueueReplacementAsync(target, version with { Sha256 = new string('0', 64) }, FileSwapKind.Manual,
            Candidate("better"));
        var first = await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better"));
        var again = await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("other"));

        Assert.Multiple(async () =>
        {
            Assert.That(stale, Is.Null);
            Assert.That(again, Is.EqualTo(first), "one candidate at a time for a track and version");
            Assert.That(await h.Store.GetAllAsync(), Has.Count.EqualTo(1));
            Assert.That(h.Engine.Units, Is.Empty);
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Repair, Candidate("better")));
        });
    }

    [Test]
    public async Task AnOrdinaryDownloadOfTheSameItemIsNotMergedIntoTheCandidate()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var candidate = await h.Coordinator.EnqueueReplacementAsync(target, await Version(h, target), FileSwapKind.Manual, Candidate("better"));

        var (ordinary, created) = await h.Store.EnqueueAsync(Candidate("better"));

        Assert.That(created, Is.True);
        Assert.That(ordinary, Is.Not.EqualTo(candidate));
    }

    // 1.4: a process killed after the candidate was checked continues from the confirmed step after the start.

    [TestCase(null)]
    [TestCase("file-swap-recorded")]
    [TestCase("file-swap-pending")]
    public async Task AKilledProcessContinuesTheVerifiedCandidate(string? step)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        if (step is not null)
            Assert.ThrowsAsync<SimulatedCrash>(async () =>
                await h.RepairPublisher(new ThrowingCrashPoint(step)).PublishAsync(await h.JobAsync(id), staged));
        Assert.That(File.Exists(staged) || h.Library.Count($"SELECT count(*) FROM file_swap WHERE download_job_id={id}") == 1, Is.True,
            "the verified candidate is not lost");

        h.BuildRunner();
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.TrackId, Is.EqualTo(target));
            Assert.That(h.Engine.Units, Is.Empty, "the verified staged copy suffices");
            Assert.That(h.Publishing.Requests, Is.Empty, "never published as a new track");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
            Assert.That(h.Files.Sha256(PrimaryPath(h, target)), Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm))));
            Assert.That(h.Library.Count($"SELECT count(*) FROM file_swap WHERE download_job_id={id} AND state='done'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AKilledCandidateWhoseTrackChangedMeanwhileLeavesStaging()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        var replaced = await ReplaceManuallyAsync(h, target, version);

        h.BuildRunner();
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.TargetChanged));
            Assert.That(File.Exists(staged), Is.False, "the downloaded candidate leaves staging");
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
            Assert.That(h.Engine.Units, Is.Empty);
            Assert.That(h.Publishing.Requests, Is.Empty);
            Assert.That(PrimaryFile(h, target), Is.EqualTo(replaced), "the owner's file stays");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TheStartupReconciliationAlsoStopsAStaleVerifiedCandidate()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state='trashed' WHERE id=@t", ("@t", target)));

        await h.RepairPublisher().ReconcileAsync(default);

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.TargetRemoved));
            Assert.That(File.Exists(staged), Is.False);
            Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.Zero);
        });
    }

    // 2.3: a candidate that fails («Нет обычного аудиопотока») leaves the track as it was.

    [Test]
    public async Task ACandidateWithOnlyDrcFormatsFailsAndTheTrackKeepsItsFile()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var path = PrimaryPath(h, target);
        var runtime = new SoundCloudRuntime();
        runtime.Scripts.Enqueue((_, _) =>
        [
            new(ExtractorStream.Stdout, "PMCHECK\t" + Check("drc-only.json", "better")),
            new(ExtractorStream.Stderr, "ERROR: [youtube] better: Requested format is not available. Use --list-formats for a list of available formats"),
        ]);
        h.BuildRunner(engine: new YtDlpDownloadEngine(runtime, h.Library.Log.For<YtDlpDownloadEngine>()));

        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;
        await h.RunAsync();

        var job = await h.JobAsync(id);
        var args = runtime.Calls.Single().Args.ToList();
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.DrcOnly));
            Assert.That(DownloadTexts.Status(job), Is.EqualTo("Нет обычного аудиопотока"));
            Assert.That(DownloadActions.For(job).First(), Is.EqualTo(DownloadAction.OtherSource));
            Assert.That(LinkFormatTests.Alternatives(args[args.IndexOf("-f") + 1]), Is.All.EndsWith(AudioProfile.NoDrc));
            Assert.That(PrimaryPath(h, target), Is.EqualTo(path));
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId));
            Assert.That(h.Files.Sha256(path), Is.EqualTo(version.Sha256), "the primary file and its SHA-256 are as before");
            Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.Zero, "no replacement");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    // 1.5: the row and «Открыть».

    [AvaloniaTest]
    public async Task OpenOfACandidateLeadsToItsTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;
        await h.RunAsync();
        var release = await h.Store.ReleaseOfAsync(target);
        var navigator = new Navigator();
        using var model = new DownloadsViewModel(h.Coordinator, navigator, h.Settings, h.Library.Storage, time: h.Library.Time);
        await model.RefreshAsync();

        var row = model.Rows[id];
        Assert.That(row.Title, Is.EqualTo("Копия лучше для: An artist - Кукушка"));
        Assert.That(row.AccessibleName, Does.StartWith("Копия лучше для: An artist - Кукушка, "));
        Assert.That(row.Actions, Does.Contain(DownloadAction.Open));
        await model.ExecuteAsync(row, DownloadAction.Open);

        Assert.Multiple(() =>
        {
            Assert.That(release, Is.Not.Null);
            Assert.That(navigator.Opened, Is.EqualTo(new NavRef[] { new AlbumRef(release!.Value, target) }), "the existing track, not a new one");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task ACandidateStoppedBecauseItsTrackChangedStillOpensTheTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;
        await ReplaceManuallyAsync(h, target, version);
        await h.RunAsync();
        var release = await h.Store.ReleaseOfAsync(target);
        var navigator = new Navigator();
        using var model = new DownloadsViewModel(h.Coordinator, navigator, h.Settings, h.Library.Storage, time: h.Library.Time);
        await model.RefreshAsync();

        var row = model.Rows[id];
        Assert.That(row.Status, Is.EqualTo("Файл трека изменился"));
        Assert.That(row.Actions, Is.EqualTo(new[] { DownloadAction.Open }));
        await model.TouchAsync(row);

        Assert.That(navigator.Opened, Is.EqualTo(new NavRef[] { new AlbumRef(release!.Value, target) }));
    }

    // Review fixes: races with the journal, startup, the digest, the duplicate check, names and «Очистить».

    [TestCase("file-swap-recording")]
    [TestCase("file-swap-recorded")]
    public async Task AWithdrawalWhileThePublisherHandsTheCandidateOverNeverSwitchesTheFile(string step)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        using var gate = new GateCrashPoint(step);
        var publisher = h.RepairPublisher(gate);
        var job = await h.JobAsync(id);
        var publishing = Task.Run(() => publisher.PublishAsync(job, staged));
        Assert.That(gate.Reached.Wait(TimeSpan.FromSeconds(20)), Is.True, "the publisher read the job and paused");

        Assert.That(await h.Coordinator.RevokeReplacementsAsync(target), Is.EqualTo(1));
        gate.Release.Set();
        var result = await publishing.WaitAsync(TimeSpan.FromSeconds(30));
        await h.Safety.Swaps().ReconcileAsync();

        var after = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.ErrorCode, Is.EqualTo("download_cancelled"));
            Assert.That(after.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(after.Reason, Is.EqualTo(DownloadReason.TargetRevoked));
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId), "the withdrawn candidate never becomes the primary file");
            Assert.That(h.Files.Sha256(PrimaryPath(h, target)), Is.EqualTo(version.Sha256));
            Assert.That(h.Library.Count("SELECT count(*) FROM file_swap WHERE state IN ('pending','switched','retired','done')"), Is.Zero);
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnIoErrorAfterTheJournalTookTheCandidateKeepsTheJobRecoverable()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var (id, _) = await VerifiedCandidateAsync(h, target, version);
        h.Runner = new DownloadRunner(h.Store, h.Engine, h.Verifier, h.Publishing, h.Library.Storage, h.Network, h.Files, h.Safety.Directories,
            h.Library.Log.For<DownloadRunner>(), DownloadHarness.Fast, replacement: h.RepairPublisher(new IoErrorAt("file-swap-before-copy")));

        await h.RunAsync();

        var interrupted = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(interrupted.State, Is.EqualTo(DownloadState.Publishing), "not a failure the journal could later contradict");
            Assert.That(h.Library.Read(c => c.Scalar<string>($"SELECT state FROM file_swap WHERE download_job_id={id}")), Is.EqualTo("pending"));
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId));
        });

        // The process starts again with a working disk: the journal finishes and the job records it.
        await h.Safety.Swaps().ReconcileAsync();
        h.BuildRunner();
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.TrackId, Is.EqualTo(target));
            Assert.That(h.Files.Sha256(PrimaryPath(h, target)), Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm))));
            Assert.That(h.Engine.Units, Is.Empty);
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AFailedCandidateCancelsItsJournalRowInTheSameTransaction()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        Assert.ThrowsAsync<SimulatedCrash>(async () =>
            await h.RepairPublisher(new ThrowingCrashPoint("file-swap-recorded")).PublishAsync(await h.JobAsync(id), staged));

        await h.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Other);
        await h.Safety.Swaps().ReconcileAsync();

        Assert.Multiple(() =>
        {
            Assert.That(h.Library.Read(c => c.Scalar<string>($"SELECT state FROM file_swap WHERE download_job_id={id}")), Is.EqualTo("cancelled"));
            Assert.That(PrimaryFile(h, target), Is.EqualTo(version.FileId), "the startup reconciliation never switches a failed job's file");
        });
    }

    [Test]
    public async Task TheStartStopsAWaitingCandidateWhoseTrackChanged_AndKeepsACurrentOne()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var stale = await PublishAsync(h, "Кукушка");
        var current = await PublishAsync(h, "Звезда");
        var staleVersion = await Version(h, stale);
        var staleJob = (await h.Coordinator.EnqueueReplacementAsync(stale, staleVersion, FileSwapKind.Manual, Candidate("better")))!.Value;
        var currentJob = (await h.Coordinator.EnqueueReplacementAsync(current, await Version(h, current), FileSwapKind.Manual, Candidate("other")))!.Value;
        await h.Coordinator.PauseAsync(staleJob);
        await h.Coordinator.PauseAsync(currentJob);
        var partial = Path.Combine(h.StagingOf(staleJob), "better.f251.webm.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllBytes(partial, [1, 2, 3]);
        await ReplaceManuallyAsync(h, stale, staleVersion);

        h.BuildRunner();
        await h.Coordinator.ReconcileAtStartAsync();

        var stopped = await h.JobAsync(staleJob);
        var kept = await h.JobAsync(currentJob);
        Assert.Multiple(() =>
        {
            Assert.That(stopped.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(stopped.Reason, Is.EqualTo(DownloadReason.TargetChanged));
            Assert.That(Directory.Exists(h.StagingOf(staleJob)), Is.False, "the staged bytes go");
            Assert.That((kept.State, kept.StopKind), Is.EqualTo((DownloadState.Paused, StopKind.UserPause)), "a current target keeps its state");
            Assert.That(h.Engine.Units, Is.Empty, "no request to the source");
        });
    }

    [TestCase("file-swap-recorded", false)]
    [TestCase("file-swap-recorded", true)]
    public async Task AJournalRefusingAStaleVersionCancelsTheCandidate(string step, bool restart)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var (id, staged) = await VerifiedCandidateAsync(h, target, version);
        if (restart)
        {
            Assert.ThrowsAsync<SimulatedCrash>(async () =>
                await h.RepairPublisher(new ThrowingCrashPoint(step)).PublishAsync(await h.JobAsync(id), staged));
            var owner = await ReplaceManuallyAsync(h, target, version);
            await h.RepairPublisher().ReconcileAsync(default);
            Assert.That(PrimaryFile(h, target), Is.EqualTo(owner));
        }
        else
        {
            using var gate = new GateCrashPoint(step);
            h.Runner = new DownloadRunner(h.Store, h.Engine, h.Verifier, h.Publishing, h.Library.Storage, h.Network, h.Files,
                h.Safety.Directories, h.Library.Log.For<DownloadRunner>(), DownloadHarness.Fast, replacement: h.RepairPublisher(gate));
            var run = h.RunAsync();
            Assert.That(gate.Reached.Wait(TimeSpan.FromSeconds(20)), Is.True, "the journal row is recorded");
            var owner = await ReplaceManuallyAsync(h, target, version);
            gate.Release.Set();
            await run;
            Assert.That(PrimaryFile(h, target), Is.EqualTo(owner));
        }

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(h.Library.Read(c => c.Scalar<string>($"SELECT error_code FROM file_swap WHERE download_job_id={id}")),
                Is.EqualTo(FileSwapService.Changed), "the journal itself refused the version");
            Assert.That(job.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.TargetChanged));
            Assert.That(job.StagedFile, Is.Null);
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ARequestForANewDigestOfTheSameFileIsNotMergedIntoTheObsoleteCandidate()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var first = await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better"));
        // The scanner keeps the file ID and records new bytes after an edit in place.
        var edited = new FileSwapVersion(version.FileId, new string('b', 64));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256=@sha WHERE id=@id", ("@sha", edited.Sha256), ("@id", version.FileId)));

        var second = await h.Coordinator.EnqueueReplacementAsync(target, edited, FileSwapKind.Manual, Candidate("better"));

        Assert.That(second, Is.Not.Null.And.Not.EqualTo(first));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AClearedDigestIsReadFromTheFileBeforeAnyRequest(bool editedInPlace)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;
        var path = PrimaryPath(h, target);
        if (editedInPlace)
            File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 9, 9, 9]);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256=NULL WHERE id=@id", ("@id", version.FileId)));

        await h.RunAsync();

        var job = await h.JobAsync(id);
        if (editedInPlace)
        {
            Assert.Multiple(() =>
            {
                Assert.That(h.Engine.Units, Is.Empty, "the stale candidate never reaches the source");
                Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Cancelled, DownloadReason.TargetChanged)));
            });
        }
        else
        {
            Assert.Multiple(() =>
            {
                Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
                Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
                Assert.That(h.Library.Read(c => c.Scalar<string>($"SELECT sha256 FROM file WHERE id={version.FileId}")), Is.EqualTo(version.Sha256),
                    "the digest was read from the unchanged file");
            });
        }
    }

    [Test]
    public async Task AnIndexThatClaimsTheCandidateBytesIsCheckedAgainstTheFile()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var file = h.Library.Read(c => c.Scalar<long>($"SELECT file_id FROM track_file WHERE track_id={target} AND is_primary=1"));
        // The index holds the digest of the candidate's bytes, the file on disk has other bytes.
        var claimed = new FileSwapVersion(file, h.Files.Sha256(AudioFiles.Fixture(DownloadContainerTests.CuedWebm)));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256=@sha WHERE id=@id", ("@sha", claimed.Sha256), ("@id", file)));
        var before = h.Files.Sha256(PrimaryPath(h, target));
        h.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, claimed, FileSwapKind.Manual, Candidate("better")))!.Value;

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.Reason, Is.Not.EqualTo(DownloadReason.AlreadyThisCopy), "the bytes on disk differ from the candidate");
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Cancelled, DownloadReason.TargetChanged)));
            Assert.That(h.Files.Sha256(PrimaryPath(h, target)), Is.EqualTo(before));
            Assert.That(h.Library.Count("SELECT count(*) FROM file_swap"), Is.Zero);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TheCandidateKeepsTheNamesOfItsTrack(bool succeeds)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        h.Engine.Scripts.Enqueue(succeeds
            ? (unit, root, token) => Renamed(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm)(unit, root, token))
            : (unit, _, token) => FailsNamed(unit, token));
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(succeeds ? DownloadState.Imported : DownloadState.Failed));
            Assert.That((job.Title, job.Artist, job.Album), Is.EqualTo(("Кукушка", "An artist", "An album")));
            Assert.That(DownloadTexts.RowTitle(job), Is.EqualTo("Копия лучше для: An artist - Кукушка"));
        });

        static async IAsyncEnumerable<EngineEvent> Renamed(IAsyncEnumerable<EngineEvent> events)
        {
            await foreach (var item in events)
                yield return item is ItemStarted started
                    ? started with { Title = "Kukushka (Official Video) [4K]", Artist = "Some Channel", Album = "Live clips" }
                    : item;
        }

        static async IAsyncEnumerable<EngineEvent> FailsNamed(DownloadUnit unit, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new ItemFailed(EngineError.Unavailable, "unavailable")
                { SourceId = unit.Owner.SourceId, Title = "Kukushka (Official Video)", Artist = "Some Channel" };
        }
    }

    [Test]
    public async Task ClearRemovesEverythingUnderDone_IncludingAStoppedCandidate()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var target = await PublishAsync(h, "Кукушка");
        var version = await Version(h, target);
        var candidate = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;
        await ReplaceManuallyAsync(h, target, version);
        var ordinary = await h.EnqueueTrackAsync("v1", "Звезда");
        await h.RunAsync();
        Assert.That(DownloadActions.SectionOf(await h.JobAsync(candidate)), Is.EqualTo(DownloadSection.Done));
        Assert.That((await h.JobAsync(ordinary)).State, Is.EqualTo(DownloadState.Imported));

        await h.Coordinator.ClearDoneAsync();

        Assert.That((await h.Store.GetAllAsync()).Select(j => j.Id), Has.None.EqualTo(candidate).And.None.EqualTo(ordinary));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AFormatErrorIsClassifiedWhicheverStreamComesFirst(bool checkFirst)
    {
        var runtime = new SoundCloudRuntime();
        var check = new ExtractorLine(ExtractorStream.Stdout, "PMCHECK\t" + Check("drc-only.json", "better"));
        var error = new ExtractorLine(ExtractorStream.Stderr,
            "ERROR: [youtube] better: Requested format is not available. Use --list-formats for a list of available formats");
        runtime.Scripts.Enqueue((_, _) => checkFirst ? [check, error] : [error, check]);
        var engine = new YtDlpDownloadEngine(runtime, Microsoft.Extensions.Logging.Abstractions.NullLogger<YtDlpDownloadEngine>.Instance);
        var job = new DownloadJob { Kind = DownloadKind.Track, Source = "YouTubeMusic", SourceId = "better", TargetRef = "YouTubeMusic:better",
            Url = "https://music.youtube.com/watch?v=better" };
        var events = new List<EngineEvent>();

        var failure = Assert.ThrowsAsync<EngineFailedException>(async () =>
        {
            await foreach (var item in engine.RunAsync(new(job, [job]), Path.GetTempPath(), "2026.12.01", default)) events.Add(item);
        });

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Error, Is.EqualTo(EngineError.DrcOnly));
            Assert.That(events.OfType<ItemFailed>().Select(f => f.Error), Is.EqualTo(new[] { EngineError.DrcOnly }));
        });
    }

    private sealed class GateCrashPoint(string step) : ICrashPoint, IDisposable
    {
        public ManualResetEventSlim Reached { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public void Reach(string reached)
        {
            if (reached != step || Reached.IsSet) return;
            Reached.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
        }

        public void Dispose()
        {
            Reached.Dispose();
            Release.Dispose();
        }
    }

    // A transient I/O failure of the disk at one step, once.
    private sealed class IoErrorAt(string step) : ICrashPoint
    {
        private int _thrown;

        public void Reach(string reached)
        {
            if (reached == step && Interlocked.Exchange(ref _thrown, 1) == 0)
                throw new IOException("The disk did not answer.");
        }
    }

    internal static DownloadRequest Candidate(string id) => new(DownloadKind.Track, DownloadHarness.Item(id, "Кукушка (remaster)"));

    private static async Task<(long Id, string Staged)> VerifiedCandidateAsync(DownloadHarness h, long target, FileSwapVersion version)
    {
        var id = (await h.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Candidate("better")))!.Value;
        var folder = h.StagingOf(id);
        Directory.CreateDirectory(folder);
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(folder, "better.f251.webm"));
        // As the process left it when it was killed: the file is checked and the job past the check.
        await h.Store.ApplyAsync(id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await h.Store.ApplyAsync(id, DownloadTrigger.Verified);
        var job = await h.JobAsync(id);
        Assert.That((job.State, job.Verified), Is.EqualTo((DownloadState.Publishing, true)));
        return (id, staged);
    }

    // The owner replaces the track's file through the journal: the primary file ID changes.
    private static async Task<long> ReplaceManuallyAsync(DownloadHarness h, long track, FileSwapVersion version)
    {
        var path = Path.Combine(h.Safety.Directories.StagingDirectory, "manual", "owner.webm");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AudioFiles.Copy(DownloadContainerTests.CuedWebm, path);
        File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 0, 1, 2]);
        var result = await h.Safety.Swaps().ReplaceAsync(new(FileSwapKind.Manual, [new(track, version, path)]));
        Assert.That(result.Switched, Is.True);
        return PrimaryFile(h, track);
    }

    internal static async Task<long> PublishAsync(DownloadHarness h, string title, bool differ = true)
    {
        var path = Path.Combine(h.Safety.Directories.StagingDirectory, Guid.NewGuid().ToString("N") + ".webm");
        AudioFiles.Copy(DownloadContainerTests.CuedWebm, path);
        if (differ)
            File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 0, .. System.Text.Encoding.UTF8.GetBytes(title)]);
        var result = await h.Safety.Publisher.PublishAsync(new PublishRequest(PublishKind.Download, path, Staging: true,
            ProvenanceSourceId: "YouTubeMusic:original", Hints: new TagHints(title, "An artist", "An album", TrackNumber: 3, Year: 1988,
                AlbumArtist: "An artist")));
        Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
        return result.TrackId!.Value;
    }

    internal static async Task<FileSwapVersion> Version(DownloadHarness h, long track) =>
        (await h.Safety.Swaps().GetVersionAsync(track))!;

    private static string PrimaryPath(DownloadHarness h, long track) => h.Library.Read(c => c.Scalar<string>(
        "SELECT path FROM v_track_playable_file WHERE track_id=@track", ("@track", track)))!;

    private static long PrimaryFile(DownloadHarness h, long track) => h.Library.Read(c => c.Scalar<long>(
        "SELECT file_id FROM track_file WHERE track_id=@track AND is_primary=1", ("@track", track)));

    private static string Check(string fixture, string id)
    {
        var node = JsonNode.Parse(File.ReadAllText(LinkFormatTests.Formats(fixture)))!;
        node["id"] = id;
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private sealed class Navigator : INavigator
    {
        public List<NavRef> Opened { get; } = [];

        public bool CanOpen(NavRef target) => true;

        public bool Open(NavRef target)
        {
            Opened.Add(target);
            return true;
        }
    }
}
