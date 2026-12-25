using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Settings;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// ♥ and «Скачать» of a track outside the collection.
/// </summary>
public sealed class NetworkTrackKeepTests
{
    private const string Id = "YouTubeMusic:abc";

    [Test]
    public async Task ATrackHeardToTheEndIsTakenFromTheCacheAndCheckedLikeAnyDownload()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[Id] = rig.Whole();
        (long From, long To)? adopted = null;
        rig.Harness.Store.NetworkTrackAdopted += (from, to) => adopted = (from, to);

        await rig.Favorites.AddAsync(rig.Track, "now_playing");
        Assert.That(rig.Favorites.IsTrackFavorite(rig.Track), Is.True, "at once");
        await rig.Keeper.Pending;

        // Also without a network: nothing is received.
        rig.Harness.Network.IsConnected = false;
        await rig.Harness.RunAsync();
        await rig.Keeper.Pending;

        var job = (await rig.Harness.Store.GetAllAsync()).Single();
        Assert.That((job.State, job.ProvenanceId), Is.EqualTo((DownloadState.Imported, Id)));
        Assert.That(rig.Harness.Engine.Units, Is.Empty, "no stream was downloaded");
        Assert.That(rig.Harness.Verifier.Calls, Is.EqualTo(1));
        Assert.That(rig.Harness.Files.Tagged, Has.Count.EqualTo(1));
        Assert.That(rig.Harness.Safety.TrackCount(), Is.EqualTo(1));
        Assert.That(adopted, Is.EqualTo((rig.Track, job.TrackId!.Value)));
        Assert.That(rig.Favorites.IsTrackFavorite(job.TrackId.Value), Is.True);
        Assert.That(rig.Harness.Library.Count("SELECT owned_track_id FROM network_track"), Is.EqualTo(job.TrackId));
    }

    [Test]
    public async Task ATrackThatIsHereDoesNotWaitForWifi()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Harness.Coordinator.SetWifiOnlyAsync(true);
        rig.Harness.Network.IsUnmetered = false;
        rig.Cache.Tracks[Id] = rig.Whole();

        var id = (await rig.Keeper.KeepAsync(rig.Track))!.Value;

        Assert.That((await rig.Harness.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
        Assert.That((rig.Harness.Work.LocalScheduled, rig.Harness.Work.Scheduled.Count), Is.EqualTo((1, 0)), "nothing is transferred");
        await rig.Harness.RunAsync();
        Assert.That((await rig.Harness.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task WithoutANetworkTheFileIsSavedAtOnceAndFinishedByAJobThatWaitsForNone()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Harness.Network.IsConnected = false;
        rig.Cache.Tracks[Id] = rig.Whole();
        var other = await rig.Harness.EnqueueTrackAsync("other", "Другая");
        var asked = rig.Harness.Work.Scheduled.Count;

        var id = (await rig.Keeper.KeepAsync(rig.Track))!.Value;
        var staged = (await rig.Harness.JobAsync(id)).StagedFile;
        Assert.That(staged, Is.Not.Null.And.EndsWith(".mp3"));
        Assert.That(File.Exists(staged), Is.True);
        Assert.That((rig.Harness.Work.LocalScheduled, rig.Harness.Work.Scheduled.Count), Is.EqualTo((1, asked + 1)), "the other download has its own job for the network");

        // Another track has pushed it out of the cache before the system runs the job.
        rig.Cache.Tracks.Clear();
        await rig.Harness.Runner.RunAsync(scope: DownloadScope.Local).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That((await rig.Harness.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.Harness.Engine.Units, Is.Empty);
        Assert.That((await rig.Harness.JobAsync(other)).State, Is.EqualTo(DownloadState.WaitingForNetwork), "the job without a network neither runs it nor waits for it");
    }

    [Test]
    public async Task ACachedStreamThatCannotBeTakenWaitsForTheNetworkLikeAnyDownload()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Harness.Network.IsConnected = false;
        // Whole for the cache, but no container the app knows.
        rig.Cache.Tracks[Id] = (new byte[100], 100);
        var id = (await rig.Keeper.KeepAsync(rig.Track))!.Value;

        await rig.Harness.RunAsync();
        Assert.That((await rig.Harness.JobAsync(id)).State, Is.EqualTo(DownloadState.WaitingForNetwork));
        Assert.That(rig.Harness.Engine.Units, Is.Empty);

        rig.Harness.Network.IsConnected = true;
        await rig.Harness.Coordinator.RecheckAsync();
        await rig.Harness.RunAsync();
        Assert.That((await rig.Harness.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.Harness.Engine.Units, Has.Count.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ACopyThatCannotBeTakenIsPlannedForTheNetworkWhileTheAppIsOnTheScreen(bool wish)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[Id] = (new byte[100], 100);

        if (wish)
        {
            var wishes = new WishlistStore(rig.Harness.Library.Writer, rig.Harness.Library.Time);
            await wishes.AddAsync(new WishlistItem(0, "YouTubeMusic", "abc", null, "Кукушка", "Кино", null, 200_000, default));
            await rig.Harness.Coordinator.EnqueueWishlistAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("abc", "Кукушка")),
                (await wishes.ListAsync()).Single().Id);
        }
        else
            await rig.Keeper.KeepAsync(rig.Track);

        Assert.That((rig.Harness.Work.LocalScheduled, rig.Harness.Work.Scheduled.Count), Is.EqualTo((0, 1)),
            "the system takes the job for the network only from the screen");
    }

    [Test]
    public async Task TheJobWithoutANetworkLeavesACopyItCannotTakeToTheOrdinaryOne()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[Id] = (new byte[100], 100);
        var id = (await rig.Keeper.KeepAsync(rig.Track))!.Value;
        // The next process does not know yet that the copy is no use.
        rig.Rebuild();
        rig.Harness.Work.Scheduled.Clear();
        await rig.Harness.Coordinator.ScheduleAsync();
        Assert.That((rig.Harness.Work.LocalScheduled, rig.Harness.Work.Scheduled.Count), Is.EqualTo((1, 0)));

        await rig.Harness.Runner.RunAsync(scope: DownloadScope.Local).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(rig.Harness.Engine.Units, Is.Empty, "nothing is received without the job for the network");
        Assert.That((await rig.Harness.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
        Assert.That(rig.Harness.Work.Scheduled, Has.Count.EqualTo(1));

        rig.Harness.Engine.Scripts.Enqueue((_, _, _) => Failing());
        await rig.Harness.RunAsync();
        Assert.That((await rig.Harness.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.Harness.Engine.Units, Has.Count.EqualTo(2));

        static async IAsyncEnumerable<EngineEvent> Failing()
        {
            await Task.Yield();
            yield return new ItemFailed(EngineError.Transient, "timeout");
        }
    }

    [Test]
    public async Task ACopyThatCouldNotBeTakenCountsForItsJobOnly()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Harness.Network.IsConnected = false;
        rig.Cache.Tracks[Id] = (new byte[100], 100);
        var first = (await rig.Keeper.KeepAsync(rig.Track))!.Value;
        await rig.Harness.RunAsync();
        Assert.That((await rig.Harness.JobAsync(first)).State, Is.EqualTo(DownloadState.WaitingForNetwork));
        await rig.Harness.Coordinator.CancelAsync(first);

        // Heard again to the end: the cache has a good copy now.
        rig.Cache.Tracks[Id] = rig.Whole();
        var second = (await rig.Keeper.KeepAsync(rig.Track))!.Value;
        await rig.Harness.RunAsync();

        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That((await rig.Harness.JobAsync(second)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task AnAdoptionThatDidNotCommitIsToldToNobody()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.Harness.Store;
        var owned = await rig.Harness.EnqueueTrackAsync("own", "Своя");
        await rig.Harness.RunAsync();
        var track = (await rig.Harness.JobAsync(owned)).TrackId!.Value;
        var told = new List<(long From, long To)>();
        store.NetworkTrackAdopted += (from, to) => told.Add((from, to));
        var id = (await rig.Keeper.KeepAsync(rig.Track))!.Value;
        var other = await rig.Harness.EnqueueTrackAsync("other", "Другая");

        Assert.That(async () => await store.ApplyManyAsync([id, other], DownloadTrigger.AlreadyImported,
            update: j => j.Id == id ? j with { TrackId = track } : throw new InvalidOperationException("the disk is full")), Throws.InvalidOperationException);
        await store.UpdateAsync(other, j => j with { Speed = 1 });
        Assert.That(told, Is.Empty);
        Assert.That(rig.Harness.Library.Count("SELECT count(*) FROM network_track WHERE owned_track_id IS NOT NULL"), Is.Zero);

        await store.ApplyAsync(id, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = track });
        Assert.That(told, Is.EqualTo(new[] { (rig.Track, track) }));
    }

    [Test]
    public async Task AStoppedCopyLeavesNothingInStaging()
    {
        await using var rig = await Rig.CreateAsync();
        using var stop = new CancellationTokenSource();
        rig.Cache.Tracks[Id] = rig.Whole();
        rig.Cache.Copied = stop.Cancel;
        var folder = Directory.CreateTempSubdirectory("pm-copy").FullName;
        try
        {
            Assert.That(async () => await new NetworkTrackFiles(rig.Cache, NullLogger<NetworkTrackFiles>.Instance).TakeAsync(Id, folder, stop.Token),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(Directory.GetFiles(folder), Is.Empty);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Test]
    public async Task AnIdThatNamesAPathStaysInStaging([Values("YouTubeMusic:../victim", "YouTubeMusic:/victim", "YouTubeMusic:")] string id)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[id] = rig.Whole();
        var outside = Directory.CreateTempSubdirectory("pm-copy").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(outside, "staging")).FullName;
            var taken = (await new NetworkTrackFiles(rig.Cache, NullLogger<NetworkTrackFiles>.Instance).TakeAsync(id, folder, default))!;

            Assert.That((Path.GetDirectoryName(taken), NetworkTrackFiles.IsFromCache(taken)), Is.EqualTo((folder, true)));
            Assert.That(Directory.GetFiles(outside), Is.Empty);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Test]
    public async Task ACopyThatCannotGetItsNameLeavesNothingInStaging()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[Id] = rig.Whole();
        var files = new NetworkTrackFiles(rig.Cache, NullLogger<NetworkTrackFiles>.Instance);
        var folder = Directory.CreateTempSubdirectory("pm-copy").FullName;
        try
        {
            // A folder with something in it stands where the file should be.
            var taken = (await files.TakeAsync(Id, folder, default))!;
            File.Delete(taken);
            Directory.CreateDirectory(Path.Combine(taken, "inside"));

            Assert.That(await files.TakeAsync(Id, folder, default), Is.Null);
            Assert.That(Directory.GetFiles(folder), Is.Empty);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Test]
    public async Task ACopyThatIsStoppedEndsAsStoppedAlsoWhenItCannotBeDeleted()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[Id] = rig.Whole();
        using var stop = new CancellationTokenSource();
        var folder = Directory.CreateTempSubdirectory("pm-copy").FullName;
        rig.Cache.Copied = () =>
        {
            var part = Directory.GetFiles(folder).Single();
            File.Delete(part);
            Directory.CreateDirectory(Path.Combine(part, "inside"));
            stop.Cancel();
        };
        try
        {
            Assert.That(async () => await new NetworkTrackFiles(rig.Cache, NullLogger<NetworkTrackFiles>.Instance).TakeAsync(Id, folder, stop.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Test]
    public async Task APartOfATrackIsNoFileAndTheUsualDownloadRuns()
    {
        await using var rig = await Rig.CreateAsync();
        var whole = rig.Whole();
        rig.Cache.Tracks[Id] = (whole.Bytes[..100], whole.Length);

        var id = await rig.Keeper.KeepAsync(rig.Track);
        Assert.That(await rig.Keeper.KeepAsync(rig.Track), Is.EqualTo(id), "a second press adds nothing");
        await rig.Harness.RunAsync();

        Assert.That(rig.Harness.Engine.Units, Has.Count.EqualTo(1));
        Assert.That((await rig.Harness.JobAsync(id!.Value)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(await rig.Keeper.KeepAsync(rig.Track), Is.Null, "the collection has it now");
    }

    [Test]
    public async Task AFailedDownloadLeavesTheHeartOnTheNetworkTrack()
    {
        await using var rig = await Rig.CreateAsync();
        for (var i = 0; i < 10; i++)
        {
            rig.Harness.Engine.Scripts.Enqueue(Broken);
        }

        await rig.Favorites.AddAsync(rig.Track, "now_playing");
        await rig.Keeper.Pending;
        await rig.Harness.RunAsync();

        Assert.That((await rig.Harness.Store.GetAllAsync()).Single().State, Is.EqualTo(DownloadState.Failed));
        Assert.That(rig.Favorites.IsTrackFavorite(rig.Track), Is.True);
        Assert.That(rig.Harness.Library.Count("SELECT count(*) FROM network_track WHERE liked_at IS NOT NULL AND owned_track_id IS NULL"), Is.EqualTo(1));
        Assert.That((await rig.Harness.Store.OfNetworkTracksAsync([rig.Track]))[rig.Track].State, Is.EqualTo(DownloadState.Failed), "the row shows «Скачать» again");
    }

    [Test]
    public async Task ATrackThatHasPlayedTwiceStaysWithoutBeingReceivedAgain()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[Id] = rig.Whole();

        await rig.ListenAsync(120_000);
        await rig.ListenAsync(5_000);
        Assert.That(await rig.Harness.Store.GetAllAsync(), Is.Empty, "a skip is no second play");
        await rig.ListenAsync(130_000);
        await rig.Harness.RunAsync();

        var job = (await rig.Harness.Store.GetAllAsync()).Single();
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.Harness.Engine.Units, Is.Empty, "the stream was here");
        Assert.That(rig.Harness.Library.Count("SELECT play_count FROM listen_stats"), Is.EqualTo(2));
    }

    [Test]
    public async Task APartOfAStreamWaitsForTheRestAndIsNotDownloaded()
    {
        await using var rig = await Rig.CreateAsync();
        var (bytes, length) = rig.Whole();
        rig.Cache.Tracks[Id] = (bytes[..^1], length);

        await rig.ListenAsync(120_000);
        await rig.ListenAsync(120_000);
        Assert.That(await rig.Harness.Store.GetAllAsync(), Is.Empty);

        rig.Cache.Tracks[Id] = (bytes, length);
        Assert.That(await rig.Keeper.KeepReplayedAsync(), Is.EqualTo(1));
        Assert.That(await rig.Keeper.KeepReplayedAsync(), Is.Zero, "once");
    }

    [Test]
    public async Task NothingStaysByItselfWhenSwitchedOffRefusedOrInASessionThatDoesNotCount()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Tracks[Id] = rig.Whole();

        await rig.ListenAsync(120_000);
        await rig.ListenAsync(120_000, excluded: true);
        Assert.That(await rig.Harness.Store.GetAllAsync(), Is.Empty, "a listen that an earlier version left uncounted");

        await rig.Settings.SetAsync(NetworkTrackSettings.KeepRelistened, false);
        await rig.ListenAsync(120_000);
        Assert.That(await rig.Harness.Store.GetAllAsync(), Is.Empty, "switched off");

        await rig.Settings.SetAsync(NetworkTrackSettings.KeepRelistened, true);
        await rig.Harness.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE network_track SET refused = 1"));
        await rig.ListenAsync(120_000);
        Assert.That(await rig.Harness.Store.GetAllAsync(), Is.Empty, "«Никогда»");
    }

    private static async IAsyncEnumerable<EngineEvent> Broken(DownloadUnit unit, string root, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        yield return new ItemFailed(EngineError.Unavailable, "gone") { Index = unit.Tracks[0].ItemIndex, SourceId = unit.Tracks[0].SourceId };
    }

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(DownloadHarness harness, long track)
        {
            (Harness, Track) = (harness, track);
            Plays = new PlayEventRepository(harness.Library.Writer);
            Rebuild();
            Favorites = new FavoritesService(harness.Library.Writer, new ReactionSignalService(new FeedbackRepository(harness.Library.Writer), harness.Library.Time), harness.Library.Events);
            Keeper = new NetworkTrackKeeper(new NetworkTrackStore(harness.Library.Writer, harness.Library.Time), harness.Coordinator, harness.Library.Writer,
                NullLogger<NetworkTrackKeeper>.Instance, Favorites, harness.Store, Plays, Settings, Cache);
        }

        internal DownloadHarness Harness { get; }

        internal void Rebuild() => Harness.BuildRunner(cached: new NetworkTrackFiles(Cache, NullLogger<NetworkTrackFiles>.Instance));

        internal long Track { get; }

        internal FakeStreamCache Cache { get; } = new();

        internal FavoritesService Favorites { get; }

        internal PlayEventRepository Plays { get; }

        internal TestSettingsStore Settings { get; } = new();

        internal async Task ListenAsync(long playedMs, bool excluded = false)
        {
            var now = Harness.Library.Time.GetUtcNow().ToUnixTimeMilliseconds();
            var id = await Plays.InsertOpenAsync(new NewPlayEvent(Track, 0, "s", now, 0, 200_000, 0, "radio", null, "auto", EventRoute.Speaker, null, null));
            if (excluded)
                await Harness.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE play_event SET excluded = 1 WHERE id = @id", ("@id", id)));
            await Plays.CloseAsync(id, now + playedMs, playedMs, playedMs, PlayEndReason.SkipNext);
            await Keeper.Pending;
        }

        internal NetworkTrackKeeper Keeper { get; }

        internal static async Task<Rig> CreateAsync()
        {
            var harness = await DownloadHarness.CreateAsync();
            var track = await harness.Library.Writer.ExecuteAsync(c =>
            {
                NetworkTrackTable.Add(c, new PoolTrack(new RawResult(RawKind.Track, "YouTubeMusic", "abc", "Кукушка", ["Кино"], null, null, 1), "Кукушка", "Кино", "original", []),
                    NetworkTrackTable.ArtistNum(c, "Кино", null), 1);
                return -c.Scalar<long>("SELECT num FROM network_track");
            });
            var rig = new Rig(harness, track);
            await rig.Favorites.EnsureLoadedAsync();
            return rig;
        }

        internal (byte[] Bytes, long Length) Whole()
        {
            var path = AudioFiles.Tagged(Path.Combine(Harness.Library.Root, "stream.mp3"), "Кукушка", "Кино");
            var bytes = File.ReadAllBytes(path);
            return (bytes, bytes.Length);
        }

        public async ValueTask DisposeAsync()
        {
            Keeper.Dispose();
            Favorites.Dispose();
            await Harness.DisposeAsync();
        }
    }
}
