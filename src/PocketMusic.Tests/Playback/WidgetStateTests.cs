using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

public sealed class WidgetStateTests
{
    [Test]
    public async Task BeforeFirstPlayThePromptOpensHomeAndThereIsNothingToSkipOrLike()
    {
        var content = new WidgetContent(new CoordinatorPlayback.MemorySnapshots(), new CoordinatorPlayback.FakeCatalogue(), new MemoryFavorites());
        var state = await content.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(state, Is.EqualTo(WidgetState.Empty));
            Assert.That(state.Title, Is.Null);
            Assert.That(state.OpensPlayer || state.CanLike || state.CanSkip || state.HasQueue || state.IsPlaying, Is.False);
        });
    }

    [Test]
    public async Task AColdWidgetHasNoNextWhenOnlyDislikedTracksFollow()
    {
        var catalogue = new CoordinatorPlayback.FakeCatalogue();
        var playback = new CoordinatorPlayback();
        await playback.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.Mix, "issue:1"), [1, 2], 0));
        var store = new CoordinatorPlayback.MemorySnapshots();
        await store.SaveAsync(new(playback.State.Queue, 0), true);
        var widget = new WidgetContent(store, catalogue, new MemoryFavorites());
        Assert.That((await widget.ReadAsync()).CanSkipNext, Is.True);

        catalogue.Disliked.Add(2);
        Assert.That((await widget.ReadAsync()).CanSkipNext, Is.False);
    }

    [Test]
    public async Task AColdWidgetReadsTheSavedTrackAndSharesFavoritesWithTheSession()
    {
        await using var rig = await TasteRig.CreateAsync();
        var library = rig.Library;
        var id = await rig.TrackAsync("Выхода нет", "Сплин");
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new LocalFileSystem());
        var signals = new ReactionSignalService(new FeedbackRepository(library.Writer), library.Time);
        using var favorites = new FavoritesService(library.Writer, signals, library.Events);
        var playback = new CoordinatorPlayback();
        await playback.PlayContext(new(new("tracks"), [id], 0));
        await store.SaveAsync(new(playback.State.Queue, 73000), true);
        var widget = new WidgetContent(store, catalogue, favorites);
        var saved = await widget.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(saved.TrackId, Is.EqualTo(id));
            Assert.That(saved.Title, Is.EqualTo("Выхода нет"));
            Assert.That(saved.Artist, Is.EqualTo("Сплин"));
            Assert.That(saved.Placeholder, Is.EqualTo(ArtworkPlaceholders.ForTrack(id, null)));
            Assert.That(saved.CanSkip && saved.CanLike && saved.HasQueue && saved.OpensPlayer, Is.True);
            Assert.That(saved.IsPlaying, Is.False);
            Assert.That(saved.Liked, Is.False);
        });

        var session = new CarHeart(favorites);
        await session.LoadAsync();
        var changes = 0;
        favorites.Changed += (_, _) => changes++;
        await widget.SetFavoriteAsync(id, true);
        Assert.That(changes, Is.EqualTo(1));
        Assert.That(session.Show(playback.State).Liked, Is.True);
        Assert.That((await widget.ReadAsync(saved)).Liked, Is.True);
        Assert.That((await favorites.GetFavoriteTracksAsync()).Single().Surface, Is.EqualTo(PlaybackSurfaces.Widget));
        using var restarted = new FavoritesService(library.Writer, signals, library.Events);
        var cold = new WidgetContent(store, catalogue, restarted);
        Assert.That((await cold.ReadAsync()).Liked, Is.True);
        await session.PressAsync(playback.State);
        Assert.That((await widget.ReadAsync()).Liked, Is.False);
        await widget.SetFavoriteAsync(id, true);
        await widget.SetFavoriteAsync(id, false);
        Assert.That((await favorites.GetFavoriteTracksAsync()), Is.Empty);
        Assert.That((await store.ReadAsync()).PositionMs, Is.EqualTo(73000));
    }

    [Test]
    public async Task TheWidgetHeartAcceptsNetworkTrackIdsAndIgnoresAMissingId()
    {
        var favorites = new MemoryFavorites();
        var widget = new WidgetContent(new CoordinatorPlayback.MemorySnapshots(), new CoordinatorPlayback.FakeCatalogue(), favorites);
        await widget.SetFavoriteAsync(0, true);
        await widget.SetFavoriteAsync(-7, true);
        Assert.That(favorites.Tracks, Is.EquivalentTo(new[] { -7L }));
        await widget.SetFavoriteAsync(-7, false);
        Assert.That(favorites.Tracks, Is.Empty);
    }

    [Test]
    public async Task OutdatedAndRepeatedHeartActionsKeepTheRequestedState()
    {
        await using var rig = await TasteRig.CreateAsync();
        var library = rig.Library;
        var id = await rig.TrackAsync("Кукушка", "Кино");
        var signals = new ReactionSignalService(new FeedbackRepository(library.Writer), library.Time);
        using var app = new FavoritesService(library.Writer, signals, library.Events);
        await app.AddAsync(id, PlaybackSurfaces.NowPlaying);

        // A cold receiver sees an empty heart left on screen before the owner liked the track in the app.
        using var favorites = new FavoritesService(library.Writer, signals, library.Events);
        var widget = new WidgetContent(new CoordinatorPlayback.MemorySnapshots(), new CoordinatorPlayback.FakeCatalogue(), favorites);
        await widget.SetFavoriteAsync(id, true);
        Assert.That((await favorites.GetFavoriteTracksAsync()).Single().Surface, Is.EqualTo(PlaybackSurfaces.NowPlaying));

        await favorites.RemoveAsync(id);
        await widget.SetFavoriteAsync(id, false);
        Assert.That(await favorites.GetFavoriteTracksAsync(), Is.Empty);

        await Task.WhenAll(widget.SetFavoriteAsync(id, true), widget.SetFavoriteAsync(id, true));
        Assert.That(favorites.IsTrackFavorite(id), Is.True);
        await Task.WhenAll(widget.SetFavoriteAsync(id, false), widget.SetFavoriteAsync(id, false));
        Assert.That(favorites.IsTrackFavorite(id), Is.False);
    }

    [Test]
    public async Task ABackgroundRefreshReportsItsFailureOnceAndTheSameStateCanRetry()
    {
        var clock = new FakeTimeProvider();
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var error = new IOException("Launcher unavailable");
        var updates = new WidgetUpdates(clock, _ => ++attempts == 1 ? Task.FromException(error) : Task.CompletedTask,
            exception => reported.SetResult(exception));
        _ = updates.UpdateAsync(WidgetState.Empty);
        _ = updates.RefreshAsync();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.That(await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.SameAs(error));

        var retry = updates.UpdateAsync(WidgetState.Empty);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await retry;
        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public async Task FailedRenderCanBeRetriedAndLaterChangesStillRender()
    {
        var clock = new FakeTimeProvider();
        var attempts = 0;
        var shown = new List<WidgetState?>();
        var updates = new WidgetUpdates(clock, state =>
        {
            if (++attempts == 1)
                throw new IOException("Launcher unavailable");
            shown.Add(state);
            return Task.CompletedTask;
        });

        var failed = updates.UpdateAsync(WidgetState.Empty);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.ThrowsAsync<IOException>(async () => await failed);
        var retry = updates.UpdateAsync(WidgetState.Empty);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await retry;
        var playback = new CoordinatorPlayback(1);
        playback.StartAlbum();
        var next = updates.UpdateAsync(Current(playback));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await next;
        Assert.That(shown, Is.EqualTo(new[] { WidgetState.Empty, Current(playback) }));
    }

    [Test]
    public void ResumptionAndSkipsUseTheRestoredQueue()
    {
        var previous = new CoordinatorPlayback(3);
        previous.StartAlbum(1);
        var checkpoint = new PlaybackSnapshot(previous.State.Queue, 43000);
        var restarted = new CoordinatorPlayback();
        restarted.Catalogue.WithArtwork = true;
        restarted.Engine.Restore(checkpoint, installWindow: false);
        var window = restarted.Engine.PrepareResumption();
        restarted.Player.SetWindow(window, restarted.Engine.PositionMs);
        restarted.Engine.Play();
        Assert.That(restarted.Player.PositionMs, Is.EqualTo(43000));
        Assert.That(Current(restarted), Is.EqualTo(new WidgetState(2, "Трек 2", "Исполнитель", "art2",
            7, true, false) { CanSkipNext = true }));
        Assert.That(Current(restarted).Placeholder, Is.EqualTo(ArtworkPlaceholders.ForRelease(7)));

        var paused = new CoordinatorPlayback();
        paused.Engine.Restore(checkpoint);
        paused.Engine.Next();
        Assert.That(Current(paused).TrackId, Is.EqualTo(3));
        Assert.That((Current(paused).CanSkip, Current(paused).CanSkipNext), Is.EqualTo((true, false)), "nothing follows the last track");
        paused.Engine.Previous();
        Assert.That(Current(paused).TrackId, Is.EqualTo(2));
        Assert.That(Current(paused).IsPlaying, Is.False);
    }

    [Test]
    public async Task RadioUsesTheStationAndItsSkipsEvenWithoutASavedQueue()
    {
        var playback = new CoordinatorPlayback(2);
        var content = new WidgetContent(new CoordinatorPlayback.MemorySnapshots(), playback.Catalogue, new MemoryFavorites());
        var station = new RadioStation(RadioSource.Url, null, "Station", "https://station.example/live");
        playback.Engine.StartRadio(station);
        var live = WidgetState.From(playback.State, null, null);
        Assert.That((live.Title, live.OpensPlayer, live.IsPlaying), Is.EqualTo(("Station", true, true)));
        Assert.That(live.CanSkip || live.CanSkipNext, Is.False);

        playback.StartAlbum();
        playback.Engine.StartRadio(station, [station, station with { StreamUrl = "https://other.example/live" }]);
        playback.Engine.OnRadioTitle(new("Artist", "Title"));
        var widget = await content.ReadAsync(WidgetState.From(playback.State, playback.Catalogue.Track(1), true));
        Assert.That((widget.Title, widget.Artist), Is.EqualTo(("Station", "Artist - Title")));
        Assert.That(widget.CanSkip && widget.CanSkipNext, Is.True);
        Assert.That(widget.HasQueue || widget.CanLike, Is.False);
        Assert.That(widget.Liked, Is.Null);
        playback.Engine.Pause();
        Assert.That(Current(playback).IsPlaying, Is.False);
    }

    [Test]
    public void PreviewCannotChangeTheSavedTracksHeart()
    {
        var playback = new CoordinatorPlayback(2);
        playback.StartAlbum();
        var preview = playback.State with { Preview = new("source:1", "Фрагмент", "Группа", null) };
        var state = WidgetState.From(preview, playback.Catalogue.Track(1), true);
        Assert.That(state.Title, Is.EqualTo("Фрагмент"));
        Assert.That(state.CanLike || state.CanSkip, Is.False);
        Assert.That(state.Liked, Is.Null);
    }

    [Test]
    public async Task TenChangesInOneHundredMillisecondsRenderOnlyTheLatestTrack()
    {
        var clock = new FakeTimeProvider();
        var shown = new List<WidgetState?>();
        var updates = new WidgetUpdates(clock, state => { shown.Add(state); return Task.CompletedTask; });
        var playback = new CoordinatorPlayback(10);
        Task pending = Task.CompletedTask;
        for (var i = 0; i < 10; i++)
        {
            playback.StartAlbum(i);
            pending = updates.UpdateAsync(Current(playback));
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        Assert.That(shown, Is.Empty);
        clock.Advance(TimeSpan.FromMilliseconds(150));
        await pending;
        Assert.That(shown.Single()!.TrackId, Is.EqualTo(10));
    }

    [Test]
    public async Task ANewLanguageDrawsTheUnchangedStateAgain()
    {
        var clock = new FakeTimeProvider();
        var shown = new List<(WidgetState? State, string Language)>();
        var updates = new WidgetUpdates(clock, state => { shown.Add((state, System.Globalization.CultureInfo.CurrentUICulture.Name)); return Task.CompletedTask; });
        var playback = new CoordinatorPlayback(10);
        playback.StartAlbum(3);
        var state = Current(playback);
        await Flush(updates.UpdateAsync(state));
        await Flush(updates.UpdateAsync(state));
        Assert.That(shown, Has.Count.EqualTo(1), "the same state is drawn once");

        // What the app does when the interface language changes: the same state is drawn again, with the texts of the new language.
        using (TestLanguage.Use("en"))
            await Flush(updates.RefreshAsync());
        Assert.That(shown, Has.Count.EqualTo(2));
        Assert.That(shown[1].State, Is.EqualTo(state));
        Assert.That(shown[1].Language, Is.EqualTo("en-US"));

        async Task Flush(Task pending)
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await pending;
        }
    }

    [Test]
    public async Task PauseResumeAndFavoriteRefreshWithinASecondAndPositionTicksDoNothing()
    {
        var playback = new CoordinatorPlayback(2);
        var shown = new List<WidgetState?>();
        var updates = new WidgetUpdates(playback.Clock, state => { shown.Add(state); return Task.CompletedTask; });
        playback.StartAlbum();
        await Publish(Current(playback));
        playback.Player.PositionMs = 32000;
        playback.Engine.Tick();
        Assert.That(updates.UpdateAsync(Current(playback)).IsCompletedSuccessfully, Is.True);
        playback.Engine.Pause();
        await Publish(Current(playback));
        playback.Clock.Advance(TimeSpan.FromHours(8));
        Assert.That(shown.Select(s => s!.IsPlaying), Is.EqualTo(new[] { true, false }));
        playback.Engine.Play();
        await Publish(Current(playback));
        await Publish(Current(playback) with { Liked = true });
        Assert.That(shown.Last()!.Liked, Is.True);
        Assert.That(shown.Last()!.IsPlaying, Is.True);
        Assert.That(shown, Has.Count.EqualTo(4));

        async Task Publish(WidgetState state)
        {
            var pending = updates.UpdateAsync(state);
            playback.Clock.Advance(TimeSpan.FromMilliseconds(250));
            await pending;
        }
    }

    [Test]
    public async Task ANewWidgetGetsLiveStateAndServiceStopRestoresThePausedCheckpoint()
    {
        var playback = new CoordinatorPlayback(2);
        playback.StartAlbum();
        var store = new CoordinatorPlayback.MemorySnapshots();
        await store.SaveAsync(new(playback.State.Queue, 17000), true);
        var content = new WidgetContent(store, playback.Catalogue, new MemoryFavorites());
        var shown = new List<WidgetState>();
        var updates = new WidgetUpdates(playback.Clock, async live => shown.Add(await content.ReadAsync(live)));

        await Flush(updates.RefreshAsync());
        playback.Engine.Next();
        await Flush(updates.UpdateAsync(Current(playback)));
        await Flush(updates.RefreshAsync());
        await store.SaveAsync(new(playback.State.Queue, 0), true);
        await Flush(updates.UpdateAsync(null));

        Assert.That(shown.Select(s => (s.TrackId!.Value, s.IsPlaying)),
            Is.EqualTo(new[] { (1L, false), (2L, true), (2L, true), (2L, false) }));

        async Task Flush(Task pending)
        {
            playback.Clock.Advance(TimeSpan.FromMilliseconds(250));
            await pending;
        }
    }

    private static WidgetState Current(CoordinatorPlayback playback) =>
        WidgetState.From(playback.State, playback.Catalogue.Track(playback.State.Queue.Current!.TrackId), false);
}
