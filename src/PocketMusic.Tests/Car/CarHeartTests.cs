using System.Reflection;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Car;

/// <summary>
/// The buttons beside the transport in the car.
/// </summary>
public sealed class CarHeartTests
{
    [Test]
    public async Task TheHeartWaitsUntilTheFavoritesAreRead()
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        var favorites = new MemoryFavorites();
        favorites.Tracks.Add(1);
        var loaded = new TaskCompletionSource();
        var heart = new CarHeart(Delayed.Over(favorites, loaded.Task));

        var loading = heart.LoadAsync();
        Assert.That(heart.Show(playback.State), Is.EqualTo(new CarButtons(false, false, false, RepeatMode.Off)));
        await heart.PressAsync(playback.State);
        Assert.That(favorites.Tracks, Does.Contain(1), "a press before that does not take the ♥ away");

        loaded.SetResult();
        await loading;
        Assert.That(heart.Show(playback.State), Is.EqualTo(new CarButtons(true, true, false, RepeatMode.Off)));
        await heart.PressAsync(playback.State);
        Assert.That(favorites.Tracks, Is.Empty);
        Assert.That(heart.Show(playback.State).Liked, Is.False);
    }

    [Test]
    public void StartingAStationRemovesTheQueueButtonsEvenWhileFavoritesAreLoading()
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        var heart = new CarHeart(new MemoryFavorites());
        var queue = heart.Show(playback.State);

        playback.Engine.StartRadio(new(RadioSource.Url, null, "Station", "https://station.example/live"));
        Assert.That(queue.CanChangeModes, Is.True);
        Assert.That(heart.Show(playback.State).CanChangeModes, Is.False);
        playback.Engine.EndRadio();
        Assert.That(heart.Show(playback.State), Is.EqualTo(queue));
    }

    [Test]
    public async Task WithoutATrackThereIsNothingToLike()
    {
        var playback = new CoordinatorPlayback(3);
        var favorites = new MemoryFavorites();
        var heart = new CarHeart(favorites);
        await heart.LoadAsync();

        Assert.That(heart.Show(playback.State).CanLike, Is.False);
        await heart.PressAsync(playback.State);
        Assert.That(favorites.Tracks, Is.Empty);

        playback.StartAlbum();
        await playback.SetShuffle(true);
        Assert.That(heart.Show(playback.State), Is.EqualTo(new CarButtons(true, false, true, RepeatMode.Off)));
    }

    /// <summary>
    /// Favorites that are read only when the test lets them.
    /// </summary>
    public class Delayed : DispatchProxy
    {
        private IFavoritesService _inner = null!;
        private Task _loaded = null!;

        internal static IFavoritesService Over(IFavoritesService inner, Task loaded)
        {
            var proxy = Create<IFavoritesService, Delayed>();
            ((Delayed)(object)proxy)._inner = inner;
            ((Delayed)(object)proxy)._loaded = loaded;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IFavoritesService.EnsureLoadedAsync) ? _loaded : targetMethod.Invoke(_inner, args);
    }
}
