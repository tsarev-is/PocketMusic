using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// What the queue hears from the rest of the app: on the thread of the player, in order, and nothing after the end.
/// </summary>
public sealed class PlaybackBindingTests
{
    private static RadioStation Station(int i) => new(RadioSource.RadioBrowser, $"uuid-{i}", $"Station {i}", $"http://s{i}.example:8000/live");

    [Test]
    public async Task AReadOfTheFavouriteStationsThatEndsLate_DoesNotReplaceANewerOne()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Engine.StartRadio(Station(1));
        var older = new TaskCompletionSource<IReadOnlyList<RadioStation>>();
        var late = rig.Binding.ReadFavoritesAsync(() => older.Task);
        await rig.Binding.ReadFavoritesAsync(() => Task.FromResult<IReadOnlyList<RadioStation>>([Station(1), Station(2)]));
        older.SetResult([Station(1), Station(3)]);
        await late;
        rig.Thread.Run();

        rig.Engine.Next();
        Assert.That(rig.Player.Opened, Is.EqualTo(new[] { Station(1), Station(2) }));
        Assert.That(rig.Binding.Favorites, Is.EqualTo(new[] { Station(1), Station(2) }));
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

        Assert.That(await rig.Binding.Station, Is.EqualTo(isAllowed ? Station(1) : null));
        if (isAllowed)
            Assert.That(rig.Binding.Favorites, Is.EqualTo(new[] { Station(2) }));
    }

    /// <summary>
    /// The thread of the player: what is posted waits until the test runs it.
    /// </summary>
    private sealed class PlayerThread
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();

        public void Post(Action action) => _posted.Enqueue(action);

        public void Run()
        {
            while (_posted.TryDequeue(out var action))
                action();
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempLibrary _library;

        private Rig(TempLibrary library)
        {
            _library = library;
            Services = new ExternalServices(new MemorySettings(), library.Writer);
            Stations = new RadioStations(library.Writer, library.Time);
            Engine = new PlaybackCoordinator(Player, new CoordinatorPlayback.FakeCatalogue(), null, new CoordinatorPlayback.MemorySnapshots(), library.Time, NullLogger<PlaybackCoordinator>.Instance);
        }

        public PlayerThread Thread { get; } = new();

        public RadioPlaybackTests.RadioPlayer Player { get; } = new();

        public ExternalServices Services { get; }

        public RadioStations Stations { get; }

        public PlaybackCoordinator Engine { get; }

        public PlaybackBinding Binding { get; private set; } = null!;

        public static async Task<Rig> CreateAsync(Func<Rig, Task>? before = null)
        {
            var rig = new Rig(await TempLibrary.CreateAsync());
            if (before is not null)
                await before(rig);
            rig.Binding = new PlaybackBinding(rig.Engine, rig.Stations,
                new StreamingConsents(rig.Services.Podcasts, rig.Services.InternetRadio, new VideoPodcastConsent(rig.Services)),
                rig.Thread.Post, NullLogger.Instance);
            return rig;
        }

        public async ValueTask DisposeAsync()
        {
            Binding.Dispose();
            await _library.DisposeAsync();
        }
    }
}
