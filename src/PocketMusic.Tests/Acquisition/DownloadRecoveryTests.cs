using System.Runtime.CompilerServices;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// Stops, cancels and restarts at the awkward moments of a download, the network while the executor runs, the identity of a
/// recording across sources and albums, and what the collection takes from a downloaded file.
/// </summary>
public sealed class DownloadRecoveryTests
{
    private const long Gigabyte = 1024L * 1024 * 1024;

    [Test]
    public async Task ClearedList_NewJobGetsAFreshId()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        await h.Coordinator.ClearDoneAsync();

        var second = await h.EnqueueTrackAsync("v2", "Звезда по имени Солнце");
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(second, Is.GreaterThan(first), "an ID is never handed out twice, so staging and journal rows stay apart");
            Assert.That((await h.JobAsync(second)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task StopBetweenNamingAndMove_FinishesTheMoveWithoutASecondCheck()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var stopped = false;
        h.Files.BeforeMove = (_, _) =>
        {
            if (!stopped)
            {
                stopped = true;
                h.Runner.RequestStop(StopCause.System);
                throw new OperationCanceledException("the process is killed");
            }
        };
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        var halfway = await h.JobAsync(id);

        // The process died there: the job still says «publishing» when it starts again.
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state = 'publishing' WHERE id = @id", ("@id", id)));
        h.BuildRunner();
        h.Work.IsDownloadJobPending = true;
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(halfway.StagedFrom, Is.Not.Null, "the original path is kept until the move is done");
            Assert.That(halfway.StagedFile, Does.Contain(Path.DirectorySeparatorChar + "ready" + Path.DirectorySeparatorChar));
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Verifier.Calls, Is.EqualTo(1), "a checked file is not checked again");
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1), "nothing is downloaded again");
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task CancelDuringTheCheck_PublishesNothingAndDeletesStaging()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Verifier.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var run = h.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => h.Verifier.Entered, "the check");

        await h.Coordinator.CancelAsync(id);
        h.Verifier.Gate.TrySetResult();
        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(h.Publishing.Requests, Is.Empty);
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
            Assert.That(h.Safety.TrackCount(), Is.Zero);
        });
    }

    [Test]
    public async Task CancelDuringPublication_IsRefusedAndTheTrackIsImported()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Publishing.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var run = h.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => h.Publishing.Entered, "the publication");

        await h.Coordinator.CancelAsync(id).WaitAsync(TimeSpan.FromSeconds(10));
        var during = await h.JobAsync(id);
        h.Publishing.Gate.TrySetResult();
        await h.WaitForStateAsync(id, DownloadState.Imported);
        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(during.State, Is.EqualTo(DownloadState.Publishing), "the commit point was passed");
            Assert.That(DownloadActions.For(during), Is.Empty);
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task StopWhilePinningTheVersion_LeavesTheAlbumQueued()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Engine.PinGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var run = h.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => h.Engine.Pins > 0, "the pin");

        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        var stopped = await h.ChildrenAsync(root);
        h.Engine.PinGate = null;
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(stopped.Select(c => c.State), Is.All.EqualTo(DownloadState.Queued), "no track is left in a working state");
            Assert.That((await h.ChildrenAsync(root)).Select(c => c.State), Is.All.EqualTo(DownloadState.Imported));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task StopWhileWaitingToRetry_IsASystemStop()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Runner = new DownloadRunner(h.Store, h.Engine, h.Verifier, h.Publishing, h.Library.Storage, h.Network, h.Files, h.Safety.Directories,
            h.Library.Log.For<DownloadRunner>(), DownloadHarness.Fast with { RetryDelay = TimeSpan.FromMinutes(10) });
        h.Engine.Scripts.Enqueue((unit, _, _) => Failing(unit));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var run = h.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => h.Engine.Units.Count > 0, "the first attempt");
        await Task.Delay(100);

        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(job.StopKind, Is.EqualTo(StopKind.SystemStopped));
        });
    }

    [Test]
    public async Task FailedTracksOfOneAlbum_WaitForTheirRetryTogether()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var pause = TimeSpan.FromMinutes(1);
        var time = new PauseClock(h.Library.Time, pause);
        var store = new DownloadJobStore(h.Library.Writer, time, h.Library.Log.For<DownloadJobStore>());
        var runner = new DownloadRunner(store, h.Engine, h.Verifier, h.Publishing, h.Library.Storage, h.Network, h.Files, h.Safety.Directories,
            h.Library.Log.For<DownloadRunner>(), DownloadHarness.Fast with { RetryDelay = pause });
        h.Engine.Scripts.Enqueue((unit, _, _) => FailingAll(unit));
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("list", "Группа крови", "Кукушка", "Звезда", "Война"));
        var run = runner.RunAsync();
        await time.Started.WaitAsync(TimeSpan.FromSeconds(20));

        // One pause is enough for all of them.
        h.Library.Time.Advance(pause);

        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That((await h.ChildrenAsync(root)).Select(c => (c.State, c.Attempt)), Is.All.EqualTo((DownloadState.Imported, 2)));
        Assert.That(h.Engine.Units.Select(u => u.Tracks.Count), Is.EqualTo(new[] { 3, 3 }));
        Assert.That(time.Pauses, Is.EqualTo(1));

        static async IAsyncEnumerable<EngineEvent> FailingAll(DownloadUnit unit)
        {
            await Task.Yield();
            foreach (var track in unit.Tracks)
                yield return new ItemFailed(EngineError.Transient, "timeout") { Index = track.ItemIndex, SourceId = track.SourceId };
        }
    }

    // Tells when a pause of the given length was put on the clock.
    private sealed class PauseClock(TimeProvider inner, TimeSpan pause) : TimeProvider
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pauses;

        public Task Started => _started.Task;

        public int Pauses => _pauses;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime == pause)
            {
                Interlocked.Increment(ref _pauses);
                _started.TrySetResult();
            }

            return timer;
        }
    }

    [Test]
    public async Task AProcessThatDiedLeavesTheTracksOfItsAlbumInFewSteps()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("list", "Сборник", [.. Enumerable.Range(1, 40).Select(i => "Песня " + i)]));
        for (var attempt = 0; attempt < DownloadHarness.Fast.MaxAttempts; attempt++)
            h.Engine.Scripts.Enqueue((_, _, _) => Dying());
        var changes = 0;
        h.Store.Changed += () => Interlocked.Increment(ref changes);

        await h.RunAsync();

        Assert.That((await h.ChildrenAsync(root)).Select(c => (c.State, c.ErrorDetail)), Is.All.EqualTo((DownloadState.Failed, "exit_137")));
        Assert.That(changes, Is.LessThan(20), "one write for the start of a process and one for its end");

        static async IAsyncEnumerable<EngineEvent> Dying()
        {
            await Task.Yield();
            if (DateTime.UtcNow.Year > 0)
                throw new EngineFailedException(EngineError.Other, "exit_137");
            yield break;
        }
    }

    [TestCase(EngineError.Blocked, "outbound_blocked", DownloadReason.Blocked)]
    [TestCase(EngineError.PeerUnavailable, "peer_unavailable", DownloadReason.ChoiceRequired)]
    [TestCase(EngineError.SoulseekConnectionLost, "connection_lost", DownloadReason.ConnectionLost)]
    public async Task TheTracksOneProcessFailedAreWrittenInFewSteps(EngineError error, string code, DownloadReason reason)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("list", "Сборник", [.. Enumerable.Range(1, 40).Select(i => "Песня " + i)]));
        for (var attempt = 0; attempt < DownloadHarness.Fast.MaxAttempts; attempt++)
            h.Engine.Scripts.Enqueue((unit, _, _) => Dying(unit));
        var changes = 0;
        h.Store.Changed += () => Interlocked.Increment(ref changes);

        await h.RunAsync();

        var tracks = await h.ChildrenAsync(root);
        Assert.That(tracks.Select(c => (c.Reason, c.ErrorDetail, c.Speed)), Is.All.EqualTo((reason, code, (long?)null)));
        if (error != EngineError.SoulseekConnectionLost)
            Assert.That(tracks.Select(c => (c.StagedFile, c.BytesDone)), Is.All.EqualTo(((string?)null, 0L)), "nothing of the refused bytes is used again");
        Assert.That(changes, Is.LessThan(30), "the tracks are written together");

        async IAsyncEnumerable<EngineEvent> Dying(DownloadUnit unit)
        {
            await Task.Yield();
            yield return new ItemStarted("251", "webm", 4_000_000, null, "Opus 160") { Index = 1, SourceId = unit.Tracks[0].SourceId };
            yield return new ItemProgress(1000, 4_000_000, 1000, null) { Index = 1, SourceId = unit.Tracks[0].SourceId };
            if (DateTime.UtcNow.Year > 0)
                throw new EngineFailedException(error, code);
            yield break;
        }
    }

    [Test]
    public async Task AStopOfTheOwnerThatWasWrittenInPartIsWrittenForTheRestAtTheNextLook()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var active = await h.EnqueueTrackAsync("v1", "Кукушка");
        var queued = await h.EnqueueTrackAsync("v2", "Звезда");
        await h.Store.ApplyAsync(active, DownloadTrigger.Start);
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            $"CREATE TEMP TRIGGER full BEFORE UPDATE OF state ON download_job WHEN new.id={queued} BEGIN SELECT RAISE(ABORT, 'full'); END"));
        Assert.That(h.Coordinator.ReconcileAtStartAsync, Throws.InstanceOf<Microsoft.Data.Sqlite.SqliteException>());
        Assert.That((await h.JobAsync(active)).State, Is.EqualTo(DownloadState.Paused));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER full"));
        // What the owner asks for in between is no part of what they stopped.
        var asked = await h.EnqueueTrackAsync("v3", "Война");

        await h.Coordinator.RecheckAsync();

        var job = await h.JobAsync(queued);
        Assert.That((job.State, job.StopKind), Is.EqualTo((DownloadState.Paused, StopKind.UserStop)));
        Assert.That((await h.JobAsync(asked)).State, Is.EqualTo(DownloadState.Queued));
    }

    [Test]
    public async Task ProcessThatBreaksWhileAFileIsChecked_KeepsTheFile()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Verifier.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Engine.Scripts.Enqueue((unit, root, _) => Breaking(unit, root));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var run = h.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => h.Verifier.Entered, "the check of the file");
        // The error of the process has reached the executor, which waits for the check before it judges the track.
        await DownloadHarness.WaitUntilAsync(() => h.Library.Log.Entries.Any(e => e.Message.StartsWith("A download process broke", StringComparison.Ordinal)),
            "the executor to hear of the broken process");
        h.Verifier.Gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Attempt), Is.EqualTo((DownloadState.Imported, 1)));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
        });

        static async IAsyncEnumerable<EngineEvent> Breaking(DownloadUnit unit, string root)
        {
            await Task.Yield();
            foreach (var item in FakeEngine.Track(unit, root, unit.Tracks[0], "251"))
                yield return item;
            throw new IOException("The pipe is broken.");
        }
    }

    [Test]
    public async Task StartThatFailed_IsMadeAgain()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Work.Asked = () => throw new IOException("The disk is full.");
        Assert.That(h.Coordinator.ReconcileAtStartAsync, Throws.InstanceOf<IOException>());
        h.Work.Asked = null;

        await h.Coordinator.RecheckAsync();

        Assert.That(h.Work.Scheduled, Has.Count.EqualTo(1));
        await h.RunAsync();
        Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task RetryOfACancelledTrack_KeepsItsCover()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("list", "Группа крови", "Кукушка", "Звезда"));
        var track = (await h.ChildrenAsync(root))[0];
        await h.Store.UpdateAsync(track.Id, j => j with { Artwork = new DownloadArtwork("YouTubeMusic", "album") });
        await h.Coordinator.CancelAsync(root);

        await h.Coordinator.RetryAsync(root);

        var again = (await h.ChildrenAsync(root))[0];
        Assert.That((again.State, again.Artwork?.AlbumId), Is.EqualTo((DownloadState.Queued, "album")));
    }

    [Test]
    public async Task RunRequestedRightAfterAStop_DownloadsTheQueue()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var first = h.Runner.RunAsync();
        h.Runner.RequestStop(StopCause.System);

        await h.RunAsync();
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task WifiOnlyOnMobileData_IsShownWaitingAtOnceAndScheduledForWifi()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Network.IsUnmetered = false;

        var id = await h.Coordinator.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v1", "Кукушка"), WifiOnly: true));
        h.Network.IsConnected = false;
        var offline = await h.Coordinator.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v2", "Звезда")));

        var job = await h.JobAsync(id);
        Assert.Multiple(async () =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForNetwork, DownloadReason.WifiRequired)));
            Assert.That(h.Work.Scheduled[0].Network, Is.EqualTo(DownloadNetwork.Unmetered));
            Assert.That((await h.JobAsync(offline)).Reason, Is.EqualTo(DownloadReason.NoNetwork));
        });
    }

    [Test]
    public async Task NetworkLostDuringTheTransfer_WaitsAndContinuesWhenItIsBack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var run = h.Runner.RunAsync();
        await h.WaitForStateAsync(id, DownloadState.Downloading);

        h.Network.IsConnected = false;
        h.Network.Raise();
        await h.WaitForStateAsync(id, DownloadState.WaitingForNetwork);
        var waiting = await h.JobAsync(id);
        var alive = h.Runner.IsRunning;
        h.Network.IsConnected = true;
        h.Network.Raise();
        await h.WaitForStateAsync(id, DownloadState.Imported);
        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(waiting.Reason, Is.EqualTo(DownloadReason.NoNetwork));
            Assert.That(alive, Is.True, "the executor waits for the network instead of ending");
            Assert.That(h.Engine.Units, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task FirstRecheckAfterTheSystemDroppedTheJob_StopsEverythingForTheOwner()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var active = await h.EnqueueTrackAsync("v1", "Кукушка");
        var queued = await h.EnqueueTrackAsync("v2", "Звезда");
        await h.Store.ApplyAsync(active, DownloadTrigger.Start);
        await h.Store.ApplyAsync(active, DownloadTrigger.Resolved);
        h.BuildRunner();
        h.Work.IsDownloadJobPending = false;

        await h.Coordinator.RecheckAsync();

        Assert.Multiple(async () =>
        {
            foreach (var id in new[] { active, queued })
            {
                var job = await h.JobAsync(id);
                Assert.That(job.State, Is.EqualTo(DownloadState.Paused), $"job {id}");
                Assert.That(job.StopKind, Is.EqualTo(StopKind.UserStop), $"job {id}");
            }

            Assert.That(h.Work.Scheduled, Is.Empty);
        });
    }

    [Test]
    public async Task PausedJob_KeepsItsExtractorVersionAfterAnUpdate()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var run = h.Runner.RunAsync();
        await h.WaitForStateAsync(id, DownloadState.Downloading);

        await h.Coordinator.PauseAsync(id);
        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        h.Engine.ActiveVersion = "2026.12.01";
        await h.Coordinator.ResumeAsync(id);
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Engine.Versions, Is.All.EqualTo("2026.11.01"));
            Assert.That(job.EngineVersion, Is.EqualTo("2026.11.01"));
        });
    }

    [Test]
    public async Task LinkIsExpandedOnce()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var link = new DownloadItem("YouTubeMusic", null, "https://music.youtube.com/playlist?list=L", "Ссылка", null, null);
        var (id, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Link, link));
        var album = link with { Title = "Группа крови", Artist = "Кино", Album = "Группа крови" };
        IReadOnlyList<DownloadItem> tracks = [DownloadHarness.Item("a1", "Раз", 1, "Группа крови"), DownloadHarness.Item("a2", "Два", 2, "Группа крови")];
        var (cancelled, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Link, link with { Url = "https://music.youtube.com/playlist?list=M" }));
        await h.Store.ApplyAsync(cancelled, DownloadTrigger.Cancel);

        var first = await h.Store.ExpandAsync(id, DownloadKind.Album, album, tracks);
        var again = await h.Store.ExpandAsync(id, DownloadKind.Album, album, tracks);
        var afterCancel = await h.Store.ExpandAsync(cancelled, DownloadKind.Album, album, tracks);

        Assert.Multiple(async () =>
        {
            Assert.That((first, again, afterCancel), Is.EqualTo((true, false, false)));
            Assert.That(await h.ChildrenAsync(id), Has.Count.EqualTo(2));
            Assert.That(await h.ChildrenAsync(cancelled), Is.Empty);
        });
    }

    [Test]
    public async Task UntaggedIdenticalFileInTheCollection_IsThatTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var shared = AudioFiles.Copy("plain.mp3", Path.Combine(h.Safety.Directories.StagingDirectory, "share", "plain.mp3"));
        var bytes = File.ReadAllBytes(shared);
        var existing = await h.Safety.Publisher.PublishAsync(h.Safety.Share(shared));
        h.Engine.Scripts.Enqueue((unit, root, _) => Copying(unit, root, bytes));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();

        var again = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(async () =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.TrackId, Is.EqualTo(existing.TrackId));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(1));
            Assert.That(h.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'download' AND source_id = 'YouTubeMusic:v1'"), Is.EqualTo(1));
            Assert.That((await h.JobAsync(again)).Reason, Is.EqualTo(DownloadReason.AlreadyInCollection));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task TagsThatCannotBeWritten_AreTakenFromTheJob()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Files.TagWriter = (_, _) => false;
        h.Engine.Scripts.Enqueue((unit, root, _) => Copying(unit, root, File.ReadAllBytes(AudioFiles.Fixture("plain.mp3"))));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT title FROM recording")), Is.EqualTo("Кукушка"));
            Assert.That(h.Library.Read(c => c.Scalar<string>(
                "SELECT a.name FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id WHERE ra.role = 'primary'")), Is.EqualTo("Кино"));
        });
    }

    [Test]
    public async Task ContainerTheCollectionDoesNotTake_IsAnErrorOfTheDownload()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Engine.Scripts.Enqueue((unit, root, _) => Copying(unit, root, File.ReadAllBytes(AudioFiles.Fixture("pcm.wav")), "wav"));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.Other), "the file passed the check");
            Assert.That(job.ErrorDetail, Is.EqualTo("container_" + PublishCodes.Unsupported));
            Assert.That(h.Safety.TrackCount(), Is.Zero);
        });
    }

    [Test]
    public async Task ChosenCopyOfAnAlbumTrack_IsDownloadedFromItsOwnSource()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var second = (await h.ChildrenAsync(root))[1];
        await h.Store.ApplyAsync(second.Id, DownloadTrigger.NeedsChoice);

        await h.Coordinator.ChooseAsync(second.Id, new DownloadCandidate("YouTube:c2", "Два", "Концерт", "AAC 128", "YouTube", null, "https://youtube.com/watch?v=c2"));
        await h.RunAsync();

        var job = await h.JobAsync(second.Id);
        var own = h.Engine.Units.Single(u => u.Tracks.Any(t => t.Id == second.Id));
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(own.IsPlaylist, Is.False);
            Assert.That(YtDlpProtocol.Arguments(own, "/s")[^1], Is.EqualTo("https://youtube.com/watch?v=c2"));
            Assert.That((job.Source, job.SourceId), Is.EqualTo(("YouTube", "c2")));
            Assert.That(h.Library.Count("SELECT COUNT(*) FROM provenance WHERE source_id = 'YouTube:c2'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PlaylistChangedSinceItWasRead_TrackIsResolvedOnItsOwn()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        h.Engine.Scripts.Enqueue((unit, folder, token) => Shifted(unit, folder, token));

        await h.RunAsync();

        var children = await h.ChildrenAsync(root);
        Assert.Multiple(() =>
        {
            Assert.That(children.Select(c => c.State), Is.All.EqualTo(DownloadState.Imported));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(2));
            Assert.That(h.Engine.Units[1].IsPlaylist, Is.False, "the moved track is fetched by its own address");
            Assert.That(h.Engine.Units[1].Tracks.Single().Id, Is.EqualTo(children[0].Id));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(2));
        });

        static async IAsyncEnumerable<EngineEvent> Shifted(DownloadUnit unit, string root, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            // Something else stands at the first position now; the second is still the planned recording.
            yield return new ItemStarted("251", "mp3", 4000, null, "MP3 128") { Index = 1, SourceId = "inserted" };
            foreach (var item in FakeEngine.Track(unit, root, unit.Tracks[1], "251"))
            {
                token.ThrowIfCancellationRequested();
                yield return item;
            }
        }
    }

    [Test]
    public async Task ChoiceAfterAFailedCheck_DownloadsTheChosenCopy()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.VerificationFailed);

        await h.Coordinator.ChooseAsync(id, new DownloadCandidate("c2", "Кукушка", null, null, "YouTube", null, "https://youtube.com/watch?v=c2"));
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(job.CandidateRef, Is.EqualTo("https://youtube.com/watch?v=c2"));
            Assert.That(job.Attempt, Is.EqualTo(1), "the owner's choice starts the count again");
        });
    }

    [Test]
    public async Task SignedIn_ContinuesTheJobsOfThatSource()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.SignInRequired);

        await h.Coordinator.SignedInAsync("YouTube");
        var other = await h.JobAsync(id);
        await h.Coordinator.SignedInAsync("YouTubeMusic");

        Assert.Multiple(async () =>
        {
            Assert.That(other.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That(h.Work.Scheduled, Is.Not.Empty);
        });
    }

    [Test]
    public async Task CollectionVolumeFillsDuringTheTransfer_StopsForSpace()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var collectionFull = false;
        h.Files.Free = path => collectionFull && path == h.Library.Storage.CollectionRoot ? 1024 : 50 * Gigabyte;
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless("251", () => collectionFull = true));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.LowSpace)));
            Assert.That(File.Exists(h.PartOf(id, "v1")), Is.True, "the partial file is kept");
        });
    }

    [Test]
    public async Task StagedFileLargerThanTheFreeSpace_StaysWaiting()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        var staged = AudioFiles.Tagged(Path.Combine(h.StagingOf(id), "v1.f251.mp3"), "Кукушка", "Кино");
        await h.Store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.LowSpace,
            j => j with { StagedFile = staged, StagingPath = h.StagingOf(id), BytesTotal = 1 });
        var size = new FileInfo(staged).Length;
        h.Files.Free = _ => SpacePolicy.MinimumReserve + size / 2;

        await h.Coordinator.RecheckAsync();
        var tooSmall = await h.JobAsync(id);
        h.Files.Free = _ => 50 * Gigabyte;
        await h.Coordinator.RecheckAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(tooSmall.State, Is.EqualTo(DownloadState.WaitingForUser), "the real size of the file decides");
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
        });
    }

    [Test]
    public async Task RetryAlbumAfterCancelledTracks_DownloadsThemAsNewAttempts()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два", "Три"));
        var cancelled = (await h.ChildrenAsync(root))[1];
        await h.Coordinator.CancelAsync(cancelled.Id);
        await h.RunAsync();
        var partial = await h.JobAsync(root);

        await h.Coordinator.RetryAsync(root);
        await h.RunAsync();

        var children = await h.ChildrenAsync(root);
        Assert.Multiple(async () =>
        {
            Assert.That((partial.State, partial.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.PartialAlbum)));
            Assert.That(children, Has.Count.EqualTo(3), "the cancelled row is replaced, not listed twice");
            Assert.That(children.Select(c => c.State), Is.All.EqualTo(DownloadState.Imported));
            Assert.That(children.Select(c => c.Id), Does.Not.Contain(cancelled.Id));
            Assert.That(h.Library.Count($"SELECT COUNT(*) FROM download_job WHERE id = {cancelled.Id} AND superseded = 1"), Is.EqualTo(1));
            Assert.That(await h.JobAsync(root), Has.Property(nameof(DownloadJob.Reason)).EqualTo(DownloadReason.None));
            Assert.That(h.Safety.TrackCount(), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task OtherFormatAfterAnExpiredLink_CountsTheBytesAgain()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var seen = new List<(long Done, long? Total)>();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue((unit, root, _) => Expiring(unit, root));
        h.Engine.Scripts.Enqueue((unit, root, token) => Watching(unit, root, async () => seen.Add(await Bytes(id))));

        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(seen.Single(), Is.EqualTo((0L, (long?)4000)), "the new format starts from zero with its own size");
        });

        async Task<(long, long?)> Bytes(long job)
        {
            var current = await h.JobAsync(job);
            return (current.BytesDone, current.BytesTotal);
        }

        static async IAsyncEnumerable<EngineEvent> Expiring(DownloadUnit unit, string root)
        {
            await Task.Yield();
            var track = unit.Tracks[0];
            Directory.CreateDirectory(root);
            yield return new ItemStarted("251", "webm", 4_000_000, null, "Opus 160") { SourceId = track.SourceId };
            File.WriteAllBytes(Path.Combine(root, track.SourceId + ".f251.webm.part"), new byte[1000]);
            yield return new ItemProgress(1000, 4_000_000, 100, null) { SourceId = track.SourceId };
            yield return new ItemFailed(EngineError.ExpiredLink, "http_403") { SourceId = track.SourceId };
        }

        static async IAsyncEnumerable<EngineEvent> Watching(DownloadUnit unit, string root, Func<Task> check)
        {
            await Task.Yield();
            var events = FakeEngine.Track(unit, root, unit.Tracks[0], "140").ToList();
            yield return events[0];
            await Task.Delay(50);
            await check();
            foreach (var item in events.Skip(1))
            {
                yield return item;
            }
        }
    }

    private static async IAsyncEnumerable<EngineEvent> Failing(DownloadUnit unit)
    {
        await Task.Yield();
        yield return new ItemFailed(EngineError.Transient, "timeout") { SourceId = unit.Tracks[0].SourceId };
    }

    private static async IAsyncEnumerable<EngineEvent> Copying(DownloadUnit unit, string root, byte[] bytes, string extension = "mp3")
    {
        await Task.Yield();
        var track = unit.Tracks[0];
        var path = Path.Combine(root, track.SourceId + ".f140." + extension);
        yield return new ItemStarted("140", extension, bytes.Length, null, "MP3 128") { SourceId = track.SourceId };
        Directory.CreateDirectory(root);
        File.WriteAllBytes(path, bytes);
        yield return new ItemFinished(path, "140") { SourceId = track.SourceId };
    }
}
