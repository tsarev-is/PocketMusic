using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Lyrics;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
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
        var seek = shell.BoundsInWindow(shell.Get<Control>("NowPlayingSeek"));
        Assert.Multiple(() =>
        {
            Assert.That(words.X, Is.GreaterThanOrEqualTo(cover.Right));
            Assert.That(words.Bottom, Is.LessThanOrEqualTo(seek.Y));
            Assert.That(words.Height, Is.GreaterThan(300));
            Assert.That(shell.Get<Button>("NowPlayingPlayPause").IsEffectivelyVisible, Is.True, "the player stays in reach");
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

        shell.Click("LyricsButton");
        shell.Pump();
        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True, "the player stays");
        Assert.That(shell.Find<Control>("LyricsScroll"), Is.Null);

        shell.Click("LyricsButton");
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
    public async Task ThePlayerOfAComputer_HasNoButtonOfThePhoneForTheOutput()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Shell.OpenNowPlaying();
        shell.Pump();
        shell.View.FinishTransitions();
        shell.Pump();

        var view = shell.View.GetVisualDescendants().OfType<NowPlayingView>().Single();
        Assert.That(view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "OutputButton").IsVisible, Is.False);
        var cover = shell.BoundsInWindow(view.GetVisualDescendants().OfType<Artwork>().First());
        var play = shell.BoundsInWindow(view.GetVisualDescendants().OfType<PlayPauseButton>().First());
        Assert.That(play.X, Is.GreaterThan(cover.Right), "the cover and the controls stand side by side");
    }

    [AvaloniaTest]
    public async Task TheBarOfAWideWindow_LikesTheTrack_AndKeepsTheAnswersBesideItsName()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        var heart = shell.Get<Button>("WideFavorite");
        var title = shell.BoundsInWindow(shell.Get<TextBlock>("MiniTitle"));
        Assert.That(shell.BoundsInWindow(heart).X, Is.GreaterThanOrEqualTo(title.Right));
        Assert.That(shell.Get<Button>("WideLessLike").IsVisible, Is.False, "the owner chose this track");
        heart.RaiseEvent(new(Button.ClickEvent));
        ShellHarness.PumpUntil(() => shell.NowPlaying.Favorite.IsFavorite);
        Assert.That(((PmIcon)heart.Content!).IsFilled, Is.True);
    }

    [AvaloniaTest]
    public async Task TheMenuOfTheWideBar_RepeatsNeitherTheNameNorTheSeekLine()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.StartAlbum();
        shell.Click("WideMenu");
        shell.Pump();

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
