using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources.Soulseek;

public sealed class SoulseekDownloadTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task ResumesARealPartialAfterNetworkChangeAndPublishesTheAlbumCover(bool mobile)
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        await fixture.Coordinator.SetWifiOnlyAsync(mobile);

        var audioPath = AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "recording.mp3"), "Title", "Artist", "Album");
        var audio = await File.ReadAllBytesAsync(audioPath);
        var cover = CoverFixtures.Image(650);
        var hit = SoulseekFixture.Hit(size: audio.Length);
        const string coverName = @"Music\Artist\2003 - Album [MP3 320]\cover.jpg";
        fixture.Wire.Folder = (_, _, _) => Task.FromResult<IReadOnlyList<SoulseekFile>>([hit.File, new(coverName, cover.Length)]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = audio.Length / 2;
        fixture.Wire.Download = async (target, path, offset, progress, token) =>
        {
            if (target.File.Path == coverName)
            {
                await File.WriteAllBytesAsync(path, cover, token);
                return;
            }

            await using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write);
            stream.Position = offset;
            if (offset == 0)
            {
                progress(new(0, audio.Length, Queue: 14));
                await stream.WriteAsync(audio.AsMemory(0, cut), token);
                await stream.FlushAsync(token);
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            else
            {
                await stream.WriteAsync(audio.AsMemory((int)offset), token);
                progress(new(audio.Length, audio.Length, 100000));
            }
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 60_000);

        var id = await fixture.Coordinator.EnqueueAsync(Request(hit));
        var run = fixture.Runner.RunAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForReasonAsync(fixture, id, DownloadReason.PeerQueued);
        var queued = await fixture.Downloads.JobAsync(id);
        Assert.That(queued.ErrorDetail, Is.EqualTo("14"));
        Assert.That(DownloadActions.SectionOf(queued), Is.EqualTo(DownloadSection.Waiting));

        fixture.Network.IsConnected = mobile;
        fixture.Network.IsUnmetered = false;
        fixture.Network.Raise();
        await fixture.Downloads.WaitForStateAsync(id, DownloadState.WaitingForNetwork);
        Assert.That((await fixture.Downloads.JobAsync(id)).Reason, Is.EqualTo(mobile ? DownloadReason.WifiRequired : DownloadReason.NoNetwork));

        fixture.Network.IsConnected = fixture.Network.IsUnmetered = true;
        fixture.Network.Raise();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(fixture.Wire.Transfers.Where(t => t.Path != coverName).Select(t => t.Offset), Is.EqualTo(new long[] { 0, cut }));
        Assert.That(fixture.Library.Count("SELECT count(*) FROM release WHERE artwork_id IS NOT NULL"), Is.EqualTo(1));
        Assert.That(fixture.Downloads.Publishing.Requests.Single().Hints?.Cover?.Provider, Is.EqualTo("download-release"));
        Assert.That(job.CoverMissing, Is.False);
        Assert.That(fixture.Library.Read(c => c.Scalar<string>("SELECT url FROM provenance WHERE source='download'")), Is.EqualTo(SoulseekReference.Address(hit)));
        Assert.That((await fixture.Journal.ReadAsync()).Any(entry => entry is { Operation: OutboundOperation.SoulseekDownload, Ok: true }), Is.True);
    }

    [TestCase(true, true, 650, "caa")]
    [TestCase(true, false, 650, "download-release")]
    [TestCase(false, false, 1200, "download-release")]
    [TestCase(false, false, 400, null)]
    public async Task PublishesTheArchiveOrVerifiedPeerCoverInTheAudioRequest(bool knownEdition, bool archiveAvailable,
        int peerSize, string? provider)
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        const string mbid = "f5213b19-e660-42c6-950e-88211783d268";
        const string group = "e42b5d10-0d8c-4959-b45a-1b6925026b8f";
        var archive = CoverFixtures.Image(1200);
        if (archiveAvailable)
            CoverPolicyTests.Image(fixture.Metadata, $"/release/{mbid}/front-1200", archive);

        var audioPath = AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "recording.mp3"), "Title", "Artist", "Album");
        var audio = await File.ReadAllBytesAsync(audioPath);
        var cover = CoverFixtures.Image(peerSize);
        var hit = SoulseekFixture.Hit(size: audio.Length);
        var peerCover = SoulseekPaths.ReleaseFolder(hit.File.Path) + @"\cover.jpg";
        fixture.Wire.Folder = (_, _, _) => Task.FromResult<IReadOnlyList<SoulseekFile>>([hit.File, new(peerCover, cover.Length)]);
        fixture.Wire.Download = (target, path, _, _, token) =>
            File.WriteAllBytesAsync(path, target.File.Path == peerCover ? cover : audio, token);
        fixture.Downloads.Verifier.Probe = _ => new(true, 60_000);

        var request = Request(hit);
        if (knownEdition)
        {
            var edition = new DiscographyEdition(mbid, group, "Album", "Artist", "2003", null, true,
                [new(1, 1, 1, "Title", 60_000)], Types: ReleaseTypes.Album);
            var track = new AlbumCopyTrack(1, SoulseekReference.Id(hit), "Title", 60_000, audio.Length, SoulseekReference.Address(hit));
            var candidate = new AlbumCandidate(new AlbumCopy(track.Id, "Album", "Artist", [track], 1,
                Source: SourceIds.Soulseek, IsPlaylist: false), new Dictionary<int, AlbumCopyTrack> { [1] = track }, 1);
            request = DiscographyDownloads.Request(new(edition, new(new Dictionary<int, OwnedTrack>(), 1), [candidate]), false);
        }

        var id = await fixture.Coordinator.EnqueueAsync(request);
        await fixture.Runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var job = knownEdition ? (await fixture.Downloads.ChildrenAsync(id)).Single() : await fixture.Downloads.JobAsync(id);
        var publishedCover = fixture.Downloads.Publishing.Requests.Single().Hints?.Cover;
        var storedProvider = fixture.Library.Read(c => c.Scalar<string>("SELECT provider FROM cover_origin"));
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.CoverMissing, Is.EqualTo(provider is null));
            Assert.That(publishedCover?.Provider, Is.EqualTo(provider));
            Assert.That(storedProvider, Is.EqualTo(provider));
            Assert.That(fixture.Wire.Transfers.Count(t => t.Path == peerCover), Is.EqualTo(1));
            Assert.That(fixture.Metadata.Network.Requests.Any(r => r.Uri.IdnHost == "coverartarchive.org"), Is.EqualTo(knownEdition));
            if (publishedCover is not null)
                Assert.That(File.ReadAllBytes(publishedCover.Path), Is.EqualTo(archiveAvailable ? archive : cover));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AlbumTriesItsFolderCoverOnceEvenIfThePeerQueuesIt(bool queued)
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        var first = SoulseekFixture.Hit(size: 2000);
        var second = SoulseekFixture.Hit(path: first.File.Path.Replace("01. Artist - Title", "02. Artist - Another", StringComparison.Ordinal), size: 2000);
        var coverPath = SoulseekPaths.ReleaseFolder(first.File.Path) + @"\cover.jpg";
        var cover = CoverFixtures.Image(650);
        var browses = 0;
        fixture.Wire.Folder = (_, _, _) =>
        {
            browses++;
            return Task.FromResult<IReadOnlyList<SoulseekFile>>([first.File, second.File, new(coverPath, cover.Length)]);
        };
        fixture.Wire.Download = async (target, path, _, progress, token) =>
        {
            if (target.File.Path != coverPath)
                await File.WriteAllBytesAsync(path, new byte[(int)target.File.Size], token);
            else if (!queued)
            {
                progress(new(0, target.File.Size, Queue: 0));
                await File.WriteAllBytesAsync(path, cover, token);
            }
            else
            {
                progress(new(0, target.File.Size, Queue: 1));
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };
        DownloadJob Track(long id, SoulseekHit hit) => new()
        {
            Id = id, Kind = DownloadKind.Track, Source = SourceIds.Soulseek, SourceId = SoulseekReference.Id(hit),
            Url = SoulseekReference.Address(hit),
        };
        var unit = new DownloadUnit(new DownloadJob
        {
            Kind = DownloadKind.Album, Source = SourceIds.Soulseek, Discography = new(),
        }, [Track(1, first), Track(2, second)]);
        var download = new SoulseekDownload(fixture.Session, fixture.Network, fixture.Library.Time, fixture.Library.Log.For<SoulseekDownload>());
        var staging = Path.Combine(fixture.Library.Root, "staging");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var finished = new List<ItemFinished>();
        await foreach (var item in download.RunAsync(unit, staging, "", limit.Token))
            if (item is ItemFinished track)
                finished.Add(track);

        Assert.That(finished, Has.Count.EqualTo(2));
        Assert.That(browses, Is.EqualTo(1));
        Assert.That(fixture.Wire.Transfers.Count(transfer => transfer.Path == coverPath), Is.EqualTo(1));
        Assert.That(Directory.EnumerateFiles(staging, "soulseek-cover.jpg", SearchOption.AllDirectories).Count(),
            Is.EqualTo(queued ? 0 : 2));
    }

    [Test]
    public async Task CancellationDiscardsPartialBytesAndSourceToggleAndSignOutBlockTransfers()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();

        var hit = SoulseekFixture.Hit();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Download = async (_, path, _, progress, token) =>
        {
            await File.WriteAllBytesAsync(path, new byte[123], token);
            progress(new(123, hit.File.Size));
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var id = await fixture.Coordinator.EnqueueAsync(Request(hit));
        var run = fixture.Runner.RunAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.Coordinator.SetSoulseekAsync(false);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        var paused = await fixture.Downloads.JobAsync(id);
        Assert.That(paused.Reason, Is.EqualTo(DownloadReason.SourceDisabled));
        Assert.That(Directory.EnumerateFiles(paused.StagingPath!, "*.part").Single(), Does.EndWith(".mp3.part"));
        Assert.That(fixture.Wire.Connected, Is.False);
        await fixture.Coordinator.SetSoulseekAsync(true);
        await fixture.Session.SignOutAsync();
        await fixture.Coordinator.RefreshSoulseekJobsAsync();
        Assert.That((await fixture.Downloads.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.SignInRequired));

        await fixture.Coordinator.CancelAsync(id);
        Assert.That(Directory.Exists(paused.StagingPath), Is.False);
        Assert.That(fixture.Library.Count("SELECT count(*) FROM file"), Is.Zero);
    }

    [Test]
    public async Task RefusalAndFailedVerificationTrySuccessiveCopiesWithTheSameFormat()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();

        var track = await File.ReadAllBytesAsync(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "tagged.mp3"), "Title", "Artist", "Album"));
        var candidates = new[] { "refused", "corrupt", "good" }.Select(peer => SoulseekFixture.Hit(peer, size: track.Length)).ToArray();
        fixture.Wire.Download = async (target, path, _, _, token) =>
        {
            if (target.Peer.Name == "refused")
                throw new SoulseekTransferException(SoulseekProblem.Rejected);
            await File.WriteAllBytesAsync(path, target.Peer.Name == "good" ? track : new byte[track.Length], token);
        };
        fixture.Downloads.Verifier.Probe = path => File.ReadAllBytes(path).Any(b => b != 0) ? new(true, 60_000) : new(false, null);
        var request = Request(candidates[0]) with { Candidates = candidates.Select(hit => SoulseekSearch.Candidate(hit, 60_000)).ToArray() };
        var id = await fixture.Coordinator.EnqueueAsync(request);

        await fixture.Runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(fixture.Wire.Transfers.Select(transfer => transfer.Peer), Is.EqualTo(new[] { "refused", "corrupt", "good" }));
        Assert.That(fixture.Wire.Transfers.Select(transfer => transfer.Offset), Is.All.Zero);
        Assert.That((await fixture.Downloads.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task ThreePeersTransferAtOnceAndTheRestWaitForAQueueSlot()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();

        fixture.Wire.Download = async (_, _, _, _, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token);
        var ids = new List<long>();
        for (var peer = 0; peer < 5; peer++)
            ids.Add(await fixture.Coordinator.EnqueueAsync(Request(SoulseekFixture.Hit($"peer-{peer}"))));

        var run = fixture.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Transfers.Count == 3, "three peer transfers");
        // The runner marks a job as downloading right after its transfer starts: wait for the marks, not only for the transfers.
        await DownloadHarness.WaitUntilAsync(() => fixture.Downloads.Store.GetAllAsync().GetAwaiter().GetResult()
            .Count(job => job.State == DownloadState.Downloading) == 3, "three downloading jobs");
        var jobs = await fixture.Downloads.Store.GetAllAsync();
        Assert.That(jobs.Count(job => job.State == DownloadState.Downloading), Is.EqualTo(3));
        Assert.That(jobs.Count(job => job.State == DownloadState.Queued), Is.EqualTo(2));
        await fixture.Coordinator.CancelAsync(ids[0]);
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Transfers.Count == 4, "one more peer transfer");
        fixture.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TheOwnWifiRuleOfTheAccountBecomesTheCommonOne_Once(bool signedIn)
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        if (!signedIn)
            await fixture.Session.SignOutAsync();
        await fixture.Library.Writer.ExecuteAsync(c =>
            c.Execute("UPDATE source_account SET settings_json = json_set(settings_json, '$.WifiOnly', json('true'))"));
        var work = fixture.Downloads;

        // The first download after the update comes before anything else asked for the rule.
        using (var session = fixture.NewSession(new FakeSoulseekWire()))
        {
            var coordinator = NewCoordinator(session);
            var id = await coordinator.EnqueueAsync(Request(SoulseekFixture.Hit()));
            Assert.That((await work.JobAsync(id)).WifiOnly, Is.True);
            Assert.That(coordinator.WifiOnly, Is.True);
            await coordinator.SetWifiOnlyAsync(false);
        }

        using (var session = fixture.NewSession(new FakeSoulseekWire()))
        {
            var coordinator = NewCoordinator(session);
            await coordinator.ReconcileAtStartAsync();
            Assert.That(coordinator.WifiOnly, Is.False, "what the owner chose afterwards stays");
        }

        DownloadCoordinator NewCoordinator(SoulseekSession session) => new(work.Store, work.Runner, work.Work, work.Network, work.Library.Storage,
            work.Files, work.Safety.Directories, work.Settings, work.Library.Log.For<DownloadCoordinator>(), soulseek: session);
    }

    [Test]
    public async Task ALongLineOfAPeerEndsTheWait_AndTheOtherFilesOfThatPeerDoNotWaitAgain()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        fixture.Wire.Download = async (_, _, _, progress, token) =>
        {
            progress(new(0, 2400000, Queue: 567));
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };

        var first = await fixture.Coordinator.EnqueueAsync(Request(SoulseekFixture.Hit("busy")));
        var run = fixture.Runner.RunAsync();
        await WaitForReasonAsync(fixture, first, DownloadReason.PeerQueued);
        fixture.Library.Time.Advance(SoulseekDownload.QueueLimit - TimeSpan.FromMinutes(1));
        Assert.That((await fixture.Downloads.JobAsync(first)).Reason, Is.EqualTo(DownloadReason.PeerQueued), "half an hour is waited");
        fixture.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitForReasonAsync(fixture, first, DownloadReason.ChoiceRequired);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await fixture.Coordinator.EnqueueAsync(Request(SoulseekFixture.Hit("busy", @"Music\Artist\2003 - Album [MP3 320]\02. Artist - Other.mp3")));
        await fixture.Runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Downloads.JobAsync(second).Result.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
            Assert.That(fixture.Wire.Transfers, Has.Count.EqualTo(1), "the second file does not stand in the same line");
        });

        fixture.Library.Time.Advance(SoulseekDownload.SlowPeerMemory);
        await fixture.Coordinator.EnqueueAsync(Request(SoulseekFixture.Hit("busy", @"Music\Artist\2003 - Album [MP3 320]\03. Artist - Third.mp3")));
        _ = fixture.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Transfers.Count == 2, "later the peer is asked again");
    }

    [Test]
    public async Task ATransferThatLeftTheLineHasNoLimit()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var audio = await File.ReadAllBytesAsync(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "recording.mp3"), "Title", "Artist", "Album"));
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Download = async (_, path, _, progress, token) =>
        {
            progress(new(0, audio.Length, Queue: 2));
            progress(new(0, audio.Length));
            sending.TrySetResult();
            await finish.Task.WaitAsync(token);
            await File.WriteAllBytesAsync(path, audio, token);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 60_000);

        var id = await fixture.Coordinator.EnqueueAsync(Request(SoulseekFixture.Hit(size: audio.Length)));
        var run = fixture.Runner.RunAsync();
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Library.Time.Advance(SoulseekDownload.QueueLimit * 2);
        finish.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That((await fixture.Downloads.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task MobileTransferWorksWithoutWifiOnly()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        fixture.Network.IsUnmetered = false;
        fixture.Network.Raise();
        fixture.Wire.Download = (_, _, _, _, _) => throw new SoulseekTransferException(SoulseekProblem.PeerUnavailable);

        var id = await fixture.Coordinator.EnqueueAsync(Request(SoulseekFixture.Hit()));
        await fixture.Runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That(fixture.Wire.Transfers, Has.Count.EqualTo(1));
        Assert.That(job.WifiOnly, Is.False);
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
        Assert.That(DownloadActions.For(job), Does.Contain(DownloadAction.AddToWishlist).And.Contain(DownloadAction.ChooseVersion));
        Assert.That(fixture.Session.SharingActive, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AReplacementCandidateFromAPeerGoesToTheJournalAndNeverAddsATrack(bool trashedFirst)
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var h = fixture.Downloads;
        var target = await ReplacementTargetTests.PublishAsync(h, "Title");
        var version = await ReplacementTargetTests.Version(h, target);
        var track = await File.ReadAllBytesAsync(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "better.mp3"), "Title", "Artist", "Album"));
        var hit = SoulseekFixture.Hit(size: track.Length);
        fixture.Wire.Download = async (_, path, _, _, token) => await File.WriteAllBytesAsync(path, track, token);
        h.Verifier.Probe = _ => new(true, 60_000);
        var id = (await fixture.Coordinator.EnqueueReplacementAsync(target, version, FileSwapKind.Manual, Request(hit)))!.Value;
        if (trashedFirst)
            await fixture.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state='trashed' WHERE id=@t", ("@t", target)));

        await fixture.Runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var job = await h.JobAsync(id);
        var primary = fixture.Library.Read(c => c.Scalar<string>($"""
            SELECT f.sha256 FROM track_file tf JOIN file f ON f.id=tf.file_id WHERE tf.track_id={target} AND tf.is_primary=1
            """));
        Assert.Multiple(() =>
        {
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1), "a peer's candidate never becomes a new track");
            Assert.That(h.Publishing.Requests, Is.Empty);
            if (trashedFirst)
            {
                Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Cancelled, DownloadReason.TargetRemoved)));
                Assert.That(fixture.Wire.Transfers, Is.Empty, "no request to the peer");
                Assert.That(primary, Is.EqualTo(version.Sha256));
            }
            else
            {
                Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
                Assert.That(job.TrackId, Is.EqualTo(target));
                Assert.That(fixture.Wire.Transfers, Has.Count.EqualTo(1));
                Assert.That(primary, Is.EqualTo(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(track))));
                Assert.That(fixture.Library.Count($"SELECT count(*) FROM file_swap WHERE download_job_id={id} AND kind='manual' AND state='done'"),
                    Is.EqualTo(1));
            }
        });
    }

    private static DownloadRequest Request(SoulseekHit hit) =>
        new(DownloadKind.Track, new DownloadItem(SourceIds.Soulseek, SoulseekReference.Id(hit), SoulseekReference.Address(hit),
            "Title", "Artist", "Album", ExpectedSize: hit.File.Size) { Link = new(LinkType.Track, Matched: true) });

    private static async Task WaitForReasonAsync(SoulseekFixture fixture, long id, DownloadReason reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((await fixture.Downloads.JobAsync(id)).Reason != reason)
            await Task.Delay(10, timeout.Token);
    }
}
