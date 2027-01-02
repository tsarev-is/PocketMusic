using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.Core.Lyrics;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The layout of a wide window on a computer, and the phone that stays as it is in the same width.
/// </summary>
public sealed class WideShellTests
{
    [TearDown]
    public void TearDown() => HostFeatures.Current = new();

    [AvaloniaTest]
    public async Task AWideWindowOnAComputer_HasTheTabsAtTheSide_AndThePlayerWithItsBarBelow()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        var tabs = shell.BoundsInWindow(shell.Get<Border>("TabBar"));
        var mini = shell.BoundsInWindow(shell.Get<Border>("MiniSlot"));
        Assert.Multiple(() =>
        {
            Assert.That(tabs.X, Is.Zero);
            Assert.That(tabs.Height, Is.GreaterThan(tabs.Width));
            Assert.That(mini.Width, Is.EqualTo(1280).Within(.5));
            Assert.That(mini.Bottom, Is.EqualTo(800).Within(.5));
            Assert.That(shell.Get<Button>("WidePrevious").IsEffectivelyVisible, Is.True);
            Assert.That(shell.Get<Grid>("WidePlayerControls").IsVisible, Is.True);
        });

        // The same window made narrow is the layout of the phone.
        shell.Window.Width = 400;
        shell.Pump();
        tabs = shell.BoundsInWindow(shell.Get<Border>("TabBar"));
        Assert.Multiple(() =>
        {
            Assert.That(tabs.Width, Is.EqualTo(400).Within(.5));
            Assert.That(tabs.Bottom, Is.EqualTo(800).Within(.5));
            Assert.That(shell.Find<Button>("WidePrevious")?.IsEffectivelyVisible ?? false, Is.False);
            Assert.That(shell.Get<Grid>("WidePlayerControls").IsVisible, Is.False);
            Assert.That(shell.Get<Button>("MiniPlayPause").IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task ThePressFillOfWhatPlays_IsACardInsideTheBar_AndTheWholeBarOnThePhone()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        var open = shell.Get<Button>("MiniOpen");
        var fill = shell.BoundsInWindow(open);
        var bar = shell.BoundsInWindow(shell.Get<Border>("MiniSlot"));
        var title = shell.BoundsInWindow(shell.Get<TextBlock>("MiniTitle"));
        Assert.Multiple(() =>
        {
            Assert.That(fill.X - bar.X, Is.EqualTo(8).Within(.5));
            Assert.That(fill.Y - bar.Y, Is.GreaterThanOrEqualTo(8));
            Assert.That(bar.Bottom - fill.Bottom, Is.GreaterThanOrEqualTo(8));
            Assert.That(fill.Right - title.Right, Is.EqualTo(12).Within(.5));
            Assert.That(open.CornerRadius.TopLeft, Is.GreaterThan(0));
            Assert.That(shell.BoundsInWindow(open.GetVisualDescendants().OfType<Artwork>().Single()).X, Is.EqualTo(16).Within(.5));
        });

        shell.Window.Width = 400;
        shell.Pump();
        Assert.That(open.CornerRadius, Is.EqualTo(default(CornerRadius)));
        Assert.That(shell.BoundsInWindow(open).X, Is.Zero);
        Assert.That(shell.BoundsInWindow(open.GetVisualDescendants().OfType<Artwork>().Single()).X, Is.EqualTo(16).Within(.5));
    }

    [AvaloniaTest]
    public async Task ATabThatWasLeft_StaysPlain_AfterTheColorsOfTheAppChange()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1200);
        foreach (var tab in new[] { "TabButton.Search", "TabButton.Library", "TabButton.Home" })
        {
            shell.Click(tab);
        }

        shell.Window.RequestedThemeVariant = shell.Window.ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
        shell.Pump();

        var selected = shell.Get<Button>("TabButton.Home");
        Assert.That(selected.IsSet(Button.BackgroundProperty), Is.True);
        foreach (var left in new[] { "TabButton.Search", "TabButton.Library" }.Select(shell.Get<Button>))
        {
            Assert.That(left.IsSet(Button.BackgroundProperty) && Equals(left.Background, selected.Background), Is.False, left.Name);
            Assert.That(left.GetVisualDescendants().OfType<PmIcon>().First().Foreground, Is.Not.EqualTo(selected.GetVisualDescendants().OfType<PmIcon>().First().Foreground), left.Name);
        }
    }

    [AvaloniaTest]
    public async Task TheSidebar_CollapsesToIconsAndBack()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Pump();
        var full = shell.BoundsInWindow(shell.Get<Border>("TabBar")).Width;

        shell.Click(shell.Get<Button>("SidebarToggle"));
        shell.Pump();
        var narrow = shell.BoundsInWindow(shell.Get<Border>("TabBar")).Width;
        var labels = shell.Get<Border>("TabBar").GetVisualDescendants().OfType<TextBlock>().Where(text => text is not PmIcon && text.IsEffectivelyVisible);
        Assert.That(narrow, Is.LessThan(full / 2));
        Assert.That(labels, Is.Empty, "icons alone");

        shell.Click(shell.Get<Button>("SidebarToggle"));
        shell.Pump();
        Assert.That(shell.BoundsInWindow(shell.Get<Border>("TabBar")).Width, Is.EqualTo(full));

        shell.Window.Width = 900;
        shell.Pump();
        Assert.That(shell.Get<Button>("SidebarToggle").IsVisible, Is.False, "a small window has no room for the names");
    }

    [AvaloniaTest]
    public async Task TheLyricsOfAWideWindow_StandBesideTheCover_AndOneStepBackLeavesThePlayer()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Facts.Lyrics[1] = new LyricsText(null, "[00:05.00]Первая\n[00:10.00]Вторая");
        shell.Playback.StartAlbum();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);

        shell.Click("WideLyrics");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine0") is not null);
        shell.Pump();
        var cover = shell.BoundsInWindow(shell.Get<Artwork>("NowPlayingCover"));
        var words = shell.BoundsInWindow(shell.Get<ScrollViewer>("LyricsScroll"));
        var bar = shell.BoundsInWindow(shell.Get<Border>("MiniSlot"));
        Assert.Multiple(() =>
        {
            Assert.That(words.X, Is.GreaterThanOrEqualTo(cover.Right));
            Assert.That(words.Bottom, Is.LessThanOrEqualTo(bar.Y));
            Assert.That(words.Height, Is.GreaterThan(300));
            Assert.That(shell.Get<Button>("WidePlayPause").IsEffectivelyVisible, Is.True, "the player stays in reach");
        });

        Assert.That(shell.View.HandleBack(), Is.True);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False, "one step back");
        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
    }

    [AvaloniaTest]
    public async Task TheLyricsButtonOfTheWidePlayer_HidesTheLyricsAgain_AndANarrowWindowShowsThemOnTheirPage()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.Playback.StartAlbum();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Click("WideLyrics");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine0") is not null);
        shell.Pump();

        shell.Click("WideLyrics");
        shell.Pump();
        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True, "the player stays");
        Assert.That(shell.Find<Control>("LyricsScroll"), Is.Null);

        shell.Click("WideLyrics");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine0") is not null);
        shell.Window.Width = 400;
        shell.Pump();
        Assert.That(shell.Get<Button>("LyricsClose").IsEffectivelyVisible, Is.True, "the page of the phone");
        Assert.That(shell.BoundsInWindow(shell.Get<ScrollViewer>("LyricsScroll")).Width, Is.EqualTo(400).Within(.5));
    }

    [AvaloniaTest]
    public async Task TheHeaderOfHome_PaintsItsBackdropToTheEdge_AfterTheTabsLeaveTheSide()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Pump();

        var layer = shell.Get<Panel>("HomeHeader").Children.OfType<AmbientBackground>().Single().Children[1];
        Assert.That(shell.BoundsInWindow(layer).X, Is.Zero, "beside the tabs");

        shell.Window.Width = 400;
        shell.Pump();
        Assert.That(shell.BoundsInWindow(layer).X, Is.Zero, "over the tabs");
        Assert.That(shell.BoundsInWindow(layer).Right, Is.EqualTo(400).Within(.5));
    }

    [AvaloniaTest]
    public async Task AWideTurnedPhone_KeepsItsTabsBelow()
    {
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        Assert.That(shell.BoundsInWindow(shell.Get<Border>("TabBar")).Width, Is.EqualTo(1280).Within(.5));
        Assert.That(shell.Find<Button>("WidePrevious")?.IsEffectivelyVisible ?? false, Is.False);
    }

    [AvaloniaTest]
    public async Task TheFullPlayerOfAWideWindow_LeavesTheBarInSight_AndRepeatsNoneOfItsButtons()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();
        shell.Click("WideExpand");
        shell.Pump();
        shell.View.FinishTransitions();
        shell.Pump();

        var view = shell.View.GetVisualDescendants().OfType<NowPlayingView>().Single();
        var page = shell.BoundsInWindow(view);
        var bar = shell.BoundsInWindow(shell.Get<Border>("MiniSlot"));
        var cover = shell.BoundsInWindow(shell.Get<Artwork>("NowPlayingCover"));
        var close = shell.Get<Button>("CollapseButton");
        Assert.Multiple(() =>
        {
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
            Assert.That(shell.Get<Button>("WidePlayPause").IsEffectivelyVisible, Is.True);
            Assert.That(page.Bottom, Is.EqualTo(bar.Y).Within(.5));
            foreach (var name in new[] { "NowPlayingPlayPause", "NextButton", "PreviousButton", "ShuffleButton", "RepeatButton", "QueueButton", "TimerButton", "OutputButton", "FavoriteToggle" })
                Assert.That(shell.Find<Button>(name)?.IsEffectivelyVisible ?? false, Is.False, name);
            Assert.That(shell.BoundsInWindow(shell.Get<Button>("TitleButton")).X, Is.GreaterThan(cover.Right), "the names stand beside the cover");
            Assert.That(((PmIcon)close.Content!).Text, Is.EqualTo(Icons.Close));
            Assert.That(shell.BoundsInWindow(close).Right, Is.EqualTo(page.Right).Within(8), "the cross is in the corner");
        });

        shell.Click("WideExpand");
        shell.Pump();
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False, "the same button closes it");
    }

    [AvaloniaTest]
    public async Task TheFullPlayer_GetsItsOwnButtonsBack_InAWindowMadeNarrow()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Shell.OpenNowPlaying();
        shell.Pump();
        shell.View.FinishTransitions();
        shell.Window.Width = 400;
        shell.Pump();

        var view = shell.View.GetVisualDescendants().OfType<NowPlayingView>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(shell.BoundsInWindow(view).Height, Is.EqualTo(800).Within(.5));
            foreach (var name in new[] { "NowPlayingPlayPause", "NextButton", "QueueButton", "FavoriteToggle", "CollapseButton" })
                Assert.That(shell.Get<Button>(name).IsEffectivelyVisible, Is.True, name);
            Assert.That(shell.Get<Button>("TimerButton").IsEffectivelyVisible, Is.False, "the sleep timer belongs to the phone");
        });

        shell.Window.Width = 1280;
        shell.Pump();
        Assert.That(shell.Get<Button>("NowPlayingPlayPause").IsEffectivelyVisible, Is.False);
        Assert.That(shell.Get<Button>("WidePlayPause").IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task TheArtistInTheBarOfAWideWindow_IsALink_AndTheRestOfTheBarOpensThePlayer()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();
        var asked = 0;
        shell.View.GetVisualDescendants().OfType<MiniPlayerView>().Single().ArtistRequested += () => asked++;
        var artist = shell.BoundsInWindow(shell.Get<TextBlock>("MiniArtist"));

        Press(artist.TopLeft + new Point(6, artist.Height / 2));
        Assert.That((asked, shell.Shell.IsNowPlayingOpen), Is.EqualTo((1, false)));

        var title = shell.BoundsInWindow(shell.Get<TextBlock>("MiniTitle"));
        Press(title.TopLeft + new Point(6, title.Height / 2));
        Assert.That((asked, shell.Shell.IsNowPlayingOpen), Is.EqualTo((1, true)));

        void Press(Point at)
        {
            shell.Window.MouseDown(at, Avalonia.Input.MouseButton.Left);
            shell.Window.MouseUp(at, Avalonia.Input.MouseButton.Left);
            shell.Pump();
        }
    }

    [AvaloniaTest]
    public async Task ADragOfTheMouse_IsNoSwipeOnAComputer()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 400);
        shell.Playback.StartAlbum(2);
        shell.Shell.OpenNowPlaying();
        shell.Pump();
        shell.View.FinishTransitions();
        shell.Pump();

        shell.Window.MouseDown(new Point(200, 200), MouseButton.Left);
        shell.Window.MouseMove(new Point(200, 400));
        shell.Window.MouseMove(new Point(200, 700));
        shell.Window.MouseUp(new Point(200, 700), MouseButton.Left);
        shell.Pump();
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }

    [AvaloniaTest]
    public async Task TheBarOfAWideWindow_LikesTheTrack_AndKeepsTheHeartBesideItsName()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        var heart = shell.Get<Button>("WideFavorite");
        var title = shell.BoundsInWindow(shell.Get<TextBlock>("MiniTitle"));
        Assert.That(shell.BoundsInWindow(heart).X, Is.GreaterThanOrEqualTo(title.Right));
        heart.RaiseEvent(new(Button.ClickEvent));
        ShellHarness.PumpUntil(() => shell.NowPlaying.Favorite.IsFavorite);
        Assert.That(((PmIcon)heart.Content!).IsFilled, Is.True);
    }

    [AvaloniaTest]
    public async Task ASuggestedTrackOfTheWideBar_HasTheThumbDownAndTheDownload_AndItsHeartComesInPlaceOfTheDownload()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280, network: true, recommendations: true);
        shell.Network!.Add("Чужая песня", "Чужой");
        shell.Playback.Engine.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.MyRadio, null, "Моё радио"), [-1, 2]));
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == -1);
        shell.Pump();
        var (dislike, download, heart) = (shell.Get<Button>("WideDislike"), shell.Get<Button>("WideDownload"), shell.Get<Button>("WideFavorite"));
        Assert.That((dislike.IsVisible, download.IsVisible, heart.IsVisible), Is.EqualTo((true, true, false)));
        var place = shell.BoundsInWindow(download);

        dislike.RaiseEvent(new(Button.ClickEvent));
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 2);
        shell.Pump();
        Assert.That((await shell.Recommendations!.Reactions.GivenAsync(-1))?.Reaction, Is.EqualTo(Core.Recommendations.Control.TasteReaction.LessLike));
        Assert.That((dislike.IsVisible, download.IsVisible, heart.IsVisible), Is.EqualTo((false, false, true)));
        Assert.That(shell.BoundsInWindow(heart).Center.X, Is.EqualTo(place.Center.X).Within(1));
    }

    [AvaloniaTest]
    public async Task TheAnswersOfTheWideBar_StayInTheirPlace_WhateverTheLengthOfTheTitle()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();
        var title = shell.Get<TextBlock>("MiniTitle");
        var heart = shell.BoundsInWindow(shell.Get<Button>("WideFavorite"));

        foreach (var text in new[] { "A", new string('W', 80) })
        {
            title.Text = text;
            shell.Pump();
            Assert.That(shell.BoundsInWindow(shell.Get<Button>("WideFavorite")), Is.EqualTo(heart));
            Assert.That(shell.BoundsInWindow(title).Right, Is.LessThanOrEqualTo(heart.X));
        }
    }

    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("Отменить всё")]
    public async Task AMessageOnAComputer_IsAsWideAsItsText_InTheMiddleAboveTheBar(string? action)
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();
        shell.Snackbars.Show(action is null ? new("Ссылка скопирована в буфер обмена") : new("Ссылка скопирована в буфер обмена", ActionLabel: action, Action: () => { }));
        shell.Pump();

        var plate = shell.Get<SnackbarHost>("Snackbars");
        var text = shell.BoundsInWindow(plate.GetVisualDescendants().OfType<TextBlock>().First(part => part.Text == "Ссылка скопирована в буфер обмена"));
        var bounds = shell.BoundsInWindow(plate);
        Assert.Multiple(() =>
        {
            Assert.That(bounds.Width, Is.InRange(360, 640));
            Assert.That(bounds.Center.X, Is.EqualTo(640).Within(1));
            Assert.That(text.Center.Y, Is.EqualTo(bounds.Center.Y).Within(1));
            if (action is null) Assert.That(text.Center.X, Is.EqualTo(bounds.Center.X).Within(1));
            Assert.That(shell.BoundsInWindow(shell.Get<Border>("MiniSlot")).Y - bounds.Bottom, Is.InRange(8, 32));
        });
    }

    [AvaloniaTest]
    [TestCase("Да", 1280, true)]
    [TestCase("Исполнитель с таким длинным именем, что оно не помещается ни в одну кнопку", 1280, true)]
    [TestCase("Да", 420, false)]
    public async Task AMessageWithTwoButtonsOnAComputer_KeepsThemInOneRow_WhileThereIsRoom(string artist, double width, bool oneRow)
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: width);
        shell.Snackbars.Show(new("Учтено", new DesignBehaviorTests.UndoAction(() => { }), "Исключить: " + artist, () => { }));
        shell.Pump();

        var plate = shell.BoundsInWindow(shell.Get<SnackbarHost>("Snackbars"));
        var text = shell.BoundsInWindow(shell.Get<SnackbarHost>("Snackbars").GetVisualDescendants().OfType<TextBlock>().First(part => part.Text == "Учтено"));
        var offer = shell.BoundsInWindow(shell.Get<Button>("SnackbarOffer"));
        var undo = shell.BoundsInWindow(shell.Get<Button>("SnackbarAction"));
        Assert.Multiple(() =>
        {
            Assert.That(plate.Width, Is.InRange(360, 640));
            Assert.That(undo.Right, Is.LessThanOrEqualTo(plate.Right));
            Assert.That(offer.Y, oneRow ? Is.EqualTo(undo.Y).Within(1) : Is.GreaterThanOrEqualTo(undo.Bottom - 1));
            if (!oneRow) return;
            Assert.That(offer.X, Is.GreaterThanOrEqualTo(text.Right));
            Assert.That(undo.X, Is.GreaterThanOrEqualTo(offer.Right));
        });
    }

    [AvaloniaTest]
    public async Task TheFormatInTheWidePlayer_StandsInTheMiddleOfItsFill()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.OpenNowPlaying();
        shell.Pump();

        var button = shell.Get<Button>("FormatButton");
        var fill = shell.BoundsInWindow(button.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(part => part.Name == "PART_ContentPresenter"));
        foreach (var part in button.GetVisualDescendants().OfType<TextBlock>())
            Assert.That(shell.BoundsInWindow(part).Center.Y, Is.EqualTo(fill.Center.Y).Within(1), part.Text);
    }

    [AvaloniaTest]
    public async Task TheMenuOfTheWidePlayer_IsUnderTheRightButton_AndRepeatsNeitherTheNameNorTheSeekLine()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        shell.Pump();
        RightClick(shell, shell.Get<Grid>("CoverHost"));

        var menu = shell.View.GetVisualDescendants().OfType<BottomSheet>().Single(sheet => sheet.IsFloating && sheet.Kind == SheetKind.Menu);
        var rows = menu.GetVisualDescendants().OfType<Button>().Where(row => row.IsEffectivelyVisible).Select(AutomationProperties.GetName).ToList();
        Assert.That(menu.Header.IsVisible, Is.False);
        Assert.That(AutomationProperties.GetName(menu), Does.Contain(shell.Session.Title));
        Assert.That(menu.IsKeyboardFocusWithin, Is.True);
        Assert.That(rows, Does.Contain(ShellTexts.ToAlbum).And.Not.Contain(ShellTexts.SeekBack).And.Not.Contain(ShellTexts.SeekForward));
    }

    [AvaloniaTest]
    public async Task TheQueueOfAWideWindow_StandsBesideThePage_AndLeavesItInReach()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        var queue = shell.Get<Button>("WideQueue");
        queue.RaiseEvent(new(Button.ClickEvent));
        shell.Pump();
        var column = shell.Get<SheetHost>("QueueColumn");
        var bounds = shell.BoundsInWindow(column);
        Assert.Multiple(() =>
        {
            Assert.That(column.IsOpen, Is.True);
            Assert.That(bounds.Right, Is.EqualTo(1280).Within(.5));
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(shell.BoundsInWindow(shell.Get<Border>("MiniSlot")).Y + .5));
            Assert.That(shell.View.Sheets.IsOpen, Is.False, "nothing covers the page");
        });

        queue.RaiseEvent(new(Button.ClickEvent));
        shell.Pump();
        Assert.That(column.IsOpen || column.IsVisible, Is.False);
    }

    [AvaloniaTest]
    [TestCase(1280)]
    [TestCase(400)]
    public async Task ThePlayerAndTheQueueOfAComputer_HaveNoThreeDots_AndKeepTheMenuUnderTheRightButton(double width)
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: width, height: 900);
        shell.Playback.StartAlbum(2);
        shell.Pump();
        Assert.That(Dots(), Is.Empty, "the bar");
        // The bar of a narrow window slides in.
        ShellHarness.Wait(TimeSpan.FromMilliseconds(500));
        RightClick(shell, shell.Get<TextBlock>("MiniTitle"));
        Assert.That(shell.Menu.Shown, Is.EqualTo(new[] { (shell.Session.Current!.TrackId, TrackMenuContext.NowPlaying) }));

        shell.OpenNowPlaying();
        shell.Pump();
        Assert.That(Dots(), Is.Empty, "the player");
        shell.Click("NowPlayingToPlaylist");
        Assert.That(shell.Menu.ToPlaylist, Is.EqualTo(new[] { shell.Session.Current!.TrackId }));
        shell.Get<Button>("CollapseButton").Focus();
        shell.Window.KeyPressQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
        shell.Pump();
        Assert.That(shell.View.Sheets.IsOpen, Is.True, "Shift+F10");
        shell.View.Sheets.TryCloseTop();
        ShellHarness.RunUntil(() => !shell.View.Sheets.IsOpen);

        shell.Click(width > 1000 ? "WideQueue" : "QueueButton");
        shell.Pump();
        Assert.That(Dots(), Is.Empty, "the queue");
        RightClick(shell, Row(shell, Upcoming(shell)[1]));
        ShellHarness.PumpUntil(() => shell.View.IsQueueRowMenuOpen);

        IEnumerable<string?> Dots() => shell.View.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && button.Content is PmIcon { Text: Icons.MoreVert }).Select(AutomationProperties.GetName);
    }

    [AvaloniaTest]
    public async Task TheQueueOfAComputer_RemovesWithTheCrossAndDelete_AndMovesWithAltAndTheArrows()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280, height: 900);
        shell.Playback.StartAlbum(2);
        shell.Pump();
        shell.Click("WideQueue");
        shell.Pump();
        var rows = Upcoming(shell);
        var cross = Row(shell, rows[0]).GetVisualDescendants().OfType<Button>().Single(button => button.Name == "QueueRowRemove");
        Assert.That(AutomationProperties.GetName(cross), Does.StartWith(ShellTexts.Remove + ": "));

        shell.Click(cross);
        ShellHarness.PumpUntil(() => Focused() == rows[1]);
        shell.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Alt);
        ShellHarness.PumpUntil(() => Upcoming(shell)[0] == rows[2] && Focused() == rows[1]);
        shell.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        ShellHarness.PumpUntil(() => Upcoming(shell)[0] == rows[1] && Focused() == rows[1]);
        // The menu under the right button leaves the focus in its row, wherever it was before.
        RightClick(shell, Row(shell, rows[2]));
        ShellHarness.PumpUntil(() => shell.View.IsQueueRowMenuOpen);
        shell.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        ShellHarness.PumpUntil(() => !shell.View.IsQueueRowMenuOpen && Focused() == rows[2]);
        Row(shell, rows[1]).GetVisualDescendants().OfType<Button>().First(button => button.Name == "QueuePlay").Focus();
        for (var time = 0; time < 2; time++)
        {
            shell.Window.KeyPressQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
            ShellHarness.PumpUntil(() => shell.View.IsQueueRowMenuOpen);
            shell.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            ShellHarness.PumpUntil(() => !shell.View.IsQueueRowMenuOpen && Focused() == rows[1]);
        }

        shell.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        ShellHarness.PumpUntil(() => Upcoming(shell)[0] == rows[2] && Focused() == rows[2]);

        long? Focused() => (shell.Window.FocusManager?.GetFocusedElement() as Visual)?.GetVisualAncestors().OfType<Control>()
            .Select(control => control.Name).FirstOrDefault(name => name?.StartsWith("QueueRow", StringComparison.Ordinal) == true) is { } name ? long.Parse(name["QueueRow".Length..]) : null;
    }

    [AvaloniaTest]
    public async Task ATrackNameInANarrowWindow_OpensTheAlbum()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 400);
        shell.Playback.StartAlbum(2);
        shell.OpenNowPlaying();
        shell.Pump();
        shell.Click("TitleButton");
        ShellHarness.PumpUntil(() => shell.Shell.SelectedTab.Stack.Top.Target is AlbumRef);
    }

    private static long[] Upcoming(ShellHarness shell) => [.. shell.Session.Queue.Upcoming.Select(entry => entry.EntryId)];

    private static Control Row(ShellHarness shell, long entry) => shell.Get<Control>("QueueRow" + entry);

    private static void RightClick(ShellHarness shell, Control control)
    {
        var at = shell.BoundsInWindow(control).Center;
        shell.Window.MouseDown(at, MouseButton.Right);
        shell.Window.MouseUp(at, MouseButton.Right);
        shell.Pump();
    }

    [AvaloniaTest]
    public async Task AWindowMadeNarrow_ClosesTheQueueColumn()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();
        shell.Get<Button>("WideQueue").RaiseEvent(new(Button.ClickEvent));
        shell.Pump();

        shell.Window.Width = 400;
        shell.Pump();
        Assert.That(shell.Get<SheetHost>("QueueColumn").IsVisible, Is.False);
    }
}
