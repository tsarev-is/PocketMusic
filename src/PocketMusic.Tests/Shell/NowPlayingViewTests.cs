using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Texts;
using CoreRepeat = PocketMusic.Core.Playback.RepeatMode;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// «Сейчас играет»: the layer, the layout without scrolling, the background, the cover, the title, ♥, the transport, the seek
/// bar, the round buttons and their sheets, and the menu.
/// </summary>
public sealed class NowPlayingViewTests
{
    [AvaloniaTest]
    public async Task OpenAndClose_SettleTheSheet_HideTheBars_AndReturnToTheSameScreenAndScroll()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Click("TabButton.Library");
        shell.Navigator.Open(new AlbumRef(2));
        Settle(shell);
        var scroller = Scroller(shell);
        scroller.Offset = new Vector(0, 2_000);
        shell.Pump();

        shell.Click(shell.Get<MiniPlayerView>("MiniPlayer").OpenButton);
        Settle(shell);

        Assert.That(shell.View.LastNowPlayingTransition, Is.EqualTo(TransitionKind.SheetOpen));
        Assert.That(shell.View.PlayerSheet!.Duration, Is.EqualTo(TimeSpan.FromMilliseconds(400)));
        Assert.That(shell.Get<Control>("NowPlayingLayer").IsVisible, Is.True);
        Assert.That(shell.Get<Border>("TabBar").IsVisible, Is.False);
        Assert.That(shell.Get<Border>("MiniSlot").IsVisible, Is.False);

        shell.Click("CollapseButton");
        var layer = shell.Get<Control>("NowPlayingLayer");
        if (shell.View.PlayerSheet.Active)
        {
            Assert.That(layer.IsVisible, Is.True, "the layer stays for its exit");
            Assert.That(layer.IsHitTestVisible, Is.False, "and does not take touches during it");
        }
        Assert.That(shell.Get<Border>("TabBar").IsVisible, Is.True, "the content under it is back at once");
        ShellHarness.RunUntil(() => !shell.View.PlayerSheet.Active);
        Assert.That(layer.IsVisible, Is.False, "the layer leaves after 300 ms");
        Assert.That(layer.IsHitTestVisible, Is.True);
        Settle(shell);

        Assert.That(shell.View.LastNowPlayingTransition, Is.EqualTo(TransitionKind.SheetClose));
        Assert.That(shell.View.PlayerSheet!.Duration, Is.EqualTo(TimeSpan.FromMilliseconds(300)));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Get<Border>("TabBar").IsVisible, Is.True);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(2)));
        Assert.That(Scroller(shell).Offset.Y, Is.EqualTo(2_000).Within(1));

        shell.OpenNowPlaying();
        Assert.That(shell.View.HandleBack(), Is.True);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False, "back closes the layer");
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task TheMenuOfAStream_IsDroppedWhenTheTrackOrThePlayerIsGoneBeforeItsActionsAreRead(bool nextTrack)
    {
        await using var shell = ShellHarness.Create(network: true);
        shell.Network!.Add("First stream", "Artist");
        shell.Network.Add("Second stream", "Artist");
        await shell.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [-1, -2]));
        shell.OpenNowPlaying();
        Settle(shell);

        shell.Get<NowPlayingView>("NowPlaying").ShowMenu();
        if (nextTrack) shell.Playback.Engine.Next();
        else shell.Shell.CloseNowPlaying();
        Assert.That((shell.NowPlaying.NetworkTrack, shell.Shell.IsNowPlayingOpen), Is.EqualTo(nextTrack ? (-2L, true) : (-1L, false)));
        await shell.Network.Actions.Pending;

        Assert.That(shell.View.Sheets.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public async Task StreamUpdatesKeepBothCoversUntilTheNextCoverIsReady()
    {
        await using var shell = ShellHarness.Create(network: true);
        shell.Playback.Catalogue.WithArtwork = true;
        shell.Network!.Add("First stream", "Artist");
        shell.Network.Add("Second stream", "Artist");
        await shell.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [-1, -2]));
        shell.OpenNowPlaying();
        Settle(shell);

        var mini = shell.Get<MiniPlayerView>("MiniPlayer").Cover;
        var player = shell.Get<NowPlayingView>("NowPlaying").Cover;
        ShellHarness.PumpUntil(() => mini.Source is not null && player.Source is not null);
        var first = mini.Source;
        var sources = new List<IImage?>();
        void Record(object? _, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property == Artwork.SourceProperty)
                sources.Add(((Artwork)change.Sender).Source);
        }
        mini.PropertyChanged += Record;
        player.PropertyChanged += Record;
        await UpdateStreamAsync();

        var nextCover = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.TrackInfo.CoverGate = nextCover;
        await shell.Playback.Next();
        await UpdateStreamAsync();
        Assert.That(sources, Is.Empty);
        Assert.That(mini.Source, Is.SameAs(first));
        Assert.That(player.Source, Is.SameAs(first));
        Assert.That(mini.Fallback, Is.Null);

        nextCover.SetResult();
        ShellHarness.PumpUntil(() => sources.Count >= 2);
        Assert.That(sources, Is.EqualTo(new[] { mini.Source, mini.Source }));
        Assert.That(mini.Source, Is.Not.Null.And.Not.SameAs(first));
        Assert.That(shell.TrackInfo.Loaded, Has.Count.EqualTo(2));

        async Task UpdateStreamAsync()
        {
            for (var i = 0; i < 20; i++)
            {
                if (i % 2 == 0) await shell.Playback.Pause();
                else await shell.Playback.Play();
                shell.Playback.Player.PositionMs += 250;
                shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
                shell.Playback.RaiseState();
                shell.Pump();
            }
        }
    }

    [AvaloniaTest]
    public async Task AStreamWithoutArtworkKeepsTheSamePlaceholderThroughStateAndPositionUpdates()
    {
        await using var shell = ShellHarness.Create(network: true);
        var track = shell.Network!.Add("A stream without artwork", "Artist");
        await shell.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [track]));
        shell.OpenNowPlaying();
        Settle(shell);

        var mini = shell.Get<MiniPlayerView>("MiniPlayer").Cover;
        var player = shell.Get<NowPlayingView>("NowPlaying").Cover;
        ShellHarness.PumpUntil(() => mini.FallbackSource is not null && player.Source is not null);
        Assert.That(shell.Session.Current!.ArtworkHash, Is.Null);
        Assert.That(mini.Source, Is.Null);
        var placeholder = mini.Fallback;
        var small = mini.FallbackSource;
        var large = shell.Session.Cover;
        var changes = 0;
        mini.PropertyChanged += (_, e) =>
        {
            if (e.Property == Artwork.FallbackProperty || e.Property == Artwork.SourceProperty)
                changes++;
        };
        shell.Session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlaybackSession.Cover))
                changes++;
        };

        for (var tick = 0; tick < 20; tick++)
        {
            shell.Playback.Player.PositionMs += 250;
            shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
            shell.Playback.RaiseState();
            shell.Pump();
        }

        Assert.That(placeholder, Is.Not.Null);
        Assert.That(mini.Fallback, Is.EqualTo(placeholder));
        Assert.That(mini.FallbackSource, Is.SameAs(small));
        Assert.That(player.Source, Is.SameAs(large));
        Assert.That(shell.Session.Cover, Is.SameAs(large));
        Assert.That(changes, Is.Zero);
    }

    [AvaloniaTest]
    public async Task ATrackOfTheNetworkHasItsMarkTheThumbDownAndTheDownload()
    {
        await using var shell = ShellHarness.Create(network: true, recommendations: true);
        Assert.That(shell.Network!.Add("Чужая песня", "Чужой"), Is.EqualTo(-1));
        shell.Playback.Engine.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.MyRadio, null, "Моё радио"), [-1, 2]));
        shell.OpenNowPlaying();
        Settle(shell);

        var view = shell.Get<NowPlayingView>("NowPlaying");
        var mark = view.GetVisualDescendants().OfType<PmIcon>().Single(i => i.Name == "NetworkMark");
        var download = shell.Get<DownloadButton>("NetworkDownload");
        Assert.That((mark.IsEffectivelyVisible, AutomationProperties.GetName(mark), AutomationProperties.GetAccessibilityView(mark)), Is.EqualTo((true, "из сети", AccessibilityView.Content)));
        Assert.That(AutomationProperties.GetName(download), Is.EqualTo("Скачать: Трек сети 1"));
        var (dislike, heart) = (shell.Get<Button>("NetworkDislike"), shell.Get<Button>("FavoriteToggle"));
        Assert.That((dislike.IsVisible, heart.IsVisible), Is.EqualTo((true, false)), "an empty heart would download as well: the menu has it");
        Assert.That(AutomationProperties.GetName(dislike), Is.EqualTo("Не рекомендовать такое: Трек сети 1"));
        var place = shell.BoundsInWindow(download);
        Assert.That(shell.BoundsInWindow(dislike).Right, Is.LessThanOrEqualTo(place.X));
        Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t is not PmIcon).Select(t => t.Text ?? ""),
            Has.None.Contains("—").And.None.Contains("→").And.None.Contains("✓"));

        shell.Click(download);
        ShellHarness.PumpUntil(() => download.State == DownloadButtonState.Waiting);
        Assert.That((await shell.Network.Jobs.GetAllAsync()).Single().ProvenanceId, Is.EqualTo("YouTubeMusic:Чужая песня"));

        shell.Click("NowPlayingMenuButton");
        ShellHarness.PumpUntil(() => shell.View.Sheets.IsOpen || view.FindAncestorOfType<SheetHost>()?.IsOpen == true);
        var menu = shell.Window.GetVisualDescendants().OfType<BottomSheet>().SelectMany(s => s.GetVisualDescendants()).OfType<Button>().Select(AutomationProperties.GetName).ToArray();
        Assert.That(menu, Is.SupersetOf(new[] { "Скачать", "В желаемое", "К альбому", "К исполнителю" }));
        Assert.That(menu[^1], Is.EqualTo("Не рекомендовать такое"));
        Assert.That(menu.Count(name => name?.StartsWith("Исключить исполнителя", StringComparison.Ordinal) == true), Is.EqualTo(1));
        Assert.That(menu.Intersect(["Больше такого", "Меньше такого", "Не сейчас", "Никогда", "Почему этот трек"]), Is.Empty);
        Assert.That(shell.View.HandleBack(), Is.True);
        Settle(shell);

        await shell.Playback.Next();
        shell.Pump();
        Assert.That((mark.IsVisible, download.IsVisible, dislike.IsVisible, heart.IsVisible), Is.EqualTo((false, false, false, true)), "a track of the collection has only its heart");
        Assert.That(shell.BoundsInWindow(heart).Center.X, Is.EqualTo(place.Center.X).Within(1), "and it stands where the download was");
    }

    [AvaloniaTest]
    public async Task TheThumbDownSkipsTheTrack_AndASecondQuickPressDoesNotAnswerAboutTheNextOne()
    {
        await using var shell = ShellHarness.Create(network: true, recommendations: true);
        Assert.That((shell.Network!.Add("Первая", "Чужой"), shell.Network.Add("Вторая", "Другой")), Is.EqualTo((-1L, -2L)));
        shell.Playback.Engine.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.MyRadio, null, "Моё радио"), [-1, -2, 2]));
        shell.OpenNowPlaying();
        Settle(shell);
        var dislike = shell.Get<Button>("NetworkDislike");

        shell.Tap(dislike);
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == -2 && shell.Snackbars.Current is not null);
        Assert.That((shell.Session.Current?.TrackId, shell.Snackbars.Current?.Text), Is.EqualTo((-2L, "Учтём")));

        shell.Click(dislike);
        await shell.Network.Actions.Answering;
        shell.Pump();
        Assert.That(shell.Session.Current?.TrackId, Is.EqualTo(-2), "the second press of a double click");
        Assert.That((await shell.Recommendations!.Reactions.GivenAsync(-1))?.Reaction, Is.EqualTo(Core.Recommendations.Control.TasteReaction.LessLike));
        Assert.That(await shell.Recommendations.Reactions.GivenAsync(-2), Is.Null);
    }

    [AvaloniaTest]
    public void APressBegunOnOneTrackDoesNotAnswerAboutAnother()
    {
        var button = new PocketMusic.NetworkTracks.DislikeButton();
        var window = new Window { Content = button, Width = 200, Height = 200 };
        window.Show();
        var told = new List<long>();
        button.Disliked += told.Add;
        button.Show(-1, on: false, "Первая");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var inside = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;

        window.MouseDown(inside, MouseButton.Left);
        button.Show(-2, on: false, "Вторая");
        window.MouseUp(inside, MouseButton.Left);
        Assert.That(told, Is.Empty, "the track changed under the finger");

        window.MouseDown(inside, MouseButton.Left);
        window.MouseUp(new Point(-50, -50), MouseButton.Left);
        button.Show(-3, on: false, "Третья");
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(told, Is.EqualTo(new[] { -3L }), "a press let go beside the button holds nothing back");
        window.Close();
    }

    [AvaloniaTest]
    public async Task TheQueueMarksTheTracksOfTheNetwork()
    {
        await using var shell = ShellHarness.Create(network: true, recommendations: true);
        shell.Network!.Add("Чужая песня", "Чужой");
        shell.Playback.Engine.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.MyRadio, null, "Моё радио"), [1, -1, 2]));
        shell.OpenNowPlaying();
        Settle(shell);
        shell.Click("QueueButton");
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Any(r => r.Text == "Трек сети 1"));
        shell.Pump();

        var row = shell.Queue.Rows.Single(r => r.Text == "Трек сети 1");
        var control = shell.Get<Control>("QueueRow" + row.EntryId);
        Assert.That(AutomationProperties.GetName(control.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "QueuePlay")), Is.EqualTo("Трек сети 1, Чужой, из сети"));
        Assert.That(control.GetVisualDescendants().OfType<PmIcon>().Any(i => i.Name == "NetworkMark"), Is.True);
        Assert.That(control.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Name),
            Is.SupersetOf(new[] { "NetworkDownload", "QueueRowMenu" }).And.None.EqualTo("NetworkFavorite").And.None.EqualTo("NetworkDislike"), "the answers are in the menu: the title needs the room");
        Assert.That(shell.Window.GetVisualDescendants().OfType<PmIcon>().Count(i => i.Name == "NetworkMark" && i.IsEffectivelyVisible), Is.EqualTo(1));

        shell.Click(control.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "QueueRowMenu"));
        ShellHarness.PumpUntil(() => shell.View.IsQueueRowMenuOpen);
        Assert.That(shell.View.LastQueueRowMenu!.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName), Is.SupersetOf(new[] { "Добавить в любимое", "Скачать", "В желаемое", "Не рекомендовать такое" }));

        shell.Network.Access.Set(Core.NetworkTracks.NetworkTrackRefusal.NoNetwork);
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Any(r => r.Secondary == "Чужой · Нужна сеть"));
        Assert.That(shell.Queue.Rows.Single(r => r.Text == "Трек сети 1").Secondary, Is.EqualTo("Чужой · Нужна сеть"));
    }

    [AvaloniaTest]
    public async Task TheLostNetworkIsToldOnceInASnackbar()
    {
        await using var shell = ShellHarness.Create(network: true);
        shell.Playback.Raise(new PlaybackMessage(PlaybackMessageKind.NetworkTracksOffline));
        shell.Pump();

        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Нет сети. Играем из коллекции"));
    }

    [AvaloniaTest]
    public async Task AHeartGivenInTheCarShowsAtOnce()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        Settle(shell);
        var icon = (PmIcon)shell.Get<Button>("FavoriteToggle").Content!;
        Assert.That(icon.IsFilled, Is.False);

        // The button of the media session works on the same favorites, away from the interface thread.
        var car = new PocketMusic.Core.Playback.Car.CarHeart(shell.Favorites);
        await car.LoadAsync();
        await Task.Run(() => car.PressAsync(shell.Playback.State));
        ShellHarness.PumpUntil(() => icon.IsFilled);
        Assert.That(icon.IsFilled, Is.True);

        await Task.Run(() => car.PressAsync(shell.Playback.State));
        ShellHarness.PumpUntil(() => !icon.IsFilled);
        Assert.That(icon.IsFilled, Is.False);
    }

    [AvaloniaTest]
    public async Task WithoutAnimations_TheLayerFades()
    {
        await using var shell = ShellHarness.Create();
        var app = (App)Application.Current!;
        app.Motion.Reduce(true);
        try
        {
            shell.StartAlbum();
            shell.OpenNowPlaying();

            Assert.That(shell.View.LastNowPlayingTransition, Is.EqualTo(TransitionKind.ReducedFade));
        }
        finally
        {
            app.Motion.Reduce(false);
        }
    }

    [AvaloniaTest]
    public async Task InTheLightTheme_TheLayerIsDark()
    {
        await using var shell = ShellHarness.Create(theme: ThemeVariant.Light);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var layer = shell.Get<Control>("NowPlaying");

        Assert.That(layer.ActualThemeVariant, Is.EqualTo(ThemeVariant.Dark));
        var title = shell.Get<Button>("TitleButton").GetVisualDescendants().OfType<TextBlock>().First();
        Assert.That(Luminance(((ISolidColorBrush)title.Foreground!).Color), Is.GreaterThan(.6));
        Assert.That(shell.Get<Control>("Tab.Home").ActualThemeVariant, Is.EqualTo(ThemeVariant.Light));
    }

    [AvaloniaTest]
    public async Task OnAnOrdinaryScreen_TheCoverIs312()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();

        var cover = shell.Get<Control>("NowPlayingCover").Bounds;
        Assert.That(cover.Width, Is.EqualTo(312).Within(1));
        Assert.That(cover.Height, Is.EqualTo(312).Within(1));
    }

    [AvaloniaTest]
    [TestCase(800)]
    [TestCase(640)]
    public async Task AtFont200_NothingScrolls_EveryButtonIsInTheWindow_AndTheButtonsWrap(double height)
    {
        await using var shell = ShellHarness.Create(height: height, fontScale: 2);
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Pump();
        var layer = shell.Get<Control>("NowPlaying");

        Assert.That(layer.GetVisualDescendants().OfType<ScrollViewer>(), Is.Empty);
        AssertButtonsInside(shell, layer, height);
        Assert.That(Rows(shell.Get<Panel>("RoundButtons")), Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task InLandscape_TheControlsAreVisible()
    {
        await using var shell = ShellHarness.Create(width: 800, height: 360);
        shell.StartAlbum();
        shell.OpenNowPlaying();

        foreach (var name in new[] { "NowPlayingPlayPause", "NextButton", "PreviousButton", "NowPlayingSeek", "CollapseButton" })
        {
            var control = shell.Get<Control>(name);
            var bounds = shell.BoundsInWindow(control);
            Assert.That(control.IsEffectivelyVisible, Is.True, name);
            Assert.That(bounds.Height, Is.GreaterThan(0), name);
            Assert.That(new Rect(0, 0, 800, 360).Contains(bounds), Is.True, $"{name} at {bounds}");
        }
    }

    [AvaloniaTest]
    public async Task ChangingTheTrack_FadesTheBackgroundIn400ms_AndWithoutACoverThePictureOfTheAlbumIsUsed()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.Session.Cover is not null);
        var first = shell.Session.Cover;
        var backdrop = shell.Get<Image>("NowPlayingBackdrop");
        ShellHarness.RunUntil(() => backdrop.Source != null);
        var initial = backdrop.Source;

        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 2 && shell.Session.Cover is not null && shell.Session.Cover != first);
        shell.Pump();

        var view = shell.Get<NowPlayingView>("NowPlaying");
        Assert.That(view.LastBackgroundTransition, Is.EqualTo(TimeSpan.FromMilliseconds(400)));
        Assert.That(shell.Session.CoverPlaceholder, Is.EqualTo(PocketMusic.Core.Presentation.ArtworkPlaceholders.ForRelease(7)));
        ShellHarness.RunUntil(() => backdrop.Source != null && backdrop.Source != initial);
        Assert.That(backdrop.Source!.Size, Is.EqualTo(new Size(96, 96)));
        Assert.That(backdrop.Effect, Is.Null);
        Assert.That(shell.Get<Border>("NowPlayingBackground").Background, Is.Null, "the blurred picture, not the flat album colour");
    }

    [AvaloniaTest]
    public async Task TwoCoversInARow_CrossfadeTheBackdropWithoutReparenting()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Catalogue.WithArtwork = true;
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.Session.Cover is not null);
        var first = shell.Session.Cover;
        var backdrop = shell.Get<Image>("NowPlayingBackdrop");
        ShellHarness.RunUntil(() => backdrop.Source != null);
        var initial = backdrop.Source;

        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 2 && shell.Session.Cover is not null && shell.Session.Cover != first);
        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 3 && shell.TrackInfo.Loaded.Count >= 3 && shell.Session.Cover?.Bitmap == shell.TrackInfo.Loaded[^1]);
        shell.Pump();

        ShellHarness.RunUntil(() => backdrop.Source != null && backdrop.Source != initial);
        Assert.That(backdrop.Source!.Size, Is.EqualTo(new Size(96, 96)));
        Assert.That(backdrop.Effect, Is.Null);
        Assert.That(shell.Get<Border>("NowPlayingBackground").Background, Is.Null);
    }

    [AvaloniaTest]
    public async Task CoversSwappedWhileNowPlayingIsClosed_AreReleased_AndNothingDrawsAReleasedBitmap()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Catalogue.WithArtwork = true;
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.Session.Cover is not null);
        shell.Window.CaptureRenderedFrame();

        // In the background: Now Playing is closed and detached, the tracks go on.
        shell.Click("CollapseButton");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        for (var track = 2; track <= 3; track++)
        {
            shell.Playback.Engine.Next();
            var expected = track;
            ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == expected && shell.TrackInfo.Loaded.Count >= expected
                && shell.Session.Cover?.Bitmap == shell.TrackInfo.Loaded[expected - 1]);
        }

        ShellHarness.Wait(PlaybackSession.CoverReleaseDelay + TimeSpan.FromMilliseconds(300));
        Assert.That(shell.TrackInfo.Loaded.Take(2).Select(IsDisposed), Is.All.True, "the old covers are released");

        // Back to the front: every layer renders.
        shell.OpenNowPlaying();
        Assert.DoesNotThrow(() => shell.Window.CaptureRenderedFrame());
        ShellHarness.Wait(TimeSpan.FromMilliseconds(500));
        Assert.DoesNotThrow(() => shell.Window.CaptureRenderedFrame());
    }

    private static bool IsDisposed(Avalonia.Media.Imaging.Bitmap bitmap)
    {
        try
        {
            _ = bitmap.Size;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    [AvaloniaTest]
    public async Task TheLayout_PillOnOneLineAboveTheCover_TimesUnderTheBarEnds_ArtistUnderTheTitle_ButtonsOnThePageMargins()
    {
        await using var shell = ShellHarness.Create(width: 411, height: 914);
        // The facts of a track are read when it starts: lyrics given later never showed, and the wait for them ran out.
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.Playback.Engine.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, "3", "Long Album Name For Ellipsis Testing Purposes And Even Longer"), shell.Playback.Tracks, 0));
        ShellHarness.PumpUntil(() => shell.Session.Current is not null);
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Pump();

        // 3: one line with an ellipsis, 8 to 12 dp above the cover, readable on a dark backdrop.
        var pill = shell.Get<Button>("SourceButton");
        var text = (TextBlock)pill.Content!;
        var cover = shell.BoundsInWindow(shell.Get<Control>("NowPlayingCover"));
        Assert.That((text.MaxLines, text.TextTrimming), Is.EqualTo((1, TextTrimming.CharacterEllipsis)));
        Assert.That(cover.Top - shell.BoundsInWindow(pill).Bottom, Is.InRange(8, 12));
        Assert.That(pill.IsEffectivelyEnabled && pill.Opacity == 1, Is.True, "not drawn as a disabled button");
        var foreground = ((ISolidColorBrush)text.Foreground!).Color;
        var backdrop = Rgb.FromBytes(0x6B, 0x1C, 0x2A);
        Assert.That(Rgb.FromBytes(foreground.R, foreground.G, foreground.B).Contrast(backdrop), Is.GreaterThanOrEqualTo(4.5));

        // 4: the times 4 to 8 dp under the line, flush with its ends.
        var seek = shell.Get<SeekBar>("NowPlayingSeek");
        var track = shell.BoundsInWindow((Control)seek.Children[0]);
        var lineBottom = track.Center.Y + 2;
        var labels = (Grid)seek.Children[1];
        var elapsed = (TextBlock)labels.Children[0];
        var remaining = ((Button)labels.Children[1]).GetVisualDescendants().OfType<TextBlock>().First();
        Assert.That(shell.BoundsInWindow(elapsed).Top - lineBottom, Is.InRange(4, 8));
        Assert.That(shell.BoundsInWindow(remaining).Top - lineBottom, Is.InRange(4, 8));
        Assert.That(shell.BoundsInWindow(elapsed).Left, Is.EqualTo(track.Left).Within(1));
        Assert.That(shell.BoundsInWindow(remaining).Right, Is.EqualTo(track.Right).Within(1));

        // 5: the artist line right under the title, both 48 dp targets.
        var title = shell.BoundsInWindow(shell.Get<Button>("TitleButton").GetVisualDescendants().OfType<TextBlock>().First());
        var artistButton = shell.Get<Button>("ArtistButton");
        var artist = shell.BoundsInWindow(artistButton.GetVisualDescendants().OfType<TextBlock>().First());
        Assert.That(artist.Top - title.Bottom, Is.InRange(-1, 6));
        Assert.That((shell.Get<Button>("TitleButton").Bounds.Height, artistButton.Bounds.Height), Is.EqualTo((48d, 48d)).Using<(double, double)>((a, b) => Math.Abs(a.Item1 - b.Item1) < 1 && a.Item2 >= b.Item2 - .5 ? 0 : 1));

        // 6: the round buttons keep the 24 dp margins of the page, in one row.
        var buttons = shell.Get<Panel>("RoundButtons").Children.Where(c => c.IsVisible).Select(c => shell.BoundsInWindow(c)).ToList();
        Assert.That(buttons.Min(b => b.Left), Is.GreaterThanOrEqualTo(24 - .5));
        Assert.That(buttons.Max(b => b.Right), Is.LessThanOrEqualTo(411 - 24 + .5));
        Assert.That(buttons.Select(b => b.Top).Distinct().Count(), Is.EqualTo(1));

        // 14: the timer says its state.
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("TimerButton")), Is.EqualTo("Таймер сна: выключен"));
    }

    [AvaloniaTest]
    public async Task AtFont200_TheCaptionsOfTheRoundButtonsDoNotOverlap()
    {
        await using var shell = ShellHarness.Create(width: 411, height: 914, fontScale: 2);
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Pump();

        var captions = shell.Get<Panel>("RoundButtons").Children.Where(c => c.IsVisible)
            .Select(c => shell.BoundsInWindow(c.GetVisualDescendants().OfType<TextBlock>().Last(t => t.Name?.EndsWith("Text", StringComparison.Ordinal) == true)))
            .ToList();
        for (var i = 0; i < captions.Count; i++)
        {
            for (var j = i + 1; j < captions.Count; j++)
            {
                Assert.That(captions[i].Intersects(captions[j]), Is.False, $"{i} and {j}");
            }

            Assert.That(captions[i].Left, Is.GreaterThanOrEqualTo(24 - .5));
            Assert.That(captions[i].Right, Is.LessThanOrEqualTo(411 - 24 + .5));
        }
    }

    [AvaloniaTest]
    public async Task Pause_DoesNotScaleTheCover()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var cover = shell.Get<Control>("NowPlayingCover");
        var playing = shell.BoundsInWindow(cover);

        shell.Click("NowPlayingPlayPause");
        ShellHarness.PumpUntil(() => !shell.Session.IsPlaying);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(300));

        Assert.That(shell.BoundsInWindow(cover), Is.EqualTo(playing));
        Assert.That(cover.RenderTransform?.Value ?? Matrix.Identity, Is.EqualTo(Matrix.Identity));
    }

    [AvaloniaTest]
    [TestCase(.15, 10, "Next")]
    [TestCase(.2, 500, null)]
    public async Task CoverSwipe(double share, int msPerEvent, string? command)
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum(3);
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        var time = TimeSpan.Zero;
        view.GestureClock = () => time += TimeSpan.FromMilliseconds(msPerEvent);
        var cover = shell.BoundsInWindow(view.CoverHost);
        var start = cover.Center;
        var end = start - new Vector(cover.Width * share, 0);
        var calls = shell.Playback.Calls.Count;

        shell.Window.MouseDown(start, MouseButton.Left);
        shell.Window.MouseMove(start + (end - start) / 2);
        shell.Window.MouseMove(end);
        shell.Window.MouseUp(end, MouseButton.Left);
        shell.Pump();

        Assert.That(shell.Playback.Calls.Skip(calls).ToList(), command is null ? Is.Empty : Is.EqualTo(new[] { command }));
    }

    [AvaloniaTest]
    public async Task AtTheEndOfTheQueue_NextIsOff_AndTheSwipedCoverComesBack()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum(shell.Playback.Tracks.Length - 1);
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        var next = shell.Get<Button>("NextButton");
        Assert.That((shell.Get<Button>("MiniNext").IsEnabled, next.IsEnabled), Is.EqualTo((false, false)));
        Assert.That(shell.Get<Button>("PreviousButton").IsEnabled, Is.True);
        Assert.That(next.GetVisualDescendants().OfType<ContentPresenter>().First().Background, Is.InstanceOf<ISolidColorBrush>()
            .With.Property("Color").Property("A").EqualTo(0), "an icon that is off pales without a plate");

        Swipe(shell, view);
        ShellHarness.RunUntil(() => view.CoverSwipe.Offset == 0);
        Assert.That(shell.Playback.Calls, Is.Empty);
        Assert.That(view.CoverSwipe.Offset, Is.Zero.Within(.5));

        // «Повторять всё» gives the last track a successor, and the swipe works again.
        shell.Playback.Engine.SetRepeat(Core.Playback.RepeatMode.All);
        ShellHarness.PumpUntil(() => next.IsEnabled);
        Assert.That((shell.Get<Button>("MiniNext").IsEnabled, next.IsEnabled), Is.EqualTo((true, true)));
        Swipe(shell, view);
        Assert.That(shell.Playback.Calls, Is.EqualTo(new[] { "Next" }));
        ShellHarness.RunUntil(() => shell.Session.Current?.TrackId == 1 && view.CoverSwipe.Offset == 0);
        Assert.That(view.CoverSwipe.Offset, Is.Zero.Within(.5), "the new cover stands in its place");
    }

    private static void Swipe(ShellHarness shell, NowPlayingView view)
    {
        var time = TimeSpan.Zero;
        view.GestureClock = () => time += TimeSpan.FromMilliseconds(10);
        var cover = shell.BoundsInWindow(view.CoverHost);
        var end = cover.Center - new Vector(cover.Width * .4, 0);
        shell.Window.MouseDown(cover.Center, MouseButton.Left);
        shell.Window.MouseMove(cover.Center + (end - cover.Center) / 2);
        shell.Window.MouseMove(end);
        shell.Window.MouseUp(end, MouseButton.Left);
        shell.Pump();
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task DoubleTapOnTheCover_OnlyAdds_AndShowsTheHeartFor600ms(bool alreadyFavorite)
    {
        await using var shell = ShellHarness.Create();
        if (alreadyFavorite)
        {
            shell.Favorites.Tracks.Add(1);
        }

        shell.StartAlbum();
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        var time = TimeSpan.Zero;
        view.GestureClock = () => time += TimeSpan.FromMilliseconds(20);
        var point = shell.BoundsInWindow(view.CoverHost).Center;

        for (var i = 0; i < 2; i++)
        {
            shell.Window.MouseDown(point, MouseButton.Left);
            shell.Window.MouseUp(point, MouseButton.Left);
        }

        ShellHarness.PumpUntil(() => shell.Favorites.Tracks.Contains(1) && shell.Get<Control>("CoverHeart").IsVisible);

        Assert.That(shell.Favorites.Tracks, Does.Contain(1L));
        Assert.That(shell.Get<Control>("CoverHeart").IsVisible, Is.True);
        Assert.That(shell.Playback.Calls, Is.Empty, "a double tap is not a command");

        shell.Playback.Clock.Advance(NowPlayingView.HeartDuration);
        ShellHarness.PumpUntil(() => !shell.Get<Control>("CoverHeart").IsVisible);
        Assert.That(shell.Get<Control>("CoverHeart").IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task TouchingTheTitle_ShowsTheWholeTitleForThreeSeconds()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var tip = shell.Get<Border>("TitleTip");

        shell.Click("TitleButton");
        Assert.That(tip.IsVisible, Is.True);

        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(2_900));
        shell.Pump();
        Assert.That(tip.IsVisible, Is.True);

        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(100));
        ShellHarness.PumpUntil(() => !tip.IsVisible);
        Assert.That(tip.IsVisible, Is.False);
    }

    private static void HoldTitle(ShellHarness shell, Func<bool> until, string button = "TitleButton")
    {
        var title = shell.Get<ItemSurface>(button);
        Assert.That(title.HoldAfter, Is.EqualTo(TimeSpan.FromSeconds(1)));
        title.HoldAfter = TimeSpan.FromMilliseconds(40);
        var at = shell.BoundsInWindow(title).Center;
        // A finger, not a mouse: the control under it takes the focus when the finger is lifted.
        using (var finger = shell.Window.TouchBegin(at))
        {
            ShellHarness.PumpUntil(until);
            shell.Window.TouchEnd(finger, at);
        }

        shell.Pump();
        title.HoldAfter = NowPlayingView.HoldToRename;
    }

    [AvaloniaTest]
    public async Task HoldingTheTitle_OpensTheKeyboardOnIt_AndTheNewTitleGoesIntoTheLibraryAndTheFile()
    {
        await using var rig = await Metadata.MetadataRig.CreateAsync();
        var (file, track, _) = await rig.ImportAsync("live", "01. Change", album: "Live");
        Assert.That(track, Is.EqualTo(1));
        await using var shell = ShellHarness.Create();
        shell.TagEditor = () => new(new(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage, Path.Combine(rig.Library.Root, "covers"), rig.Library.Time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Metadata.Enrichment.OwnerTagEditor>.Instance), null!, shell.Snackbars,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PocketMusic.Health.TagEditorViewModel>.Instance);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        Settle(shell);
        // The file is named after its title and moves with it.
        Core.Library.Tags.TagSnapshot Written() => rig.TagsOf(rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", file)))!);
        TextBox? Field() => shell.Window.GetVisualDescendants().OfType<TextBox>().SingleOrDefault(b => b.Name == "RenameTrackTitle");

        HoldTitle(shell, () => Field()?.IsFocused == true);

        var field = Field()!;
        Assert.That((field.Text, field.IsFocused, field.CaretIndex), Is.EqualTo(("live", true, 4)));
        Assert.That(shell.Get<Border>("TitleTip").IsVisible, Is.False, "the same finger does not ask for the tip");
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
        var save = shell.Get<Button>("RenameTrackSave");
        field.Text = " ";
        shell.Pump();
        Assert.That(save.IsEnabled, Is.False);

        field.Text = "Change - live";
        shell.Pump();
        shell.Click(save);
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);

        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo(HealthTexts.TagsChanged));
        Assert.That(rig.Library.Read(c => Core.Library.Data.Sql.Query(c, "SELECT coalesce(t.title_override, r.title) FROM track t JOIN recording r ON r.id = t.recording_id", r => r.GetString(0))),
            Is.EqualTo(new[] { "Change - live" }));
        Assert.That((Written().Title, Written().Artists.Single(), Written().Album), Is.EqualTo(("Change - live", "01. Change", "Live")));

        // «Отменить» puts the former title back.
        shell.Snackbars.Activate(shell.Snackbars.Current);
        string? Title() => rig.Library.Read(c => c.Scalar<string>("SELECT coalesce(t.title_override, r.title) FROM track t JOIN recording r ON r.id = t.recording_id"));
        ShellHarness.PumpUntil(() => Title() == "live");
        Assert.That(Title(), Is.EqualTo("live"));
    }

    [AvaloniaTest]
    public async Task ATrackThatBeganUnderTheFingerIsNotRenamed()
    {
        await using var shell = ShellHarness.Create();
        var opened = 0;
        shell.TagEditor = () =>
        {
            opened++;
            throw new InvalidOperationException("nothing to edit");
        };
        shell.StartAlbum();
        shell.OpenNowPlaying();
        Settle(shell);
        var title = shell.Get<ItemSurface>("TitleButton");
        var held = 0;
        title.MenuRequested += () => held++;
        title.HoldAfter = TimeSpan.FromMilliseconds(400);
        var before = shell.NowPlaying.RenamedTrack;
        shell.Window.MouseDown(shell.BoundsInWindow(title).Center, MouseButton.Left);
        await shell.Playback.Next();
        ShellHarness.PumpUntil(() => shell.NowPlaying.RenamedTrack != before);

        ShellHarness.PumpUntil(() => held == 1);

        Assert.That((opened, shell.Snackbars.Current is null), Is.EqualTo((0, true)));
        shell.Window.MouseUp(shell.BoundsInWindow(title).Center, MouseButton.Left);
    }

    [AvaloniaTest]
    public async Task ATrackOutsideTheCollectionAndAStationAreNotRenamed()
    {
        await using var shell = ShellHarness.Create(network: true);
        shell.TagEditor = () => throw new InvalidOperationException("nothing to edit");
        shell.Network!.Add("Stream", "Artist");
        await shell.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [-1]));
        shell.OpenNowPlaying();
        Settle(shell);

        HoldTitle(shell, () => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Переименовать можно только трек из коллекции"));

        shell.Snackbars.Dismiss(shell.Snackbars.Current);
        HoldTitle(shell, () => shell.Snackbars.Current is not null, "ArtistButton");
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Исправить исполнителя можно только у трека из коллекции"));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);

        shell.Snackbars.Dismiss(shell.Snackbars.Current);
        await shell.Playback.StartRadio(new Core.InternetRadio.RadioStation(Core.InternetRadio.RadioSource.Url, null, "Станция", "https://example.com/stream"));
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsRadio);
        shell.Pump();
        HoldTitle(shell, () => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo(ShellTexts.RenameOwnOnly));
    }

    [AvaloniaTest]
    public async Task ToAlbum_OfATrackOfTheNetwork_FindsTheAlbumAndOpensItsPage()
    {
        await using var shell = ShellHarness.Create(network: true);
        shell.Network!.Add("Numb", "Linkin Park");
        await shell.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [-1]));
        shell.OpenNowPlaying();
        Settle(shell);
        var opened = new List<NavRef>();
        shell.Navigator.Pages.Register<PocketMusic.Search.NetworkAlbumRef>(target =>
        {
            opened.Add(target);
            return target;
        }, _ => new Panel());
        void Choose()
        {
            // The sheet of the former choice leaves with a motion.
            ShellHarness.PumpUntil(() => !MenuRows(shell, "К альбому").Any());
            shell.Click("NowPlayingMenuButton");
            ShellHarness.PumpUntil(() => MenuRows(shell, "К альбому").Any());
            shell.Pump();
            shell.Click(MenuRows(shell, "К альбому").Single());
            Settle(shell);
        }

        Choose();
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Альбом этого трека не найден"));
        shell.Snackbars.Dismiss(shell.Snackbars.Current);

        // A slow answer is announced, and the announcement goes with it.
        shell.Network.Songs.Gate = new();
        shell.Network.Songs.Found = [new(Core.Sources.RawKind.Track, "YouTubeMusic", "Numb", "Numb", ["Linkin Park"], "Meteora", 200_000, 1) { AlbumId = "MPREb_meteora" }];
        Choose();
        ShellHarness.PumpUntil(() => shell.Network.Songs.Asked.Count == 2);
        shell.Library.Time.Advance(TimeSpan.FromMilliseconds(400));
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Ищем альбом…"));
        shell.Network.Songs.Gate.SetResult();
        ShellHarness.PumpUntil(() => opened.Count == 1);
        Settle(shell);

        Assert.That(opened.Single(), Is.EqualTo(new PocketMusic.Search.NetworkAlbumRef("MPREb_meteora", "Meteora", "Linkin Park", "YouTubeMusic")));
        Assert.That((shell.Shell.IsNowPlayingOpen, shell.Snackbars.Current), Is.EqualTo((false, (PocketMusic.DesignSystem.SnackbarMessage?)null)));
    }

    [AvaloniaTest]
    public async Task ThePlaylistSource_ClosesTheLayer_AndOpensThePlaylistInTheCurrentTab()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Playlist, "9", "Дорога"), shell.Playback.Tracks, 0));
        ShellHarness.PumpUntil(() => shell.Session.Current is not null);
        shell.OpenNowPlaying();

        shell.Click("SourceButton");
        Settle(shell);

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new PlaylistRef(9)));
    }

    [AvaloniaTest]
    public async Task Heart_TogglesWithNames_AndConfirmsOnlyWhenAdding()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var heart = shell.Get<Button>("FavoriteToggle");

        Assert.That(AutomationProperties.GetName(heart), Is.EqualTo("Добавить в любимое"));

        shell.Click(heart);
        ShellHarness.PumpUntil(() => AutomationProperties.GetName(heart) == "Убрать из любимого");
        Assert.That(shell.Favorites.Tracks, Does.Contain(1L));
        Assert.That(shell.Haptics.Performed, Is.EqualTo(new[] { Haptic.Confirm }));

        shell.Click(heart);
        ShellHarness.PumpUntil(() => AutomationProperties.GetName(heart) == "Добавить в любимое");
        Assert.That(shell.Favorites.Tracks, Is.Empty);
        Assert.That(shell.Haptics.Performed, Is.EqualTo(new[] { Haptic.Confirm }));
    }

    [AvaloniaTest]
    public async Task Repeat_CyclesAllOneOff_WithNames()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var button = shell.Get<Button>("RepeatButton");
        var seen = new List<(CoreRepeat, string?)>();
        var dots = new List<bool>();

        for (var i = 0; i < 3; i++)
        {
            shell.Click(button);
            shell.Pump();
            seen.Add((shell.NowPlaying.Repeat, AutomationProperties.GetName(button)));
            dots.Add(shell.Get<Control>("RepeatDot").IsEffectivelyVisible);
        }

        Assert.That(dots, Is.EqualTo(new[] { true, true, false }), "a dot under an active repeat");

        Assert.That(seen, Is.EqualTo(new[]
        {
            (CoreRepeat.All, "Повтор, все"),
            (CoreRepeat.One, "Повтор, один трек"),
            (CoreRepeat.Off, "Повтор выключен"),
        }));
        Assert.That(shell.Get<Control>("NowPlayingPlayPause").Bounds.Width, Is.EqualTo(72));
    }

    [AvaloniaTest]
    public async Task ThePlayCircle_IsTranslucentWhite_AndShuffleShowsADotWhileOn()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var play = shell.Get<Button>("NowPlayingPlayPause");
        var dot = shell.Get<Control>("ShuffleDot");

        Assert.That(play.Background, Is.InstanceOf<ISolidColorBrush>());
        Assert.That(((ISolidColorBrush)play.Background!).Color, Is.EqualTo(Color.FromArgb(41, 255, 255, 255)), "white 16 %");
        Assert.That((play.Bounds.Width, play.Bounds.Height, play.CornerRadius.TopLeft), Is.EqualTo((72d, 72d, 36d)));
        Assert.That(dot.IsEffectivelyVisible, Is.False);

        shell.Click("ShuffleButton");
        ShellHarness.PumpUntil(() => shell.NowPlaying.Shuffle);
        shell.Pump();
        Assert.That(dot.IsEffectivelyVisible, Is.True);
        Assert.That(shell.BoundsInWindow(dot).Top, Is.GreaterThanOrEqualTo(shell.BoundsInWindow(shell.Get<Control>("ShuffleButton")).Bottom));
    }

    [AvaloniaTest]
    public async Task TheHeartPulses_AndTheDoubleTapHeartGrowsAndRises()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        var heart = shell.Get<Button>("FavoriteToggle");

        shell.Click(heart);
        ShellHarness.PumpUntil(() => shell.Favorites.Tracks.Contains(1));
        shell.Pump();
        Assert.That(view.LastFavoritePulse, Is.EqualTo((TimeSpan.FromMilliseconds(220), 1.25)));

        var time = TimeSpan.Zero;
        view.GestureClock = () => time += TimeSpan.FromMilliseconds(20);
        var point = shell.BoundsInWindow(view.CoverHost).Center;
        for (var i = 0; i < 2; i++)
        {
            shell.Window.MouseDown(point, MouseButton.Left);
            shell.Window.MouseUp(point, MouseButton.Left);
        }

        ShellHarness.PumpUntil(() => shell.Get<Control>("CoverHeart").IsVisible);
        Assert.That(view.LastHeartRise, Is.GreaterThan(0));
    }

    [AvaloniaTest]
    public async Task TheCover_StaysUntilTheNextBitmapIsReady_ThenCrossfades()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Catalogue.WithArtwork = true;
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.Session.Cover is not null);
        var first = shell.Session.Cover;
        var cover = shell.Get<Artwork>("NowPlayingCover");
        var previous = shell.Get<Artwork>("NowPlayingCoverPrevious");
        var gate = new TaskCompletionSource();
        shell.TrackInfo.CoverGate = gate;

        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 2);
        shell.Pump();
        Assert.That(cover.Source, Is.SameAs(first), "no blank while the bitmap loads");
        Assert.That(previous.IsVisible, Is.False);

        gate.SetResult();
        ShellHarness.PumpUntil(() => shell.Session.Cover is not null && shell.Session.Cover != first);
        shell.Pump();
        Assert.That(cover.Source, Is.SameAs(shell.Session.Cover));
        Assert.That((previous.IsVisible, previous.Source), Is.EqualTo((true, (object?)first)), "the old one under the new one");

        // The layer lets go of the old bitmap when the fade is over: the view's clock says when, not the machine.
        shell.Playback.Clock.Advance(PocketMusic.DesignSystem.Motion.Motion.Medium);
        shell.Pump();
        Assert.That((previous.IsVisible, previous.Source), Is.EqualTo((false, (object?)null)));
    }

    [AvaloniaTest]
    public async Task DraggingTheSeekBar_SeeksOnceOnRelease()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var track = (Control)shell.Get<SeekBar>("NowPlayingSeek").Children[0];
        var bounds = shell.BoundsInWindow(track);
        var from = new Point(bounds.X + bounds.Width / 8, bounds.Center.Y);
        var to = new Point(bounds.X + bounds.Width / 2, bounds.Center.Y);

        shell.Window.MouseDown(from, MouseButton.Left);
        shell.Window.MouseMove(new Point((from.X + to.X) / 2, from.Y));
        // Playback goes on under the finger: a position tick and a state update must not cancel the drag.
        shell.Playback.Player.PositionMs = 5_000;
        shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
        shell.Playback.RaiseState();
        shell.Pump();
        shell.Window.MouseMove(to);
        shell.Pump();
        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("SeekTo")), Is.Empty);

        shell.Window.MouseUp(to, MouseButton.Left);
        shell.Pump();

        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("SeekTo")).ToList(), Is.EqualTo(new[] { "SeekTo(120000)" }));
    }

    [AvaloniaTest]
    public async Task NarrowNowPlayingAtLargeTypeFitsTransportAndAllRoundButtonsInsideTheInsets()
    {
        await using var shell = ShellHarness.Create(width: 280, fontScale: 1.3);
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.View.Insets.Override(new Thickness(28, 24, 20, 32));
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        Settle(shell);

        var names = new[] { "ShuffleButton", "PreviousButton", "NowPlayingPlayPause", "NextButton", "RepeatButton",
            "LyricsButton", "QueueButton", "TimerButton", "OutputButton", "FormatButton" };
        var targets = names.Select(name => shell.BoundsInWindow(shell.Get<Button>(name))).ToArray();
        for (var index = 0; index < names.Length; index++)
        {
            var target = targets[index];
            Assert.Multiple(() =>
            {
                Assert.That(target.Width, Is.GreaterThanOrEqualTo(48), names[index]);
                Assert.That(target.Left, Is.GreaterThanOrEqualTo(28 - .5), names[index]);
                Assert.That(target.Right, Is.LessThanOrEqualTo(280 - 20 + .5), names[index]);
                Assert.That(target.Bottom, Is.LessThanOrEqualTo(800 - 32 + .5), names[index]);
                Assert.That(targets.Take(index).Any(other => other.Intersects(target.Deflate(new Thickness(.5)))), Is.False, names[index]);
            });
        }
    }

    [AvaloniaTest]
    public async Task WithoutLyrics_FourRoundButtons_WithoutAGap()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var panel = shell.Get<Panel>("RoundButtons");

        var visible = panel.Children.Where(c => c.IsVisible).ToList();
        Assert.That(visible.Select(c => c.Name), Is.EqualTo(new[] { "QueueButton", "TimerButton", "OutputButton", "FormatButton" }));
        var gaps = visible.Zip(visible.Skip(1), (a, b) => b.Bounds.Left - a.Bounds.Right);
        Assert.That(gaps, Is.All.EqualTo(0).Within(.5), "equal cells side by side");
        Assert.That(visible.Select(c => c.Bounds.Width).Distinct().Count(), Is.EqualTo(1));
        var row = visible.Last().Bounds.Right - visible.First().Bounds.Left;
        Assert.That(visible.First().Bounds.Left, Is.EqualTo((panel.Bounds.Width - row) / 2).Within(1), "the row stays centred");
    }

    [AvaloniaTest]
    public async Task WithLyrics_TextComesFirst_ThenQueueTimerOutputAndFormat()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Pump();

        var visible = shell.Get<Panel>("RoundButtons").Children.Where(c => c.IsVisible).OrderBy(c => c.Bounds.Top).ThenBy(c => c.Bounds.Left);
        Assert.That(visible.Select(c => c.Name), Is.EqualTo(new[] { "LyricsButton", "QueueButton", "TimerButton", "OutputButton", "FormatButton" }));
    }

    // «Текст» appears while the player is open, beside four buttons that shared the width. On some screens the layout also rounded five buttons up to more
    // than the row.
    [AvaloniaTest]
    public async Task WithLyrics_AllFiveRoundButtonsStandInOneRowOnEveryScreen([Values(2, 2.625, 2.75, 3, 3.5)] double density,
        [Values(1080, 1224, 1440)] int pixels)
    {
        await using var shell = ShellHarness.Create();
        shell.Window.SetRenderScaling(density);
        shell.Window.Width = pixels / density;
        shell.Facts.Lyrics[2] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        Assert.That(shell.NowPlaying.HasLyrics, Is.False);
        shell.NowPlaying.Next();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Pump();

        var visible = shell.Get<Panel>("RoundButtons").Children.Where(c => c.IsVisible).ToList();
        Assert.That(visible, Has.Count.EqualTo(5));
        Assert.That(Rows(shell.Get<Panel>("RoundButtons")), Is.EqualTo(1), string.Join(", ", visible.Select(c => c.Bounds)));
    }

    [AvaloniaTest]
    public async Task Timer_ThirtyMinutes_ClosesTheSheetAndNamesTheButton_ThenOffIsOffered()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();

        shell.Click("TimerButton");
        Assert.That(shell.Find<Button>("TimerOff"), Is.Null);
        shell.Click("Timer30");
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsTimerActive);

        Assert.That(shell.View.Sheets.IsOpen, Is.False);
        Assert.That(shell.Playback.Calls, Does.Contain("SetSleepTimer(Minutes30)"));
        Assert.That(shell.Get<TextBlock>("TimerButtonText").Text, Is.EqualTo("30 мин"));
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("TimerButton")), Is.EqualTo("Таймер сна: 30 мин"));

        shell.Click("TimerButton");
        Assert.That(shell.Find<Button>("TimerOff"), Is.Not.Null);
        var sheet = shell.View.Sheets.Current!;
        var rows = sheet.GetVisualDescendants().OfType<ItemSurface>().ToList();
        Assert.That(rows.Select(r => AutomationProperties.GetName(r)), Is.EqualTo(new[] { "15 мин", "30 мин, выбрано", "45 мин", "60 мин", "До конца трека", "Выключить таймер" }));
        Assert.That(rows.Where(r => r.GetVisualDescendants().OfType<PmIcon>().Any(i => i.Text == Icons.Check)).Select(r => r.Name), Is.EqualTo(new[] { "Timer30" }), "the value in use carries a check");
        var heading = shell.BoundsInWindow(sheet.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Таймер сна")).Left;
        foreach (var row in rows)
        {
            var label = row.GetVisualDescendants().OfType<TextBlock>().First();
            Assert.That(shell.BoundsInWindow(label).Left, Is.EqualTo(heading).Within(.5), label.Text);
            Assert.That(shell.BoundsInWindow(row).Width, Is.EqualTo(shell.BoundsInWindow(sheet).Width).Within(.5), "the press fill reaches the sides");
        }

        shell.Click("TimerOff");
        ShellHarness.PumpUntil(() => !shell.NowPlaying.IsTimerActive);
        Assert.That(shell.Playback.Calls, Does.Contain("CancelSleepTimer"));
    }

    [AvaloniaTest]
    public async Task Output_ShowsTheRoute_AndAFailedSwitcherShowsASnackbar()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();

        shell.Playback.Engine.SetOutput(new OutputDevice(OutputKind.Bluetooth, "Наушники"));
        ShellHarness.PumpUntil(() => shell.Session.State.Output.Kind == OutputKind.Bluetooth);
        shell.Pump();
        var button = shell.Get<Button>("OutputButton");

        Assert.That(AutomationProperties.GetName(button), Is.EqualTo("Вывод звука: Bluetooth"));
        Assert.That(button.GetVisualDescendants().OfType<PmIcon>().Single().Text, Is.EqualTo(Icons.Bluetooth));

        shell.Playback.OutputSwitcherFails = true;
        shell.Click(button);
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Переключатель вывода звука недоступен"));
    }

    [AvaloniaTest]
    public async Task AboutTrack_ShowsTheThreeSections_ForTheThreeCasesOfLoudness()
    {
        await using var shell = ShellHarness.Create();
        var details = new TrackFileDetails(1, "/music/A/01.flac", 30 * 1024 * 1024, 1_700_000_000_000, "share", "flac", "FLAC", 900,
            44100, 16, 2, -6.1, -7.2);
        shell.Facts.Details[1] = details;
        shell.Facts.Details[2] = details with { TrackId = 2, TrackGainDb = null, AlbumGainDb = null };
        shell.Facts.Details[3] = details with { TrackId = 3 };
        shell.Playback.Player.LoudnessAvailable = false;
        shell.StartAlbum(2);
        shell.OpenNowPlaying();

        // A track with ReplayGain, from the menu of a track elsewhere.
        ((ITrackDetailsPresenter)shell.NowPlaying).Show(1);
        var withGain = AboutTexts(shell);
        Assert.That(withGain, Does.Contain("Файл").And.Contain("Формат").And.Contain("Громкость"));
        Assert.That(withGain, Does.Contain("FLAC").And.Contain("01.flac"));
        Assert.That(withGain, Does.Contain("−6,1 дБ").And.Contain("−7,2 дБ"), "its stored tags");
        Assert.That(withGain.Any(t => t.StartsWith("По треку", StringComparison.Ordinal)), Is.False, "another track has no applied gain");
        shell.View.CloseTopSheet();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));

        ((ITrackDetailsPresenter)shell.NowPlaying).Show(2);
        Assert.That(AboutTexts(shell), Does.Contain("Нет данных, усиление не применяется"));
        shell.View.CloseTopSheet();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));

        // The current track, while the player cannot level the loudness; from the format button.
        shell.Click("FormatButton");
        Assert.That(AboutTexts(shell), Does.Contain("Выравнивание громкости недоступно"));
    }

    [AvaloniaTest]
    public async Task Share_IsPaleWithItsReason_UntilSoulseekCanGiveTheFile()
    {
        await using var shell = ShellHarness.Create(sharing: true);
        Tests.Library.AudioFiles.Tagged(shell.Library.Lib("Artist", "first.mp3"), "First", "Artist");
        await shell.Library.ScanAsync();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.ShareBlock != Core.Sharing.TrackShareBlock.None);
        shell.Pump();

        const string off = "Активируйте Soulseek, чтобы поделиться этим треком";
        var button = shell.Get<Button>("NowPlayingShare");
        var menu = shell.Get<Button>("NowPlayingMenuButton");
        var source = shell.Get<Button>("SourceButton");
        Assert.That((button.IsEnabled, button.Focusable, ((Control)button.Content!).Opacity), Is.EqualTo((true, true, .38)), "it looks off and can be pressed");
        Assert.That(AutomationProperties.GetName(button), Is.EqualTo("Поделиться, " + off));
        Assert.That(button.TranslatePoint(new(button.Bounds.Width, 0), shell.View)!.Value.X, Is.EqualTo(menu.TranslatePoint(default, shell.View)!.Value.X).Within(.5));
        Assert.That(source.TranslatePoint(new(source.Bounds.Width / 2, 0), shell.View)!.Value.X, Is.EqualTo(180).Within(.5), "the source stays in the middle");

        shell.Click(button);
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo(off));
        Assert.That(shell.Share.Shared, Is.Empty);
        shell.Snackbars.Activate(shell.Snackbars.Current);
        shell.Pump();
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new PocketMusic.Settings.SettingsSoulseekRef()));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);

        shell.Soulseek!.SetForeground(true);
        await shell.Soulseek.SignInAsync("owner", "password");
        ShellHarness.PumpUntil(() => shell.NowPlaying.ShareBlock == Core.Sharing.TrackShareBlock.SharingOff);
        Assert.That(AutomationProperties.GetName(button), Does.Contain("«Раздавать коллекцию»"));
        await shell.Soulseek.SetShareAsync(true, confirmed: true);
        ShellHarness.PumpUntil(() => shell.NowPlaying.ShareBlock == Core.Sharing.TrackShareBlock.None);
        shell.OpenNowPlaying();
        Assert.That((((Control)button.Content!).Opacity, AutomationProperties.GetName(button)), Is.EqualTo((1d, "Поделиться")));
        shell.Click(button);
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);
        var lines = shell.Share.Shared.Single().Split('\n');
        Assert.That(lines[0], Is.EqualTo("Artist - First"));
        Assert.That(lines[2], Does.StartWith("https://tsarev-is.github.io/PocketMusic/t/#f"), "the link of the site carries the file");
        Assert.That(PocketMusic.Core.Sharing.ShareLinks.Unwrap(lines[2]), Does.StartWith("pocketmusic://soulseek?user=owner&path=Library%5CArtist%5Cfirst.mp3"));
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Трек можно скачать, пока на этом телефоне открыт Pocket Music и есть Wi-Fi"));
        await shell.Sharing!.Pending;
        Assert.That(shell.Soulseek.Preferences.OfferedUntil, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task Share_SendsThePageOfAStream_FromTheButtonAndFromTheMenu()
    {
        await using var shell = ShellHarness.Create(network: true, sharing: true);
        shell.Network!.Add("Stream", "Artist");
        await shell.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [-1]));
        shell.OpenNowPlaying();
        Settle(shell);
        Assert.That(((Control)shell.Get<Button>("NowPlayingShare").Content!).Opacity, Is.EqualTo(1));

        shell.Click("NowPlayingShare");
        ShellHarness.PumpUntil(() => shell.Share.Shared.Count == 1);
        Assert.That(shell.Share.Shared.Single(), Is.EqualTo("Artist - Stream\nhttps://music.youtube.com/watch?v=Stream"));
        Assert.That(shell.Snackbars.Current, Is.Null);

        shell.Click("NowPlayingMenuButton");
        ShellHarness.PumpUntil(() => MenuRows(shell, "Поделиться").Any());
        shell.Pump();
        shell.Click(MenuRows(shell, "Поделиться").Single());
        ShellHarness.PumpUntil(() => shell.Share.Shared.Count == 2);
        Assert.That(shell.Share.Shared[1], Is.EqualTo(shell.Share.Shared[0]));
    }

    [AvaloniaTest]
    public async Task Share_OnAComputer_CopiesTheLinkAndSaysSo()
    {
        await using var shell = ShellHarness.Create(network: true, sharing: true);
        shell.Network!.Add("Stream", "Artist");
        var clipboard = new RecordingClipboard();
        using var share = new PocketMusic.Sharing.TrackShareActions(new(shell.Library.Writer, new(shell.Library.Writer, shell.Library.Time)), clipboard,
            shell.Snackbars, shell.Navigator, Microsoft.Extensions.Logging.Abstractions.NullLogger<PocketMusic.Sharing.TrackShareActions>.Instance);

        share.Share(-1);
        await share.Pending;
        Assert.That(clipboard.Copied, Is.EqualTo(new[] { "https://music.youtube.com/watch?v=Stream" }), "the link alone");
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Ссылка скопирована в буфер обмена"));

        shell.Snackbars.Dismiss(shell.Snackbars.Current);
        clipboard.Refuses = true;
        share.Share(-1);
        await share.Pending;
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Не удалось поделиться треком. Попробуйте ещё раз"));
    }

    [AvaloniaTest]
    public async Task Share_IsNotThereForAStation()
    {
        await using var shell = ShellHarness.Create(sharing: true);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        Assert.That(shell.Get<Button>("NowPlayingShare").IsVisible, Is.True);
        await shell.Playback.StartRadio(new Core.InternetRadio.RadioStation(Core.InternetRadio.RadioSource.Url, null, "Станция", "https://example.com/stream"));
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsRadio);
        shell.Pump();
        Assert.That(shell.Get<Button>("NowPlayingShare").IsVisible, Is.False);
        Assert.That(shell.NowPlaying.ShareItem(), Is.Null);
    }

    // The first child of the host is the screen under the sheets, with the button of the page itself.
    private static IEnumerable<Button> MenuRows(ShellHarness shell, string name) =>
        shell.View.Sheets.Children.Skip(1).SelectMany(layer => layer.GetVisualDescendants()).OfType<Button>().Where(b => AutomationProperties.GetName(b) == name && b.IsEffectivelyVisible);

    [AvaloniaTest]
    public async Task Menu_SeekForward_KeepsTheLayer_AndToAlbum_OpensTheAlbumInTheCurrentTab()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Catalogue.Releases[1] = 77;
        shell.StartAlbum();
        shell.Playback.Engine.SeekTo(60_000);
        ShellHarness.PumpUntil(() => shell.Session.PositionMs == 60_000);
        shell.OpenNowPlaying();

        shell.Click("NowPlayingMenuButton");
        ClickByName(shell, "Перемотать на 10 с вперёд");

        Assert.That(shell.Playback.Calls, Does.Contain("SeekTo(70000)"));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);

        shell.Click("NowPlayingMenuButton");
        ClickByName(shell, "К альбому");
        Settle(shell);

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(77)));
    }

    [AvaloniaTest]
    public async Task LyricsButton_IsShownOnlyForTracksWithLyrics()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText("Первая строка", null);
        shell.Facts.Lyrics[2] = new LyricsText(null, "[00:01.00]Раз");
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var seen = new List<bool>();

        for (var track = 1; track <= 3; track++)
        {
            ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == track);
            ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
            seen.Add(shell.Get<Button>("LyricsButton").IsVisible);
            shell.Playback.Engine.Next();
        }

        Assert.That(seen, Is.EqualTo(new[] { true, true, false }));
    }

    internal static void ClickByName(ShellHarness shell, string name)
    {
        var button = shell.View.Sheets.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == name
                || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == name))
            ?? throw new AssertionException($"No button «{name}» in the sheet.");
        shell.Click(button);
    }

    [AvaloniaTest]
    public async Task AboutTrack_ShowsTheFolderAsTheOwnerKnowsIt_LabelsLevelWithTheFirstLine_AndNoScrollBarAtRest()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Details[1] = new TrackFileDetails(1,
            "/storage/emulated/0/Music/PocketMusic/Library/Long Album Name For Ellipsis Testing Purposes/01 A Very Long Track Title.flac",
            30 * 1024 * 1024, 1_700_000_000_000, "share", "flac", "FLAC", 900, 44100, 16, 2, -6.1, -7.2);
        shell.StartAlbum();
        shell.OpenNowPlaying();

        shell.Click("FormatButton");
        var texts = AboutTexts(shell);
        Assert.That(texts, Does.Contain("Music/\u2060PocketMusic/Library/Long Album Name For Ellipsis Testing Purposes"));
        Assert.That(texts, Does.Contain("Получен через «Поделиться»"));
        Assert.That(shell.Find<Button>("OpenTrackSource"), Is.Null);
        Assert.That(texts.Any(t => t.Contains("/storage/", StringComparison.Ordinal)), Is.False);

        var body = shell.Get<Control>("AboutBody");
        foreach (var row in body.GetVisualChildren().OfType<Grid>())
        {
            var cells = row.Children.OfType<TextBlock>().ToList();
            Assert.That(shell.BoundsInWindow(cells[0]).Top, Is.EqualTo(shell.BoundsInWindow(cells[1]).Top).Within(.5), cells[0].Text);
            Assert.That(cells[0].FontSize, Is.EqualTo(cells[1].FontSize), cells[0].Text);
        }

        var scroller = body.FindAncestorOfType<ScrollViewer>()!;
        Assert.That(ScrollIndicatorTests.Shown(scroller), Is.False, "no bar at rest");
        Assert.That(TrackInfo.OwnerFolder("/sdcard/Music"), Is.EqualTo("Music"));
    }

    [AvaloniaTest]
    public async Task TrackOriginOffersTheSystemLinkOnlyForADownload()
    {
        await using var shell = ShellHarness.Create();
        var url = "https://music.youtube.com/watch?v=abc";
        shell.Facts.Details[1] = new TrackFileDetails(1, "/sdcard/Music/a.webm", 200, 0, "download", "webm", "Opus",
            160, 48000, null, 2, null, null, "YouTubeMusic:abc", url, 1773316800000, "Opus 160", "topic");
        shell.StartAlbum();
        shell.OpenNowPlaying();
        shell.Click("FormatButton");
        Assert.That(AboutTexts(shell), Does.Contain("YouTube Music · 12 марта · Opus 160 · официальный"));
        Assert.That(shell.Find<Button>("OpenTrackSource"), Is.Not.Null);
    }

    private static List<string> AboutTexts(ShellHarness shell)
    {
        ShellHarness.PumpUntil(() => shell.Find<Control>("AboutBody") is not null);
        shell.Pump();
        return shell.Get<Control>("AboutBody").GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();
    }

    private static void AssertButtonsInside(ShellHarness shell, Control layer, double height)
    {
        foreach (var button in layer.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Name is not null))
        {
            var bounds = shell.BoundsInWindow(button);
            Assert.That(bounds.Top, Is.GreaterThanOrEqualTo(-.5), button.Name);
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(height + .5), $"{button.Name} at {bounds}");
            Assert.That(bounds.Height, Is.GreaterThan(0), button.Name);
        }
    }

    /// <summary>
    /// Counts the lines of a wrap panel: items whose vertical ranges overlap share a line.
    /// </summary>
    private static int Rows(Panel panel)
    {
        var bottoms = new List<double>();
        foreach (var item in panel.Children.Where(c => c.IsVisible).OrderBy(c => c.Bounds.Top))
        {
            if (bottoms.Count == 0 || item.Bounds.Top >= bottoms[^1])
            {
                bottoms.Add(item.Bounds.Bottom);
            }
            else
            {
                bottoms[^1] = Math.Max(bottoms[^1], item.Bounds.Bottom);
            }
        }

        return bottoms.Count;
    }

    private static double Luminance(Color color) => (.2126 * color.R + .7152 * color.G + .0722 * color.B) / 255;

    private static ScrollViewer Scroller(ShellHarness shell)
    {
        var view = shell.Shell.SelectedTab.Stack.Top.View!;
        return view as ScrollViewer ?? view.GetVisualDescendants().OfType<ScrollViewer>().First();
    }

    private static void Settle(ShellHarness shell)
    {
        shell.View.FinishTransitions();
        shell.Pump();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
        shell.Pump();
    }
}
