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
            harness.BuildRunner(cached: new NetworkTrackFiles(Cache, NullLogger<NetworkTrackFiles>.Instance));
            Favorites = new FavoritesService(harness.Library.Writer, new ReactionSignalService(new FeedbackRepository(harness.Library.Writer), harness.Library.Time), harness.Library.Events);
            Keeper = new NetworkTrackKeeper(new NetworkTrackStore(harness.Library.Writer, harness.Library.Time), harness.Coordinator, harness.Library.Writer,
                NullLogger<NetworkTrackKeeper>.Instance, Favorites, harness.Store);
        }

        internal DownloadHarness Harness { get; }

        internal long Track { get; }

        internal FakeStreamCache Cache { get; } = new();

        internal FavoritesService Favorites { get; }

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
