using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Core.InternetRadio;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.InternetRadio;

/// <summary>
/// A station in «Сейчас играет» and the mini player: the station over its song on air, «В эфире» instead of the seek bar, no controls of a
/// queue, «Повторить», and «В желаемое» with «из радио».
/// </summary>
public sealed class RadioPlayerViewTests
{
    private static readonly RadioStation Station = new(RadioSource.RadioBrowser, "uuid-1", "Radio Jazz", "http://jazz.example:8000/live");

    [AvaloniaTest]
    public async Task TheSongOnAir_IsShownUnderTheStationAndGoesToTheWishlistFromTheRadio()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        await shell.Playback.StartRadio(Station);
        shell.Playback.Player.IsPlaying = true;
        shell.Playback.Engine.ObservePlayer(false);
        shell.Pump();

        Assert.That((shell.Session.Title, shell.Session.Artist), Is.EqualTo(("Radio Jazz", RadioTexts.OnAir)));
        Assert.That(shell.Mini.AccessibleName, Does.Contain("Radio Jazz"));
        shell.OpenNowPlaying();
        Assert.Multiple(() =>
        {
            Assert.That(shell.Get<Control>("NowPlayingSeek").IsVisible, Is.False, "a live stream has no seek bar");
            Assert.That(shell.Get<Control>("RadioOnAir").IsVisible, Is.True);
            Assert.That(shell.Get<Control>("ShuffleButton").IsEffectivelyVisible, Is.False);
            Assert.That(shell.Get<Control>("RepeatButton").IsEffectivelyVisible, Is.False);
            Assert.That(shell.Get<Control>("FavoriteToggle").IsVisible, Is.False);
            Assert.That(shell.Get<Control>("QueueButton").IsVisible, Is.False);
            Assert.That(shell.Get<Control>("LyricsButton").IsVisible, Is.False);
            Assert.That(shell.Get<Control>("RadioWishlistButton").IsVisible, Is.False, "no song on air yet");
            Assert.That(shell.Get<Control>("TimerButton").IsVisible, Is.True, "the sleep timer works for a station");
        });

        shell.Playback.Engine.OnRadioTitle(IcyTitle.Parse("Сплин - Выхода нет", Station.Name));
        shell.Pump();
        Assert.That(shell.Session.Artist, Is.EqualTo("Сплин - Выхода нет"));
        Assert.That(shell.Playback.Player.StationTitle, Is.EqualTo(new IcyTitle("Сплин", "Выхода нет")), "the notification shows it too");
        Assert.That(shell.Get<TextBlock>("RadioOnAirText").IsVisible, Is.True);
        Assert.That(shell.Get<TextBlock>("RadioOnAirText").Text, Is.EqualTo(RadioTexts.OnAir));
        var wish = shell.Get<Button>("RadioWishlistButton");
        Assert.That(wish.IsVisible, Is.True);
        Assert.That(AutomationProperties.GetName(wish), Does.Contain(RadioTexts.ToWishlist));

        shell.Click(wish);
        var store = new WishlistStore(shell.Library.Writer, shell.Library.Time);
        ShellHarness.PumpUntil(() => store.ListAsync().Result.Count == 1);
        var item = (await store.ListAsync()).Single();
        Assert.That((item.Artist, item.Title, item.Origin, item.Url), Is.EqualTo(("Сплин", "Выхода нет", "radio", (string?)null)),
            "only the artist and the title, nothing looked up");
        Assert.That(DownloadsView.WishlistSubtitle(item), Does.Contain(RadioTexts.WishlistOrigin));
    }

    [AvaloniaTest]
    public async Task AStationThatDoesNotAnswer_OffersRetry()
    {
        await using var shell = ShellHarness.Create();
        await shell.Playback.StartRadio(Station);
        shell.Playback.Engine.OnPlayerError(PlaybackIssue.StationRefused);
        shell.OpenNowPlaying();

        Assert.That(shell.Session.Artist, Is.EqualTo(RadioTexts.Unavailable));
        var retry = shell.Get<Button>("RadioActionButton");
        Assert.That((retry.IsVisible, AutomationProperties.GetName(retry)), Is.EqualTo((true, RadioTexts.Retry)));
        var opened = shell.Playback.Player.Station;
        shell.Playback.Player.StopRadio();

        shell.Click(retry);
        ShellHarness.PumpUntil(() => shell.Playback.Player.Station is not null);
        Assert.That(shell.Playback.Player.Station, Is.EqualTo(Station));
        Assert.That(opened, Is.Null, "a refused station releases its stream");
    }

    [AvaloniaTest]
    public async Task APauseWhileTheNetworkIsGone_LeavesTheStationClosedWhenItComesBack()
    {
        await using var shell = ShellHarness.Create();
        await shell.Playback.StartRadio(Station);
        shell.Playback.Player.IsPlaying = true;
        shell.Playback.Engine.ObservePlayer(false);
        shell.Playback.Engine.OnNetworkChanged(connected: false, unmetered: false);
        shell.Playback.Engine.OnPlayerError(PlaybackIssue.NetworkLost);
        shell.Pump();

        Assert.That((shell.Session.Artist, shell.Session.IsPlaying, shell.Session.ShowsPause), Is.EqualTo((RadioTexts.NoNetwork, false, true)));
        shell.OpenNowPlaying();
        var playPause = shell.Get<PlayPauseButton>("NowPlayingPlayPause");
        Assert.That(playPause.Playing, Is.True, "the station is wanted: the button offers a pause");

        shell.Click(playPause);
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Contains("Pause"));
        Assert.That((shell.Session.Radio!.Wanted, shell.Session.ShowsPause, playPause.Playing), Is.EqualTo((false, false, false)));

        shell.Playback.Engine.OnNetworkChanged(connected: true, unmetered: true);
        shell.Pump();
        Assert.That(shell.Playback.Player.Station, Is.Null, "the network coming back opens no stream of a paused station");
        Assert.That(shell.Session.Radio!.Status, Is.EqualTo(RadioStatus.Paused));
    }

    [AvaloniaTest]
    public async Task DuringRadio_NoActionReachesTheSavedTrack()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var saved = shell.Session.Queue.Current!.TrackId;
        await shell.Playback.StartRadio(Station);
        shell.OpenNowPlaying();

        await shell.NowPlaying.DoubleTapCoverAsync();
        shell.Pump();
        Assert.That(shell.Favorites.Tracks, Does.Not.Contain(saved), "a double tap on the cover does not like the saved track");
        Assert.That((shell.NowPlaying.CanOpenAlbum, shell.NowPlaying.CanOpenArtist, shell.NowPlaying.CanAddToPlaylist), Is.EqualTo((false, false, false)));

        shell.Click("NowPlayingMenuButton");
        var texts = shell.Window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.That(texts, Does.Not.Contain(ShellTexts.ToAlbum).And.Not.Contain(ShellTexts.ToArtist).And.Not.Contain(ShellTexts.ToPlaylist)
            .And.Not.Contain(ShellTexts.Lyrics).And.Not.Contain(ShellTexts.AboutTrack).And.Not.Contain(ShellTexts.SeekForward));

        var heart = new Core.Playback.Car.CarHeart(shell.Favorites);
        await heart.LoadAsync();
        Assert.That(heart.Show(shell.Playback.State).CanLike, Is.False, "the ♥ in the car has no track during radio");
        await heart.PressAsync(shell.Playback.State);
        Assert.That(shell.Favorites.Tracks, Does.Not.Contain(saved));
    }

    [AvaloniaTest]
    public async Task EndingTheRadio_GivesTheQueueAndItsControlsBack()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum(index: 1);
        await shell.Playback.StartRadio(Station);
        shell.OpenNowPlaying();
        Assert.That(shell.Get<Control>("NowPlayingSeek").IsVisible, Is.False);

        await shell.Playback.EndRadio();
        shell.Pump();

        Assert.That(shell.Session.IsRadio, Is.False);
        Assert.That(shell.Session.Queue.Current?.TrackId, Is.EqualTo(2));
        Assert.That(shell.Get<Control>("NowPlayingSeek").IsVisible, Is.True);
        Assert.That(shell.Get<Control>("RadioOnAir").IsVisible, Is.False);
        Assert.That(shell.Get<Control>("FavoriteToggle").IsVisible, Is.True);
    }
}
