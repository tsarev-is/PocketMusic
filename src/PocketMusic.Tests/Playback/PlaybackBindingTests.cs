using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.NetworkTracks;
using PocketMusic.Tests.Podcasts;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// What the queue hears from the rest of the app: on the thread of the player, in order, and nothing after the end.
/// </summary>
public sealed class PlaybackBindingTests
{
    private static readonly PlaybackSnapshot Album = new(PlaybackQueue.Empty.Start(new(new("album"), [1, 2, 3], 0), new HashSet<long>(), false, 0), 0, false);

    private static RadioStation Station(int i) => new(RadioSource.RadioBrowser, $"uuid-{i}", $"Station {i}", $"http://s{i}.example:8000/live");

    [Test]
    public async Task Changes_WaitForTheThreadOfThePlayer_AndComeInTheirOrder()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Binding.Restore(Album, null, null);
        rig.Engine.StartRadio(Station(1));
        rig.Thread.Run();
        rig.Told.Clear();

        rig.Network.IsConnected = false;
        rig.Network.Raise();
        rig.Podcasts.Library.Events.Raise(new LibraryChange([2], LibraryChangeKind.Trashed));
        Assert.That(rig.Told, Is.Empty);

        rig.Thread.Run();
        Assert.That(rig.Told, Is.EqualTo(new[] { "NoNetwork, 3 tracks", "files", "NoNetwork, 2 tracks" }));
    }

    [Test]
    public async Task BeforeTheQueueIsBack_FilesAreNoNewsToIt()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Podcasts.Library.Events.Raise(new LibraryChange([2], LibraryChangeKind.Trashed));
        rig.Mount(false);
        rig.Mount(true);
        Assert.That(rig.Told, Has.None.EqualTo("files"));
    }

    [Test]
    public async Task TheFilesAreLookedForAgain_OnceWhenTheStorageIsBack()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Binding.Restore(Album, null, null);
        rig.Mount(false);
        Assert.That(rig.Told, Has.None.EqualTo("files"));
        rig.Mount(true);
        rig.Mount(true);
        rig.Binding.CheckAccess();
        Assert.That(rig.Told.Count(line => line == "files"), Is.EqualTo(1));
    }

    [Test]
    public async Task TheStationStops_WhenItsPermissionIsTakenBack()
    {
        await using var rig = await Rig.CreateAsync(rig => rig.Services.InternetRadio.SetAsync(true));
        rig.Engine.StartRadio(Station(1));
        await rig.Services.InternetRadio.SetAsync(false);
        Assert.That(rig.Engine.IsRadio, Is.True);
        rig.Thread.Run();
        Assert.That(rig.Engine.IsRadio, Is.False);
    }

    [Test]
    public async Task TheSoftFades_FollowTheirSetting()
    {
        await using var rig = await Rig.CreateAsync();
        var before = rig.Fader.Enabled;
        await rig.Settings.SetAsync(SettingsKeys.SoftFades, !before);
        rig.Thread.Run();
        Assert.That(rig.Fader.Enabled, Is.EqualTo(!before));
    }

    [Test]
    public async Task ATrackWhoseSoundWasDescribed_GetsItsNewMeasurements()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Engine.PlayContext(new(new("mix"), [1, -2], 0));
        rig.Binding.Restore(new PlaybackSnapshot(rig.Engine.State.Queue, 0), null, null);
        rig.Catalogue.Gains[-2] = new ReplayGainTags(-7, null, null, null);
        rig.Podcasts.Library.Events.RaiseSound([-2]);
        rig.Thread.Run();
        Assert.That(() => rig.Engine.Window.Items[1].Track.Gain?.TrackGain, Is.EqualTo(-7).After(5000, 20));
    }

    [Test]
    public async Task AfterTheEnd_NothingReachesTheQueue()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Binding.Restore(Album, null, null);
        rig.Engine.StartRadio(Station(1));
        await rig.Binding.Station;
        rig.Thread.Run();
        rig.Told.Clear();

        var read = new TaskCompletionSource<IReadOnlyList<RadioStation>>();
        var late = rig.Binding.ReadStationsAsync(() => read.Task);
        rig.Network.IsConnected = false;
        rig.Network.Raise();
        rig.Binding.Dispose();
        rig.Thread.Run();
        Assert.That(rig.Told, Is.Empty, "what was on its way is dropped");

        read.SetResult([Station(2)]);
        await late;
        rig.Network.Raise();
        rig.Podcasts.Library.Events.Raise(new LibraryChange([2], LibraryChangeKind.Trashed));
        rig.Podcasts.Library.Storage.RaiseChanged();
        rig.NetworkTracks.Lose("YouTubeMusic:1");
        await rig.Favorites.AddAsync(1, "tracks");
        await rig.Settings.SetAsync(SettingsKeys.Crossfade, 5);
        await rig.Stations.AddFavoriteAsync(Station(3));
        Assert.That(rig.Thread.IsIdle, Is.True, "nothing is followed any more");
        rig.Binding.Dispose();
    }

    [Test]
    public async Task AReadOfTheDownloadedEpisodesThatEndsLate_DoesNotReplaceANewerOne()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Podcasts.Refresh.SubscribeAsync(PodcastRig.Link);
        var episode = (await rig.Podcasts.Store.EpisodesAsync())[0];
        rig.Engine.StartEpisode(episode, restore: true);
        var older = new TaskCompletionSource<Dictionary<string, string>>();
        var late = rig.Binding.ReadEpisodesAsync(() => older.Task);
        await rig.Binding.ReadEpisodesAsync(() => Task.FromResult(new Dictionary<string, string> { [episode.Id] = "/here.mp3" }));
        older.SetResult([]);
        await late;
        rig.Thread.Run();
        Assert.That(rig.Engine.State.Episode?.FilePath, Is.EqualTo("/here.mp3"));
    }

    [Test]
    public async Task AReadOfTheFavouriteStationsThatEndsLate_DoesNotReplaceANewerOne()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Engine.StartRadio(Station(1));
        await rig.Binding.Station;
        rig.Thread.Run();
        var (older, newer) = (new TaskCompletionSource<IReadOnlyList<RadioStation>>(), new TaskCompletionSource<IReadOnlyList<RadioStation>>());
        var (late, last) = (rig.Binding.ReadStationsAsync(() => older.Task), rig.Binding.ReadStationsAsync(() => newer.Task));
        older.SetResult([Station(1), Station(3)]);
        await late;
        rig.Thread.Run();
        Assert.That(rig.Engine.State.Radio?.CanSkip, Is.False, "the list is being read again: this one is out of date");
        newer.SetResult([Station(1), Station(2)]);
        await last;
        rig.Thread.Run();

        rig.Engine.Next();
        Assert.That(rig.Player.Station, Is.EqualTo(Station(2)));
    }

    [Test]
    public async Task TheStationOfTheLastStart_ComesAfterItsFavourites_AndOnlyWithThePermission([Values] bool isAllowed)
    {
        await using var rig = await Rig.CreateAsync(async rig =>
        {
            await rig.Services.InternetRadio.SetAsync(isAllowed);
            await rig.Stations.AddFavoriteAsync(Station(2));
            await rig.Stations.PlayedAsync(Station(1));
        });

        var station = await rig.Binding.Station;
        rig.Thread.Run();
        rig.Binding.Restore(Album, null, station);
        var radio = rig.Engine.State.Radio;
        Assert.That((radio?.Station, radio?.Status, radio?.CanSkip),
            Is.EqualTo(isAllowed ? (Station(1), RadioStatus.Paused, true) : ((RadioStation?)null, (RadioStatus?)null, (bool?)null)));
        Assert.That(rig.Player.Station, Is.Null, "its stream is not opened by itself");
    }

    [Test]
    public async Task TheStationOfTheLastStart_DoesNotComeBack_WhenItsPermissionWasTakenBackMeanwhile()
    {
        await using var rig = await Rig.CreateAsync(async rig =>
        {
            await rig.Services.InternetRadio.SetAsync(true);
            await rig.Stations.PlayedAsync(Station(1));
        });
        var station = await rig.Binding.Station;
        Assert.That(station, Is.Not.Null);
        await rig.Services.InternetRadio.SetAsync(false);
        rig.Binding.Restore(Album, null, station);
        Assert.That(rig.Engine.IsRadio, Is.False);
    }

    /// <summary>
    /// The thread of the player: what is posted waits until the test runs it.
    /// </summary>
    private sealed class PlayerThread
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();

        public bool IsIdle => _posted.IsEmpty;

        public void Post(Action action) => _posted.Enqueue(action);

        public void Run()
        {
            while (_posted.TryDequeue(out var action))
                action();
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(PodcastRig podcasts)
        {
            Podcasts = podcasts;
            var library = podcasts.Library;
            Stations = new RadioStations(library.Writer, library.Time);
            NetworkTracks = new FakeNetworkPlayback(new FakeNetworkAccess());
            Engine = new PlaybackCoordinator(Player, Catalogue, null, new CoordinatorPlayback.MemorySnapshots(), library.Time,
                NullLogger<PlaybackCoordinator>.Instance) { Podcasts = podcasts.Store, Network = NetworkTracks };
            Fader = new SoftFader(library.Time, () => Player.IsPlaying, () => Player.WantsPlayback, _ => { });
            Engine.StateChanged += (_, state) => Tell($"{state.Radio?.Status}, {state.Queue.Entries.Length} tracks");
        }

        public PodcastRig Podcasts { get; }

        public ExternalServices Services => Podcasts.Services;

        public PlayerThread Thread { get; } = new();

        public CoordinatorPlayback.FakePlayer Player { get; } = new();

        public CoordinatorPlayback.FakeCatalogue Catalogue { get; } = new();

        public FakeNetwork Network { get; } = new();

        public FakeNetworkPlayback NetworkTracks { get; }

        public MemoryFavorites Favorites { get; } = new();

        public TestSettingsStore Settings { get; } = new();

        public RadioStations Stations { get; }

        public SoftFader Fader { get; }

        public PlaybackCoordinator Engine { get; }

        public PlaybackBinding Binding { get; private set; } = null!;

        // The states of the queue as they change, and «files» when the host is told of changed files.
        public List<string> Told { get; } = [];

        public static async Task<Rig> CreateAsync(Func<Rig, Task>? before = null)
        {
            var rig = new Rig(await PodcastRig.CreateAsync());
            if (before is not null)
                await before(rig);
            var library = rig.Podcasts.Library;
            rig.Binding = new PlaybackBinding(rig.Engine, rig.Fader, rig.Settings, library.Events, library.Storage, rig.Network, rig.NetworkTracks,
                new DownloadJobStore(library.Writer, library.Time, NullLogger<DownloadJobStore>.Instance), rig.Podcasts.Store, rig.Podcasts.Downloads,
                rig.Stations, new StreamingConsents(rig.Services.Podcasts, rig.Services.InternetRadio, new VideoPodcastConsent(rig.Services)),
                rig.Favorites, new TasteReactions(library.Writer, library.Time), rig.Thread.Post, NullLogger.Instance, () => rig.Told.Add("files"));
            return rig;
        }

        public void Mount(bool isMounted)
        {
            Podcasts.Library.Storage.IsMounted = isMounted;
            Podcasts.Library.Storage.RaiseChanged();
            Thread.Run();
        }

        public async ValueTask DisposeAsync()
        {
            Binding.Dispose();
            await Podcasts.DisposeAsync();
        }

        private void Tell(string line)
        {
            if (Told.LastOrDefault() != line)
                Told.Add(line);
        }
    }
}
