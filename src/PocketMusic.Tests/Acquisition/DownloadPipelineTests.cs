using System.Runtime.CompilerServices;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// One job from the queue to the library with a fake extractor and a fake disk: space, continuation, the check of the file, the
/// publication and idempotency.
/// </summary>
public sealed class DownloadPipelineTests
{
    private const long Gigabyte = 1024L * 1024 * 1024;

    [Test]
    public async Task Track_IsDownloadedCheckedAndImported()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.TrackId, Is.Not.Null);
            Assert.That(job.Attempt, Is.EqualTo(1));
            Assert.That(job.EngineVersion, Is.EqualTo("2026.11.01"));
            Assert.That(h.Verifier.Calls, Is.EqualTo(1));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
            Assert.That(h.Publishing.Requests.Single().Kind, Is.EqualTo(PublishKind.Download));
            Assert.That(h.Publishing.Requests.Single().ProvenanceSourceId, Is.EqualTo("YouTubeMusic:v1"));
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False, "staging is removed after publication");
            Assert.That(h.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'download' AND source_id = 'YouTubeMusic:v1'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ImportedTrack_IsVisibleAtOnceAndWaitsForEnrichment()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        Assert.Multiple(() =>
        {
            Assert.That(h.Library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(1));
            Assert.That(h.Library.Count("SELECT COUNT(*) FROM file WHERE enrichment_state = 'pending'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Album_IsOneProcessAndEveryTrackIsImported()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Группа крови", "Закрой за мной дверь", "Война"));

        await h.RunAsync();

        var children = await h.ChildrenAsync(root);
        Assert.Multiple(async () =>
        {
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
            Assert.That(h.Engine.Units[0].Indexes, Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(children.Select(c => c.State), Is.All.EqualTo(DownloadState.Imported));
            Assert.That((await h.JobAsync(root)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task PartialAlbum_RetryAlbumDownloadsOnlyTheMissingTrackInOneProcess()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два", "Три"));
        h.Engine.Scripts.Enqueue((unit, rootFolder, token) => FailingSecond(unit, rootFolder, token));

        await h.RunAsync();
        var afterFirst = await h.JobAsync(root);
        await h.Coordinator.RetryAsync(root);
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(afterFirst.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(afterFirst.Reason, Is.EqualTo(DownloadReason.PartialAlbum));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(2));
            Assert.That(h.Engine.Units[1].Indexes, Is.EqualTo(new[] { 2 }));
            Assert.That((await h.JobAsync(root)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(3));
        });

        static async IAsyncEnumerable<EngineEvent> FailingSecond(DownloadUnit unit, string root, [EnumeratorCancellation] CancellationToken token)
        {
            foreach (var track in unit.Tracks)
            {
                await Task.Yield();
                if (track.ItemIndex == 2)
                {
                    yield return new ItemFailed(EngineError.Unavailable, "unavailable") { Index = 2, SourceId = track.SourceId };
                    continue;
                }

                foreach (var item in FakeEngine.Track(unit, root, track, "251"))
                {
                    yield return item;
                }
            }
        }
    }

    [Test]
    public async Task LowSpaceBeforeStart_WaitsWithoutStartingAndGoesOnWhenFreed()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Files.Free = _ => 400L * 1024 * 1024;
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();
        var waiting = await h.JobAsync(id);
        h.Files.Free = _ => 10 * Gigabyte;
        await h.Coordinator.RecheckAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(waiting.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That(waiting.Reason, Is.EqualTo(DownloadReason.LowSpace));
            Assert.That(DownloadActions.SectionOf(waiting), Is.EqualTo(DownloadSection.Waiting));
            Assert.That(h.Engine.Units, Is.Empty, "no process starts without the space");
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That(h.Work.Scheduled, Is.Not.Empty);
        });
    }

    [Test]
    public async Task LowSpaceDuringDownload_StopsAndKeepsThePartialFile()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless("251", () => h.Files.Free = _ => 100L * 1024 * 1024));

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.LowSpace));
            Assert.That(File.Exists(h.PartOf(id, "v1")), Is.True, "the partial file waits for the space");
        });
    }

    [Test]
    public async Task ExpiredLink_SameFormat_ContinuesThePartialFile()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        bool? partAtRestart = null;
        h.Engine.Scripts.Enqueue((unit, root, token) => Expiring(unit, root, "251"));
        h.Engine.Scripts.Enqueue((unit, root, token) => Checking(unit, root, "251", () => partAtRestart = File.Exists(h.PartOf(id, "v1")), token));

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(h.Engine.Units, Has.Count.EqualTo(2), "a new process resolves the link again");
            Assert.That(partAtRestart, Is.True, "the same format continues from the partial file");
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ExpiredLink_OtherFormat_StartsFromTheBeginning()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        bool? partAfterStart = null;
        h.Engine.Scripts.Enqueue((unit, root, token) => Expiring(unit, root, "251"));
        h.Engine.Scripts.Enqueue((unit, root, token) => Checking(unit, root, "140", () => partAfterStart = File.Exists(h.PartOf(id, "v1")), token));

        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(partAfterStart, Is.False, "the partial file of the old format is deleted");
            Assert.That((await h.JobAsync(id)).FormatId, Is.EqualTo("140"));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        });
    }

    [Test]
    public async Task SourceWithoutContinuation_RetriesAndGivesOneFile()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue((unit, root, token) => Failing(unit, EngineError.Transient, "network"));

        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(h.Engine.Units, Has.Count.EqualTo(2));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That((await h.JobAsync(id)).Attempt, Is.EqualTo(2));
            Assert.That(h.Safety.LibraryFiles(), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task RepeatedFailures_EndInAnErrorAfterTheLastAttempt()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        for (var i = 0; i < 3; i++)
        {
            h.Engine.Scripts.Enqueue((unit, root, token) => Failing(unit, EngineError.Other, "other"));
        }

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.Other));
            Assert.That(job.ErrorDetail, Is.EqualTo("other"));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(3));
        });
    }

    [TestCase(EngineError.Blocked, DownloadReason.Blocked)]
    [TestCase(EngineError.Unavailable, DownloadReason.Unavailable)]
    [TestCase(EngineError.Protected, DownloadReason.Protected)]
    [TestCase(EngineError.ExtractorBroken, DownloadReason.ExtractorBroken)]
    public async Task FinalErrors_FailAtOnceWithTheirReason(EngineError error, DownloadReason reason)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue((unit, root, token) => Failing(unit, error, "code"));

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(job.Reason, Is.EqualTo(reason));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task SignIn_WaitsForTheOwner()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue((unit, root, token) => Failing(unit, EngineError.SignInRequired, "sign_in"));

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.SignInRequired));
            Assert.That(DownloadActions.For(job)[0], Is.EqualTo(DownloadAction.SignIn));
        });
    }

    [Test]
    public async Task ProtectedItem_IsNotRetried()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue((unit, root, token) => Failing(unit, EngineError.Protected, "drm"));
        await h.RunAsync();

        await h.Coordinator.RetryAsync(id);

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(DownloadActions.For(job), Is.EqualTo(new[] { DownloadAction.Remove, DownloadAction.Details }));
        });
    }

    [TestCase(200_000, 201_500, true)]
    [TestCase(200_000, 203_000, true)]
    [TestCase(200_000, 203_500, false)]
    [TestCase(200_000, 196_000, false)]
    public async Task DurationCheck_HasThreeSecondsOfTolerance(long actual, long expected, bool passes)
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Verifier.Probe = _ => new MediaProbe(true, actual);
        var id = await h.EnqueueTrackAsync("v1", "Кукушка", durationMs: expected);

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(passes ? DownloadState.Imported : DownloadState.Failed));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(passes ? 1 : 0));
            if (!passes)
            {
                Assert.That(job.Reason, Is.EqualTo(DownloadReason.VerificationFailed));
                Assert.That(Directory.Exists(h.StagingOf(id)), Is.False, "a bad file is removed from staging");
            }
        });
    }

    [Test]
    public async Task FileThatDoesNotDecode_FailsTheCheck()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Verifier.Probe = _ => new MediaProbe(false, 200_000, "decode");
        var id = await h.EnqueueTrackAsync("v1", "Кукушка", durationMs: 200_000);

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.VerificationFailed));
            Assert.That(h.Publishing.Requests, Is.Empty);
        });
    }

    [Test]
    public async Task UnknownExpectedDuration_IsAccepted()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Verifier.Probe = _ => new MediaProbe(true, 123_456);
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public void Verification_Rules()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FileVerification.Judge(new MediaProbe(true, 180_000), 182_999).Passed, Is.True);
            Assert.That(FileVerification.Judge(new MediaProbe(true, 180_000), 183_001).Passed, Is.False);
            Assert.That(FileVerification.Judge(new MediaProbe(false, 180_000), 180_000).Passed, Is.False);
            Assert.That(FileVerification.Judge(new MediaProbe(true, null), null).Passed, Is.True);
            Assert.That(FileVerification.Judge(new MediaProbe(true, null), 180_000).Passed, Is.False, "a known length must be confirmed");
        });
    }

    [Test]
    public async Task SameTrackAgain_IsAlreadyInTheCollection()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();

        var second = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();

        var job = await h.JobAsync(second);
        Assert.Multiple(async () =>
        {
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.AlreadyInCollection));
            Assert.That(job.TrackId, Is.EqualTo((await h.JobAsync(first)).TrackId));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1), "nothing is downloaded twice");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ByteDuplicateFromAnotherSource_GivesTheExistingTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var shared = h.Safety.Stage("Кукушка");
        var existing = await h.Safety.Publisher.PublishAsync(h.Safety.Share(shared));
        h.Engine.Scripts.Enqueue((unit, root, token) => Copying(unit, root, File.ReadAllBytes(existing.TargetPath!)));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.TrackId, Is.EqualTo(existing.TrackId));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ByteDuplicateThatOnlyTheProviderShows_GivesTheExistingTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var existing = await h.Safety.Publisher.PublishAsync(h.Safety.Share(h.Safety.Stage("Кукушка")));
        h.Files.ProviderOnly.Add(existing.TargetPath!);
        h.Files.TagWriter = (path, _) =>
        {
            File.AppendAllText(path, "tags");
            return true;
        };
        h.Engine.Scripts.Enqueue((unit, root, token) => Copying(unit, root, File.ReadAllBytes(existing.TargetPath!)));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        Assert.That((await h.JobAsync(id)).TrackId, Is.EqualTo(existing.TrackId));
        Assert.That(h.Safety.LibraryFiles(), Has.Count.EqualTo(1));
    }

    [Test]
    public void FilesOfTheCollection_AreLookedForTheWayTheAppReachesThem()
    {
        var path = Path.Combine(Path.GetTempPath(), "only-the-provider-shows.mp3");
        var files = new LocalDownloadFiles(Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalDownloadFiles>.Instance,
            new FaultyFileSystem { ProviderOnly = { path } });

        Assert.That((files.FileExists(path), files.CollectionFileExists(path)), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task NoFileAccess_WaitsAndPublishesAfterTheGrant()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Library.Storage.HasCollectionAccess = false;
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();
        var waiting = await h.JobAsync(id);
        h.Library.Storage.HasCollectionAccess = true;
        await h.Coordinator.RecheckAsync();
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(waiting.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That(waiting.Reason, Is.EqualTo(DownloadReason.FileAccessRequired));
            Assert.That(DownloadActions.For(waiting)[0], Is.EqualTo(DownloadAction.GrantAccess));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1), "the downloaded file is published without a second download");
        });
    }

    [Test]
    public async Task WifiOnlyOnMobileData_WaitsAndGoesOnWhenWifiIsBack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Network.IsUnmetered = false;
        var id = await h.EnqueueTrackAsync("v1", "Кукушка", wifiOnly: true);

        await h.RunAsync();
        var waiting = await h.JobAsync(id);
        h.Network.IsUnmetered = true;
        await h.Coordinator.RecheckAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(waiting.State, Is.EqualTo(DownloadState.WaitingForNetwork));
            Assert.That(waiting.Reason, Is.EqualTo(DownloadReason.WifiRequired));
            Assert.That(DownloadActions.For(waiting)[0], Is.EqualTo(DownloadAction.DownloadOverMobile));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That(h.Work.Scheduled[^1].Network, Is.EqualTo(DownloadNetwork.Unmetered));
        });
    }

    [Test]
    public async Task SeveralEqualCandidates_AskForAChoice()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Verifier.Probe = _ => new MediaProbe(true, 420_500);
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.UpdateAsync(id, j => j with
        {
            CandidatesJson = DownloadCandidates.Write([
                new DownloadCandidate("c1", "Кукушка", "Альбомная", "Opus 160", "YouTubeMusic", 400_000, "https://music.youtube.com/watch?v=c1"),
                new DownloadCandidate("c2", "Кукушка", "Концерт", "AAC 128", "YouTube", 420_000, "https://youtube.com/watch?v=c2"),
            ]),
        });

        await h.RunAsync();
        var waiting = await h.JobAsync(id);
        await h.Coordinator.ChooseAsync(id, DownloadCandidates.Read(waiting.CandidatesJson)[1]);
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(waiting.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That(waiting.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
            Assert.That(DownloadActions.SectionOf(waiting), Is.EqualTo(DownloadSection.NeedsAction));
            Assert.That(job.CandidateRef, Is.EqualTo("https://youtube.com/watch?v=c2"));
            Assert.That(job.ExpectedDurationMs, Is.EqualTo(420_000), "the chosen copy sets the length to check");
            Assert.That(YtDlpProtocol.Arguments(h.Engine.Units.Single(), "/s")[^1], Is.EqualTo("https://youtube.com/watch?v=c2"));
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        });
    }

    [Test]
    public async Task NoneFits_EndsWithAnErrorOfferingTheWishlist()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.NeedsChoice);

        await h.Coordinator.RejectCandidatesAsync(id);

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.NoMatchingCopy));
            Assert.That(DownloadActions.For(job)[0], Is.EqualTo(DownloadAction.AddToWishlist));
        });
    }

    [TestCase(CrashStep.Copying)]
    [TestCase(CrashStep.Copied)]
    [TestCase(CrashStep.Renamed)]
    [TestCase(CrashStep.Published)]
    public async Task ProcessKilledDuringPublication_GivesExactlyOneTrack(CrashStep step)
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Safety.Restart(new ThrowingCrashPoint(step switch
        {
            CrashStep.Copying => CrashSteps.Copying,
            CrashStep.Copied => CrashSteps.Copied,
            CrashStep.Renamed => CrashSteps.Renamed,
            _ => CrashSteps.Published,
        }));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        _ = h.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => h.Publishing.Crashed, "the crash");
        h.Runner.RequestStop(StopCause.System);

        // Android may start the coordinator while the previous process's publication is still in the journal.
        h.Safety.Restart();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.BuildRunner(token =>
        {
            waiting.TrySetResult();
            return h.Safety.Reconciler.Completion.WaitAsync(token);
        });
        h.Work.IsDownloadJobPending = true;
        var recovering = h.Coordinator.ReconcileAtStartAsync();
        if (step != CrashStep.Published)
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Publishing));
        }
        await h.Safety.Reconciler.ReconcileAsync(CancellationToken.None);
        await recovering;
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
            Assert.That(h.Safety.LibraryFiles(), Has.Count.EqualTo(1));
            Assert.That(job.TrackId, Is.EqualTo(h.Library.Read(c => c.Scalar<long>("SELECT id FROM track"))));
        });
    }

    public enum CrashStep
    {
        Copying,
        Copied,
        Renamed,
        Published,
    }

    [Test]
    public async Task StoppedAfterTheDownload_OnlyChecksAndPublishesOnTheNextRun()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var staged = AudioFiles.Tagged(Path.Combine(h.StagingOf(id), "v1.f251.mp3"), "Кукушка", "Кино");
        foreach (var trigger in new[] { DownloadTrigger.Start, DownloadTrigger.Resolved, DownloadTrigger.Downloaded })
        {
            await h.Store.ApplyAsync(id, trigger, update: j => j with { StagedFile = staged, StagingPath = h.StagingOf(id) });
        }

        h.Work.IsDownloadJobPending = true;
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Engine.Units, Is.Empty, "the file is not downloaded again");
            Assert.That(h.Verifier.Calls, Is.EqualTo(1));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task StagedFileLostBeforePublication_EndsWithLost()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        foreach (var trigger in new[] { DownloadTrigger.Start, DownloadTrigger.Resolved, DownloadTrigger.Downloaded, DownloadTrigger.Verified })
        {
            await h.Store.ApplyAsync(id, trigger);
        }

        await h.Store.UpdateAsync(id, j => j with { StagedFile = Path.Combine(h.StagingOf(id), "ready", "_", "01 - Кукушка.mp3") });
        h.Work.IsDownloadJobPending = true;

        await h.Coordinator.ReconcileAtStartAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.Lost));
            Assert.That(DownloadActions.For(job)[0], Is.EqualTo(DownloadAction.DownloadAgain));
        });
    }

    [TestCase(true, "Hold Me in Your Arms", "Hold Me in Your Arms")]
    [TestCase(false, "Hold Me in Your Arms", "Hold Me In Your Arms (Official Video) [4K Remaster]")]
    public async Task TitleOfTheSource_ReplacesTheTitleOnlyWhenTheAppDidNotMatchTheTrack(bool matched, string expectedTitle, string expectedIfNot)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var item = DownloadHarness.Item("a4DkPD97AB4", "Hold Me in Your Arms", album: "Hold Me in Your Arms") with
        {
            Artist = "Rick Astley",
            Link = new LinkMetadata(LinkType.Track, "Rick Astley", 1988, 1, Matched: matched),
        };
        var (id, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, item));
        h.Engine.Scripts.Enqueue((unit, root, token) => Retitled(unit, root, "251"));

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.Title, Is.EqualTo(matched ? expectedTitle : expectedIfNot));
            Assert.That(job.Album, Is.EqualTo("Hold Me in Your Arms"));
        });
    }

    private static async IAsyncEnumerable<EngineEvent> Retitled(DownloadUnit unit, string root, string format)
    {
        await Task.Yield();
        var events = FakeEngine.Track(unit, root, unit.Tracks[0], format).ToList();
        yield return new ItemStarted(format, "mp3", 4000, null, "MP3 128")
        {
            SourceId = unit.Tracks[0].SourceId,
            Title = "Hold Me In Your Arms (Official Video) [4K Remaster]",
            Artist = "Rick Astley",
        };
        foreach (var item in events.Skip(1))
            yield return item;
    }

    private static async IAsyncEnumerable<EngineEvent> Expiring(DownloadUnit unit, string root, string format)
    {
        await Task.Yield();
        var track = unit.Tracks[0];
        yield return new ItemStarted(format, "webm", 4_000_000, null, "Opus 160") { SourceId = track.SourceId };
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, track.SourceId + ".f" + format + ".webm.part"), new byte[1000]);
        yield return new ItemProgress(1000, 4_000_000, 100, null) { SourceId = track.SourceId };
        yield return new ItemFailed(EngineError.ExpiredLink, "http_403") { SourceId = track.SourceId };
    }

    private static async IAsyncEnumerable<EngineEvent> Checking(DownloadUnit unit, string root, string format, Action check,
        [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        var track = unit.Tracks[0];
        var events = FakeEngine.Track(unit, root, track, format).ToList();
        yield return events[0];
        check();
        foreach (var item in events.Skip(1))
        {
            token.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    private static async IAsyncEnumerable<EngineEvent> Failing(DownloadUnit unit, EngineError error, string code)
    {
        await Task.Yield();
        yield return new ItemFailed(error, code) { SourceId = unit.Tracks[0].SourceId };
    }

    private static async IAsyncEnumerable<EngineEvent> Copying(DownloadUnit unit, string root, byte[] bytes)
    {
        await Task.Yield();
        var track = unit.Tracks[0];
        var path = Path.Combine(root, track.SourceId + ".f140.mp3");
        yield return new ItemStarted("140", "mp3", bytes.Length, null, "MP3 128") { SourceId = track.SourceId };
        Directory.CreateDirectory(root);
        File.WriteAllBytes(path, bytes);
        yield return new ItemFinished(path, "140") { SourceId = track.SourceId };
    }
}
