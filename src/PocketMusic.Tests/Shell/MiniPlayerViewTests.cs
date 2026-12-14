using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using PocketMusic.Core.Playback;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The mini player: content, appearance, touches and gestures, «+N в очереди» and the messages about missing files.
/// </summary>
public sealed class MiniPlayerViewTests
{
    [AvaloniaTest]
    public async Task EmptyQueue_HasNoMiniPlayer_TheFirstPlaybackShowsIt_WithTitleArtistAndName()
    {
        await using var shell = ShellHarness.Create();
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");

        Assert.That(mini.IsVisible, Is.False);

        shell.StartAlbum();

        Assert.That(mini.IsEffectivelyVisible, Is.True);
        DesignResourceTests.AssertSharedRows(mini);
        Assert.That(mini.OpenButton, Is.TypeOf<ItemSurface>());
        DesignControlTests.AssertItemFeedback(shell.Window, mini.OpenButton, mini.OpenButton);
        Assert.That(shell.View.PlayerSheet!.Active, Is.False);
        Assert.That(shell.BoundsInWindow(mini).Bottom, Is.EqualTo(shell.BoundsInWindow(shell.Get<Border>("TabBar")).Top).Within(.5));
        Assert.That(AutomationProperties.GetName(mini.OpenButton), Is.EqualTo("Сейчас играет: „Трек 1“, Исполнитель"));
        Assert.That(shell.Get<PlayPauseButton>("MiniPlayPause").Playing, Is.True);
        Assert.That(shell.Get<Border>("MiniProgress").Height, Is.EqualTo(2));
        Assert.That(shell.BoundsInWindow(shell.Get<Border>("MiniProgress")).Top, Is.EqualTo(shell.BoundsInWindow(mini).Top).Within(.5), "the line is on top");
        var cover = mini.GetVisualDescendants().OfType<Artwork>().First(a => a.IsEffectivelyVisible);
        Assert.That(shell.BoundsInWindow(cover).Left - shell.BoundsInWindow(mini).Left, Is.EqualTo(16).Within(.5), "on the page margin");
        var title = shell.Get<TextBlock>("MiniTitle");
        var artist = shell.Get<TextBlock>("MiniArtist");
        Assert.That((title.Text, artist.Text), Is.EqualTo(("Трек 1", "Исполнитель")));
        Assert.That(shell.BoundsInWindow(artist).Top, Is.GreaterThanOrEqualTo(shell.BoundsInWindow(title).Bottom - .5), "a line each");
    }

    [AvaloniaTest]
    public async Task HidingEveryTrackOfTheQueue_ClosesNowPlaying_AndTakesTheMiniPlayerAway()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Shell.OpenNowPlaying();
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);

        shell.Playback.Engine.OnLibraryChange(new([.. shell.Session.Queue.Entries.Select(entry => entry.TrackId)], PocketMusic.Core.Library.LibraryChangeKind.Hidden));
        ShellHarness.PumpUntil(() => !shell.Shell.IsNowPlayingOpen);

        Assert.That((shell.Shell.IsNowPlayingOpen, shell.Shell.MiniPlayer!.IsVisible), Is.EqualTo((false, false)));
    }

    [AvaloniaTest]
    public async Task PlayPause_MorphsTheButton_AndSendsTheCommand()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var button = shell.Get<PlayPauseButton>("MiniPlayPause");

        shell.Click(button);
        ShellHarness.PumpUntil(() => !shell.Session.IsPlaying);

        Assert.That(shell.Playback.Calls, Does.Contain("Pause"));
        Assert.That(button.Playing, Is.False);
        Assert.That(AutomationProperties.GetName(shell.Get<MiniPlayerView>("MiniPlayer").OpenButton), Does.EndWith(", на паузе"));
    }

    [AvaloniaTest]
    [TestCase(1.0, 64, 64)]
    [TestCase(2.0, 64, 80)]
    public async Task Height_AtTheFontScale(double scale, double min, double max)
    {
        await using var shell = ShellHarness.Create(fontScale: scale);
        shell.StartAlbum();
        var height = shell.Get<MiniPlayerView>("MiniPlayer").Bounds.Height;

        Assert.That(height, Is.InRange(min - .5, max + .5));
    }

    [AvaloniaTest]
    public async Task RestoredQueue_ShowsTheMiniPlayerPaused_WithoutAPlayCommand()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Engine.SeekTo(0);
        shell.StartAlbum(2, play: false);

        Assert.That(shell.Get<MiniPlayerView>("MiniPlayer").IsEffectivelyVisible, Is.True);
        Assert.That(shell.Session.IsPlaying, Is.False);
        Assert.That(shell.Get<PlayPauseButton>("MiniPlayPause").Playing, Is.False);
        Assert.That(shell.Playback.Calls, Does.Not.Contain("Play"));
    }

    [AvaloniaTest]
    public async Task PausedRadioSaysPausedOnce()
    {
        await using var shell = ShellHarness.Create();
        await shell.Playback.StartRadio(new RadioStation(RadioSource.Url, null, "Local Test FM", "https://example.test/stream"));
        await shell.Playback.Pause();
        shell.Pump();
        Assert.That(AutomationProperties.GetName(shell.Get<MiniPlayerView>("MiniPlayer").OpenButton),
            Is.EqualTo("Сейчас играет: „Local Test FM“, на паузе"));
    }

    [AvaloniaTest]
    public async Task Touch_OpensNowPlaying()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();

        shell.Tap(shell.Get<MiniPlayerView>("MiniPlayer").OpenButton);
        Assert.That(shell.View.PlayerSheet!.Duration, Is.EqualTo(TimeSpan.FromMilliseconds(400)));

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }

    [AvaloniaTest]
    [TestCase(-.4, 0, "Next")]
    [TestCase(.4, 0, "Previous")]
    [TestCase(-.15, 0, null)]
    [TestCase(0, -40, null)]
    public async Task Swipe_OnTheTitle(double share, double up, string? command)
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum(3);
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        var time = TimeSpan.Zero;
        mini.Swipe.Clock = () => time += TimeSpan.FromMilliseconds(200);
        mini.ExpandSwipe.Timestamp = _ => (ulong)time.TotalMilliseconds;
        var open = shell.BoundsInWindow(mini.OpenButton);
        var start = new Point(open.X + open.Width / 2, open.Y + open.Height / 2);
        var end = start + new Vector(open.Width * share, up);
        var calls = shell.Playback.Calls.Count;

        shell.Window.MouseDown(start, MouseButton.Left);
        shell.Window.MouseMove(start + (end - start) / 2);
        shell.Window.MouseMove(end);
        shell.Window.MouseUp(end, MouseButton.Left);
        shell.Pump();

        var sent = shell.Playback.Calls.Skip(calls).ToList();
        Assert.That(sent, command is null ? Is.Empty : Is.EqualTo(new[] { command }));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False, "a swipe is not a touch");
        Assert.That(shell.Haptics.Performed, command is null ? Is.Empty : Is.EqualTo(new[] { Core.Platform.Haptic.Confirm }));
    }

    [AvaloniaTest]
    public async Task LongPress_ShowsTheTrackMenu()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var open = shell.Get<MiniPlayerView>("MiniPlayer").OpenButton;

        var point = shell.BoundsInWindow(open).Center;

        shell.Window.MouseDown(point, MouseButton.Left);
        await Task.Delay(900);
        shell.Window.MouseUp(point, MouseButton.Left);
        shell.Pump();

        Assert.That(shell.Menu.Shown, Is.EqualTo(new[] { (1L, TrackMenuContext.NowPlaying) }));
        Assert.That(shell.Haptics.Performed, Is.EqualTo(new[] { Haptic.LongPress }));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
    }

    [AvaloniaTest]
    public async Task ManualItemsAdded_ShowsTheIncrement_ForOneSecond()
    {
        await using var shell = ShellHarness.Create(tracks: 20);
        shell.StartAlbum();

        shell.Playback.Engine.Insert(Enumerable.Range(1, 12).Select(i => (long)i).ToList(), false, null);
        ShellHarness.PumpUntil(() => shell.Mini.IncrementText is not null);
        shell.Pump();
        var increment = shell.Get<TextBlock>("MiniIncrement");

        Assert.That(increment.Text, Is.EqualTo("+12 в очереди"));
        Assert.That(increment.IsVisible, Is.True);

        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(999));
        shell.Pump();
        Assert.That(increment.IsVisible, Is.True);

        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(1));
        shell.Pump();
        Assert.That(shell.Get<MiniPlayerView>("MiniPlayer").IncrementFading, Is.True, "it melts away");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(250));
        Assert.That(increment.IsVisible, Is.False);
        Assert.That(shell.Get<TextBlock>("MiniTitle").IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task PositionPollQueuedBeforePauseCannotMoveTheSessionOrMiniPlayer()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var line = (ScaleTransform)shell.Get<Border>("MiniProgress").RenderTransform!;
        shell.Playback.Player.PositionMs = 12_345;

        // The timer runs off the UI thread. Keep the dispatcher occupied until the tick is queued and pause is applied.
        var timer = new Thread(() => shell.Playback.Clock.Advance(PlaybackSession.PositionInterval));
        timer.Start();
        Assert.That(timer.Join(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(shell.Session.PositionMs, Is.Zero);
        shell.Playback.Engine.Pause();
        Assert.That(shell.Session.IsPlaying, Is.False);
        Assert.That(shell.Session.PositionMs, Is.EqualTo(12_345));
        var paused = line.ScaleX;
        Assert.That(paused, Is.EqualTo(shell.Session.Progress).Within(1e-6));

        shell.Playback.Player.PositionMs = 22_345;
        shell.Pump();
        Assert.That(shell.Session.PositionMs, Is.EqualTo(12_345));
        Assert.That(line.ScaleX, Is.EqualTo(paused));
    }

    [AvaloniaTest]
    public async Task PlaybackTicks_MoveTheLineWithoutLayout_AndTheSeekBarStaysQuiet()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var line = shell.Get<Border>("MiniProgress");
        var width = line.Bounds.Width;
        var transform = (ScaleTransform)line.RenderTransform!;
        var paints = 0;
        transform.PropertyChanged += (_, e) => paints += e.Property == ScaleTransform.ScaleXProperty ? 1 : 0;

        for (var i = 1; i <= 8; i++)
        {
            shell.Playback.Player.PositionMs = i * 250;
            shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
            shell.Pump();
        }

        Assert.That(paints, Is.EqualTo(2), "the mini player uses one update per second");
        Assert.That(transform.ScaleX, Is.EqualTo(shell.Session.Progress).Within(1e-6));
        Assert.That(line.Bounds.Width, Is.EqualTo(width), "the line's box stays: no layout per tick");

        // Position follows the same paint as the visible time, with live announcements off during playback.
        var seek = new SeekBar(new MemorySettings()) { Duration = 40 };
        var window = DesignTestApp.Show(seek);
        var track = (Control)seek.Children[0];
        var names = 0;
        track.PropertyChanged += (_, e) => names += e.Property == AutomationProperties.NameProperty ? 1 : 0;
        seek.Position = 6;
        ShellHarness.RunUntil(() => AutomationProperties.GetName(track)?.Contains("6 секунд из 40 секунд") == true);
        seek.Position = 11;
        ShellHarness.RunUntil(() => AutomationProperties.GetName(track)?.Contains("11 секунд из 40 секунд") == true);
        Assert.That(seek.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "0:11"), Is.True);
        Assert.That(AutomationProperties.GetLiveSetting(track), Is.EqualTo(AutomationLiveSetting.Off));

        // The owner's own seek speaks at once, as a live region.
        names = 0;
        track.Focus();
        window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        Assert.That(names, Is.EqualTo(1));
        Assert.That(AutomationProperties.GetLiveSetting(track), Is.EqualTo(AutomationLiveSetting.Polite));
        window.Close();
    }

    [AvaloniaTest]
    public async Task AFiredLongPress_WinsTheSequence_AndAMoveAfterItIsNoSwipe()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum(1);
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        var open = shell.BoundsInWindow(mini.OpenButton);
        var start = open.Center;
        var end = start + new Vector(-open.Width * .5, 0);
        var calls = shell.Playback.Calls.Count;

        shell.Window.MouseDown(start, MouseButton.Left);
        await Task.Delay(900);
        shell.Window.MouseMove(start + (end - start) / 2);
        shell.Window.MouseMove(end);
        shell.Window.MouseUp(end, MouseButton.Left);
        shell.Pump();

        Assert.That(shell.Menu.Shown, Has.Count.EqualTo(1));
        Assert.That(shell.Playback.Calls.Skip(calls), Is.Empty, "no «следующий» after the menu");
        Assert.That(mini.Swipe.Offset, Is.Zero);
    }

    [AvaloniaTest]
    public async Task ACommittedSwipe_SendsTheTitleOut_AndTheNewOneComesIn()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum(1);
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        var time = TimeSpan.Zero;
        mini.Swipe.Clock = () => time += TimeSpan.FromMilliseconds(200);
        var open = shell.BoundsInWindow(mini.OpenButton);
        var start = open.Center;
        var end = start + new Vector(-open.Width * .4, 0);
        var transform = mini.OpenButton.GetVisualDescendants()
            .Select(visual => visual.RenderTransform).OfType<TranslateTransform>().Single();
        bool enteredFromRight = false;
        transform.PropertyChanged += (_, change) =>
        {
            if (change.Property == TranslateTransform.XProperty && transform.X > 0)
                enteredFromRight = true;
        };

        shell.Window.MouseDown(start, MouseButton.Left);
        shell.Window.MouseMove(start + (end - start) / 2);
        shell.Window.MouseMove(end);
        shell.Window.MouseUp(end, MouseButton.Left);
        // The metadata change and the transition can arrive on different dispatcher frames under load.
        ShellHarness.RunUntil(() => shell.Session.Current?.TrackId == 3 && enteredFromRight);
        shell.Pump();

        Assert.That(enteredFromRight, Is.True, "the new title arrives from the right");
        ShellHarness.RunUntil(() => mini.Swipe.Offset == 0 && shell.Get<TextBlock>("MiniTitle").Text == "Трек 3");
        Assert.That(mini.Swipe.Offset, Is.Zero.Within(.5));
        Assert.That(shell.Get<TextBlock>("MiniTitle").Text, Is.EqualTo("Трек 3"));
    }

    [AvaloniaTest]
    public async Task FileMissing_ShowsASnackbarWithDetails_ThatOpenAboutTrack()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();

        shell.Playback.Raise(new PlaybackMessage(PlaybackMessageKind.FileMissing, "Трек 2", 2));
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);

        var message = shell.Snackbars.Current!;
        Assert.That(message.Text, Is.EqualTo("Файл „Трек 2“ не найден"));
        Assert.That(message.ActionLabel, Is.EqualTo("Подробнее"));

        message.Action!();
        shell.Pump();
        Assert.That(shell.Find<Control>("AboutBody"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task QueueFilesMissing_OffersARescan()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();

        shell.Playback.Raise(new PlaybackMessage(PlaybackMessageKind.QueueFilesMissing));
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);

        var message = shell.Snackbars.Current!;
        Assert.That(message.Text, Is.EqualTo("Файлы очереди не найдены"));
        Assert.That(message.ActionLabel, Is.EqualTo("Пересканировать"));

        message.Action!();
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Contains("Rescan"));
        Assert.That(shell.Playback.Calls, Does.Contain("Rescan"));
    }

    [AvaloniaTest]
    public void PreviewErrorsDoNotInterruptRecoveryOrShowAQueueSnackbar()
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum(1);
        playback.Player.PositionMs = 12_000;
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        using var snackbars = new SnackbarQueue(playback.Clock, new DesignBehaviorTests.Timeout());
        using var presenter = new PlaybackMessagePresenter(session, snackbars);
        var notices = new List<PlaybackMessageKind>();
        playback.Message += (_, message) => notices.Add(message.Kind);

        foreach (var issue in new[] { PlaybackIssue.StreamExpired, PlaybackIssue.StreamRestricted, PlaybackIssue.DecodeFailed })
        {
            playback.Engine.StartPreview(new("copy", "https://stream.example/a", new Dictionary<string, string>(), "Preview", null, null));
            playback.Engine.OnPlayerError(issue);
            Assert.That(playback.Engine.IsPreviewing, Is.EqualTo(issue == PlaybackIssue.StreamExpired));
            Assert.That(snackbars.Current, Is.Null);
        }

        Assert.That(notices, Is.EqualTo(new[] { PlaybackMessageKind.PreviewStreamExpired, PlaybackMessageKind.PreviewRestricted, PlaybackMessageKind.PreviewFailed }));
        Assert.That((playback.State.Queue.Current!.TrackId, playback.PositionMs), Is.EqualTo((2L, 12_000L)));
    }

    [AvaloniaTest]
    public void ARestoredQueueWithNoFileLeft_OffersTheRescan_WhenTheScreenComesUp()
    {
        var earlier = new CoordinatorPlayback(3);
        earlier.StartAlbum();
        var saved = new PlaybackSnapshot(earlier.Engine.State.Queue, 0, false);

        // After a restart the service restores the queue before the screen exists; its files are gone.
        var playback = new CoordinatorPlayback(3);
        playback.Catalogue.Missing.UnionWith([1, 2, 3]);
        playback.Engine.Restore(saved);
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        using var snackbars = new SnackbarQueue(playback.Clock, new DesignBehaviorTests.Timeout());
        using var presenter = new PlaybackMessagePresenter(session, snackbars);

        Assert.That(session.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new long[] { 1, 2, 3 }), "the queue stays");
        Assert.That(snackbars.Current?.ActionLabel, Is.EqualTo("Пересканировать"));
    }

    [AvaloniaTest]
    public void TheScreenShowsTheDecodeErrorWhenPlaybackWasBlockedBeforeItOpened()
    {
        var playback = new CoordinatorPlayback(3);
        playback.Catalogue.DownloadedWebm.Add(1);
        playback.StartAlbum(play: false);
        playback.Engine.OnPlayerError(PlaybackIssue.DecodeFailed, play: false);
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        using var snackbars = new SnackbarQueue(playback.Clock, new DesignBehaviorTests.Timeout());
        using var presenter = new PlaybackMessagePresenter(session, snackbars);

        Assert.That(session.Queue.Current?.TrackId, Is.EqualTo(1));
        Assert.That(snackbars.Current?.Text, Does.Contain("Не удалось воспроизвести"));
    }
}
