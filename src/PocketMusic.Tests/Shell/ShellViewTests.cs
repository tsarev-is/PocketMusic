using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Sync;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The tabs, their stacks, the repeated touch, the entry to «Поиск», the navigation into the current tab, the insets and the
/// gate without access.
/// </summary>
public sealed class ShellViewTests
{
    [AvaloniaTest]
    public async Task WidgetOpensTheRestoredTrackOrTheRootOfHome()
    {
        await using var harness = ShellHarness.Create();
        var shell = harness.Shell;
        harness.Navigator.Open(new ArtistRef(1));
        shell.SelectTab(TabId.Library);
        shell.OpenFromWidget();
        Assert.That(shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.SelectedTab.Stack.CanPop, Is.False);
        Assert.That(shell.IsNowPlayingOpen, Is.False);

        harness.Playback.StartAlbum(2, play: false);
        harness.Pump();
        shell.OpenFromWidget();
        Assert.That(shell.IsNowPlayingOpen, Is.True);
        Assert.That(harness.Session.Queue.Current?.TrackId, Is.EqualTo(3));
        Assert.That(harness.Playback.State.IsPlaying, Is.False);
    }

    [AvaloniaTest]
    public async Task Launch_ShowsThreeTabsWithHomeSelected_AndTheBarKeepsItsPlaceWhileTheContentScrolls()
    {
        await using var shell = ShellHarness.Create();
        var buttons = shell.Get<Grid>("TabButtons").Children.OfType<Button>().ToList();

        Assert.That(buttons.Select(b => b.Name), Is.EqualTo(new[] { "TabButton.Home", "TabButton.Search", "TabButton.Library" }));
        Assert.That(buttons.Select(AutomationProperties.GetName),
            Is.EqualTo(new[] { "Главная, вкладка, 1 из 3", "Поиск, вкладка, 2 из 3", "Библиотека, вкладка, 3 из 3" }));
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(AutomationProperties.GetItemStatus(buttons[0]), Is.EqualTo("выбрано"));

        var bar = shell.Get<Border>("TabBar");
        var before = shell.BoundsInWindow(bar);
        Assert.That(before.Height, Is.EqualTo(ShellView.TabBarHeight).Within(.5));
        Assert.That(before.Bottom, Is.EqualTo(800).Within(.5));

        // A long list as the library has it: 5 000 rows on a virtualizing panel, scrolled to its end.
        var rows = Enumerable.Range(1, 5_000).Select(i => "Трек " + i).ToList();
        shell.Shell.Show(new ShellPage(rows, _ => new ListBox
        {
            Name = "LongList",
            ItemsSource = rows,
            ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
        }));
        shell.View.FinishTransitions();
        shell.Pump();
        var list = Scroller(shell);
        var end = list.Extent.Height - list.Viewport.Height;
        Assert.That(end, Is.GreaterThan(100_000), "every row counts in the extent");
        list.Offset = new Vector(0, end);
        shell.Pump();
        list.Offset = new Vector(0, list.Extent.Height - list.Viewport.Height);
        shell.Pump();

        var realized = shell.Get<ListBox>("LongList").GetRealizedContainers().ToList();
        Assert.That(realized.Count, Is.LessThan(100), "only the visible rows exist");
        Assert.That(realized.Select(c => (c as ListBoxItem)?.Content), Does.Contain("Трек 5000"));
        Assert.That(shell.BoundsInWindow(bar), Is.EqualTo(before));
        Assert.That(bar.IsEffectivelyVisible, Is.True);
        var last = (Control)realized.Single(c => (c as ListBoxItem)?.Content as string == "Трек 5000");
        Assert.That(shell.BoundsInWindow(last).Bottom, Is.LessThanOrEqualTo(before.Top + .5), "the last row ends above the bar");
    }

    [AvaloniaTest]
    public async Task ReturnToATab_ShowsTheSameAlbumWithTheSameScroll_AndBackLeadsToTheArtist()
    {
        await using var shell = ShellHarness.Create();
        shell.Click("TabButton.Library");
        shell.Navigator.Open(new ArtistRef(1));
        Settle(shell);
        Scroller(shell).Offset = new Vector(0, 1_200);
        shell.Pump();
        shell.Navigator.Open(new AlbumRef(2));
        Settle(shell);
        Scroller(shell).Offset = new Vector(0, 3_000);
        shell.Pump();

        shell.Click("TabButton.Home");
        Settle(shell);
        shell.Click("TabButton.Library");
        Settle(shell);

        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(2)));
        Assert.That(Scroller(shell).Offset.Y, Is.EqualTo(3_000).Within(1));

        Assert.That(shell.View.HandleBack(), Is.True);
        Settle(shell);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new ArtistRef(1)));
        ShellHarness.PumpUntil(() => Scroller(shell).Offset.Y > 0);
        Assert.That(Scroller(shell).Offset.Y, Is.EqualTo(1_200).Within(1));
    }

    [AvaloniaTest]
    public async Task ChangingTheTab_IsACrossFadeWithoutHaptics()
    {
        await using var shell = ShellHarness.Create();

        shell.Click("TabButton.Library");

        Assert.That(shell.View.LastTabTransition, Is.EqualTo(TransitionKind.CrossFade));
        Assert.That(new PageTransition(TransitionKind.CrossFade).Duration, Is.EqualTo(TimeSpan.FromMilliseconds(180)));
        Assert.That(shell.Haptics.Performed, Is.Empty);
        Assert.That(shell.View.TabPanel(shell.Shell.SelectedTab).IsVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task RepeatedTouch_DeepInTheStack_ShowsTheRoot()
    {
        await using var shell = ShellHarness.Create();
        shell.Click("TabButton.Library");
        shell.Navigator.Open(new ArtistRef(1));
        shell.Navigator.Open(new AlbumRef(2));
        Settle(shell);

        shell.Click("TabButton.Library");
        Settle(shell);

        Assert.That(shell.Shell.SelectedTab.Stack.Pages, Has.Count.EqualTo(1));
        Assert.That(shell.Find<Control>("HeaderText")?.IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task PushThenAnImmediateBack_KeepsTheRootPageInTheTree()
    {
        await using var shell = ShellHarness.Create();
        var tab = shell.Shell.SelectedTab;
        var root = tab.Stack.Root.View!;

        shell.Click("SettingsButton");
        Assert.That(shell.View.HandleBack(), Is.True);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(500));
        shell.Pump();

        Assert.That(tab.Stack.Pages, Has.Count.EqualTo(1));
        Assert.That(shell.View.TabPanel(tab).Children, Does.Contain(root));
        Assert.That(shell.View.TabPanel(tab).Children, Has.Count.EqualTo(1), "the settings page left");
        Assert.That(root.IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task AClosedPage_LeavesNothingInTheNameScopeOfTheShell()
    {
        await using var shell = ShellHarness.Create();
        var tab = shell.Shell.SelectedTab;
        shell.Click("SettingsButton");
        shell.View.FinishTransitions();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        var page = tab.Stack.Top.View!;
        var named = page.GetLogicalDescendants().OfType<Control>().Prepend(page).Where(c => !string.IsNullOrEmpty(c.Name)).ToList();
        Assert.That(named.Select(c => c.Name), Is.EquivalentTo(new[] { "TestPage", "TestPageBody", "TestPageField" }));

        Assert.That(shell.View.HandleBack(), Is.True);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));

        Assert.That(page.IsAttachedToVisualTree(), Is.False);
        Assert.That(named.Where(c => NameScope.GetNameScope(shell.View)!.Find(c.Name!) == c).Select(c => c.Name), Is.Empty);
        Assert.That(shell.View.FindControl<Button>("TabButton.Home"), Is.Not.Null, "the permanent parts stay findable");
    }

    [AvaloniaTest]
    public async Task RepeatedTouch_OnTheRoot_ScrollsToTheStart()
    {
        await using var shell = ShellHarness.Create();
        shell.Click("TabButton.Library");
        Settle(shell);
        var root = shell.Shell.SelectedTab.Stack.Root.View!;
        var scroller = root.GetVisualDescendants().OfType<ScrollViewer>().First();
        ((Control)scroller.Content!).MinHeight = 5_000;
        shell.Pump();
        scroller.Offset = new Vector(0, 2_000);
        shell.Pump();

        shell.Click("TabButton.Library");

        Assert.That(scroller.Offset.Y, Is.Zero);
    }

    [AvaloniaTest]
    public async Task RepeatedTouch_OnTheRootOfSearch_FocusesTheQuery()
    {
        var search = new FakeSearchRoot();
        await using var shell = ShellHarness.Create(search: search);
        shell.Click("TabButton.Search");
        Settle(shell);

        shell.Click("TabButton.Search");

        Assert.That(search.Focused, Is.EqualTo(1));
        Assert.That(search.ScrolledToTop, Is.Zero);
    }

    [AvaloniaTest]
    public async Task EnteringSearch_DoesNotFocusTheQuery_AndKeepsTheQueryAndTheScroll()
    {
        var search = new FakeSearchRoot();
        await using var shell = ShellHarness.Create(search: search);
        shell.Click("TabButton.Search");
        Settle(shell);
        var query = shell.Get<TextBox>("SearchQuery");
        query.Text = "Земфира";
        var list = shell.Get<ScrollViewer>("SearchScroll");
        list.Offset = new Vector(0, 900);
        shell.Pump();

        shell.Click("TabButton.Home");
        Settle(shell);
        shell.Click("TabButton.Search");
        Settle(shell);

        Assert.That(search.Focused, Is.Zero);
        Assert.That(shell.Window.FocusManager?.GetFocusedElement(), Is.Not.SameAs(query));
        Assert.That(shell.Get<TextBox>("SearchQuery").Text, Is.EqualTo("Земфира"));
        Assert.That(shell.Get<ScrollViewer>("SearchScroll").Offset.Y, Is.EqualTo(900).Within(1));
    }

    [AvaloniaTest]
    public async Task OpeningFromSearch_PushesIntoTheStackOfSearch()
    {
        await using var shell = ShellHarness.Create(search: new FakeSearchRoot());
        shell.Click("TabButton.Search");

        Assert.That(shell.Navigator.Open(new AlbumRef(5)), Is.True);
        Settle(shell);

        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(5)));
        Assert.That(shell.Shell.Tabs.Single(t => t.Id == TabId.Home).Stack.Pages, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task OpeningFromNowPlaying_ClosesTheLayerFirst_AndPushesIntoTheCurrentTab()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Artists[1] = [new(42, "Artist")];
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.CanOpenArtist);

        shell.NowPlaying.OpenArtist();
        Settle(shell);

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new ArtistRef(42)));
    }

    [TestCase(false)]
    [TestCase(true)]
    [AvaloniaTest]
    public async Task ATrackOfTwoArtistsAsksWhichOfThemToOpen(bool fromTheMenu)
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Artists[1] = [new(4, "K.R.A"), new(121, "Dessar")];
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.CanOpenArtist);

        if (fromTheMenu)
        {
            shell.Click("NowPlayingMenuButton");
            Press(ShellTexts.ToArtist);
        }
        else
        {
            shell.Click("ArtistButton");
            shell.Pump();
        }

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True, "nothing opens before the choice");
        Assert.That(Rows(), Is.EqualTo(new[] { "K.R.A", "Dessar" }));

        Press("Dessar");
        Settle(shell);

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new ArtistRef(121)));

        void Press(string label)
        {
            shell.Pump();
            shell.Click(shell.Window.GetVisualDescendants().OfType<BottomSheet>().Last().GetVisualDescendants().OfType<Button>()
                .Single(button => button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == label)));
            shell.Pump();
        }

        IEnumerable<string?> Rows() => shell.Window.GetVisualDescendants().OfType<BottomSheet>().Last().GetVisualDescendants().OfType<Button>()
            .Select(button => button.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text).Where(text => text is "K.R.A" or "Dessar");
    }

    [AvaloniaTest]
    public async Task TheFactsOfThePreviousTrackGoAtOnceAndDoNotComeBackWhenTheNewOnesCannotBeRead()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Artists[1] = [new(42, "Artist")];
        shell.Facts.Details[1] = new(1, "/music/A/01.flac", 1024, 1, "share", "flac", "FLAC", 900, 44100, 16, 2, null, null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.CanOpenArtist);

        Assert.That(shell.NowPlaying.FormatText, Is.Not.Empty);

        var gate = shell.Facts.DetailsGate = new TaskCompletionSource();
        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 2);
        shell.Pump();
        Assert.That((shell.NowPlaying.CanOpenArtist, shell.NowPlaying.Artists.Count, shell.NowPlaying.FormatText), Is.EqualTo((false, 0, string.Empty)), "while they are read");

        shell.Facts.LyricsFail = true;
        gate.SetResult();
        shell.Pump();
        Assert.That((shell.NowPlaying.CanOpenArtist, shell.NowPlaying.Artists.Count, shell.NowPlaying.FormatText), Is.EqualTo((false, 0, string.Empty)));
    }

    [AvaloniaTest]
    public async Task TabContentCannotPaintIntoTheStatusBar()
    {
        await using var shell = ShellHarness.Create(theme: Avalonia.Styling.ThemeVariant.Light);
        shell.View.Insets.Override(new Thickness(0, 36, 0, 24));
        var overflow = new Border
        {
            Background = Avalonia.Media.Brushes.Magenta,
            RenderTransform = new Avalonia.Media.TranslateTransform(0, -30),
        };
        shell.Navigator.Pages.Register<SettingsRef>(_ => new object(), _ => new Grid { Children = { overflow } });
        shell.Navigator.Open(new SettingsRef());
        shell.View.FinishTransitions();
        shell.Pump();

        using var frame = SkiaSharp.SKBitmap.Decode(DesignTestApp.Frame(shell.Window));
        Assert.That(shell.BoundsInWindow(shell.Get<Control>("ContentArea")).Top, Is.EqualTo(36).Within(1));
        Assert.That(frame.GetPixel(180, 20), Is.Not.EqualTo(SkiaSharp.SKColors.Magenta));
        Assert.That(frame.GetPixel(180, 90), Is.EqualTo(SkiaSharp.SKColors.Magenta));
    }

    [AvaloniaTest]
    public async Task Insets_KeepTheRootAndNowPlayingControlsOutsideTheSystemBars()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.View.Insets.Override(new Thickness(0, 48, 0, 40));
        shell.Pump();

        Assert.That(shell.BoundsInWindow(shell.Get<Border>("TabBar").Child!).Bottom, Is.LessThanOrEqualTo(800 - 40 + .5));
        Assert.That(shell.BoundsInWindow(shell.Get<Button>("SettingsButton")).Top, Is.GreaterThanOrEqualTo(48 - .5));

        shell.OpenNowPlaying();
        foreach (var button in shell.Get<Control>("NowPlaying").GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
        {
            var bounds = shell.BoundsInWindow(button);
            Assert.That(bounds.Top, Is.GreaterThanOrEqualTo(48 - .5), button.Name);
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(800 - 40 + .5), button.Name);
        }
    }

    [AvaloniaTest]
    public async Task TheSafeArea_IsReadAgainWhenTheSizeChanges_AndAvaloniaDoesNotPadTheShellAsWell()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();

        // At startup Avalonia reports the insets in pixels (scaling 1) and later converts them without a notice.
        var safe = new Thickness(0, 136, 0, 63);
        shell.View.Insets.UseSource(() => safe);
        shell.Window.Width = 361;
        shell.Pump();
        safe = new Thickness(0, 51.8, 0, 24);
        shell.Window.Width = 360;
        shell.Pump();

        Assert.That(TopLevel.GetAutoSafeAreaPadding(shell.View), Is.False, "the main view does not get Avalonia's padding too");
        Assert.That(shell.View.Padding, Is.EqualTo(default(Thickness)));
        Assert.That(shell.BoundsInWindow(shell.Get<Control>("ContentArea")).Top, Is.EqualTo(51.8).Within(.5), "the root starts under the status bar");
        var bar = shell.Get<Border>("TabBar");
        Assert.That(bar.Padding.Bottom, Is.EqualTo(24).Within(.5), "only the real inset under the tab labels");
        Assert.That(shell.BoundsInWindow(bar).Bottom, Is.EqualTo(800).Within(.5), "the bar's background reaches the bottom edge");

        shell.OpenNowPlaying();
        Assert.That(shell.BoundsInWindow(shell.Get<Control>("NowPlaying")), Is.EqualTo(new Rect(0, 0, 360, 800)), "the backdrop runs under both bars");
    }

    [AvaloniaTest]
    public async Task TheThreeRoots_HaveALeftTitle16DpUnderTheStatusBar_AndTheStripUnderIt()
    {
        await using var shell = ShellHarness.Create();
        shell.View.Insets.Override(new Thickness(0, 52, 0, 24));
        shell.Pump();

        var tops = new List<double>();
        foreach (var tab in new[] { "Home", "Search", "Library" })
        {
            shell.Click("TabButton." + tab);
            ShellHarness.Wait(TimeSpan.FromMilliseconds(250));
            shell.Pump();
            var header = shell.View.GetVisualDescendants().OfType<RootHeader>().Single(h => h.IsEffectivelyVisible);
            var title = shell.BoundsInWindow(header.Title);
            var lineTop = title.Top + (title.Height - header.Title.FontSize * 1.2) / 2;

            Assert.That(header.Title.Classes, Does.Contain("TextTitle1"), tab);
            Assert.That(title.Left, Is.EqualTo(16).Within(.5), tab + ": left-aligned on the page margin");
            Assert.That(lineTop - 52, Is.InRange(12, 20), tab + ": 16 dp under the status bar");
            var strip = shell.BoundsInWindow(shell.Get<Control>("StatusSlot"));
            Assert.That(strip.Top, Is.GreaterThanOrEqualTo(title.Bottom - .5), tab + ": the strip under the title");
            tops.Add(title.Top);
        }

        Assert.That(tops, Is.All.EqualTo(tops[0]).Within(.5), "the titles of the tabs stand on one line");
    }

    [AvaloniaTest]
    public async Task ARecreatedActivity_BuildsANewShellOnTheSameModel_WhileTheOldOneStillHoldsThePages()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var home = shell.Shell.SelectedTab.Stack.Top.View!;
        Assert.That(home.Parent, Is.Not.Null);

        // Android recreates the activity (a change of the navigation mode): a new shell, the same view models and pages.
        ShellView? again = null;
        Assert.DoesNotThrow(() => again = new ShellView { DataContext = shell.Shell });
        var window = new Window { Content = again, Width = 360, Height = 800 };
        window.Show();
        shell.Pump();

        var rebuilt = again!;
        Assert.That(rebuilt.GetVisualDescendants(), Does.Contain(home), "the page moved into the new shell");
        Assert.That(rebuilt.GetVisualDescendants().OfType<Control>().Any(c => c.Name == "MiniPlayer" && c.IsEffectivelyVisible), Is.True);
        window.Close();
    }

    [AvaloniaTest]
    public async Task Lyrics_TakeTheSafeAreaTheSystemCorrectedWithoutANotice()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        var safe = new Thickness(0, 136, 0, 63);
        shell.View.Insets.UseSource(() => safe);
        shell.Window.Width = 361;
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        safe = new Thickness(0, 51.8, 0, 24);

        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsLyricsOpen);
        shell.View.FinishTransitions();
        shell.Pump();

        Assert.That(shell.BoundsInWindow(shell.Get<Control>("LyricsClose")).Top, Is.InRange(51.8, 80));
    }

    [AvaloniaTest]
    public async Task ADeviceListThatFailsAfterAnotherSheetOpened_SaysNothingOverIt()
    {
        ShellHarness? opened = null;
        var other = new BottomSheet(Player.PlayerSheets.Header("Другое"), new Border());
        var remote = new RemotePlayback(DispatchProxy.Create<ILocalPlayer, SilentPlayer>(), () =>
        {
            opened!.View.Sheets.Show(other);
            throw new IOException("test");
        }, new(), act => act(), NullLogger<RemotePlayback>.Instance);
        await using var shell = opened = ShellHarness.Create(remote: remote);
        shell.StartAlbum();
        shell.OpenNowPlaying();

        shell.NowPlaying.OpenLayer(Player.NowPlayingLayer.Output);
        shell.Pump();

        Assert.That(shell.View.Sheets.Current, Is.SameAs(other));
        Assert.That(shell.Snackbars.Current, Is.Null);
    }

    [AvaloniaTest]
    public async Task ADeviceListThatCannotBeRead_IsToldInsteadOfEndingTheApp()
    {
        var remote = new RemotePlayback(DispatchProxy.Create<ILocalPlayer, SilentPlayer>(), () => throw new IOException("test"), new(), act => act(),
            NullLogger<RemotePlayback>.Instance);
        await using var shell = ShellHarness.Create(remote: remote);
        shell.StartAlbum();
        shell.OpenNowPlaying();

        shell.NowPlaying.OpenLayer(Player.NowPlayingLayer.Output);
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);

        Assert.That(shell.Snackbars.Current?.Text, Is.EqualTo(PocketMusic.Resources.Strings.LibActionFailed));
        Assert.That(shell.View.Sheets.IsOpen, Is.False);
    }

    /// <summary>
    /// A player nobody listens to.
    /// </summary>
    public class SilentPlayer : DispatchProxy
    {
        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    [AvaloniaTest]
    public async Task TheShade_ClosesTheSheetWhenTheFingerLifts_NotWhenItComesDown()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        shell.NowPlaying.OpenLayer(Player.NowPlayingLayer.Queue);
        shell.Pump();
        var point = new Point(3, 20);

        // A back gesture from the edge starts with a press the system then takes away: the press alone closes nothing.
        shell.Window.MouseDown(point, MouseButton.Left);
        shell.Pump();
        Assert.That(shell.View.Sheets.IsOpen, Is.True);

        shell.Window.MouseUp(point, MouseButton.Left);
        shell.Pump();
        Assert.That(shell.View.Sheets.IsOpen, Is.False, "a tap on the shade closes the sheet");
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }

    [AvaloniaTest]
    public async Task Keyboard_LiftsTheFooterOfTheSheet()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        shell.NowPlaying.OpenLayer(Player.NowPlayingLayer.Queue);
        shell.Pump();
        shell.Click("QueueSave");
        var save = shell.Get<Button>("PlaylistSaveButton");

        shell.View.Insets.Override(default, keyboard: 300);
        shell.Pump();

        Assert.That(shell.BoundsInWindow(save).Bottom, Is.LessThanOrEqualTo(800 - 300 + .5));
    }

    [AvaloniaTest]
    public async Task Keyboard_ShrinksTheTabContent_AndScrollsTheFocusedFieldAboveIt()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Navigator.Open(new AlbumRef(3));
        Settle(shell);
        var field = ShellHarness.Find<TextBox>(shell.View, "TestPageField")!;
        Assert.That(shell.BoundsInWindow(field).Bottom, Is.GreaterThan(800 - 300), "the keyboard would cover it");
        field.Focus();
        shell.Pump();

        shell.View.Insets.Override(default, keyboard: 300);
        shell.Pump();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));

        Assert.That(shell.BoundsInWindow(shell.Get<Control>("ContentArea")).Bottom, Is.LessThanOrEqualTo(800 - 300 + .5));
        Assert.That(shell.BoundsInWindow(field).Bottom, Is.LessThanOrEqualTo(800 - 300 + .5));
        Assert.That(field.IsFocused, Is.True);

        shell.View.Insets.Override(default);
        shell.Pump();
        Assert.That(shell.BoundsInWindow(shell.Get<Control>("ContentArea")).Bottom, Is.GreaterThan(800 - 300));
    }

    [AvaloniaTest]
    public async Task NarrowShellAtLargeTypeReservesTheCutoutMiniPlayerAndNavigationBar()
    {
        await using var shell = ShellHarness.Create(width: 280, fontScale: 1.3);
        shell.View.Insets.Override(new Thickness(12, 24, 8, 24));
        shell.StartAlbum();
        shell.Navigator.Open(new AlbumRef(3));
        Settle(shell);

        var content = shell.Get<Control>("ContentArea");
        var mini = shell.Get<Control>("MiniPlayer");
        var tabs = shell.Get<Border>("TabBar");
        Assert.Multiple(() =>
        {
            var page = shell.BoundsInWindow(content);
            var player = shell.BoundsInWindow(mini);
            Assert.That(page.Top, Is.GreaterThanOrEqualTo(24 - .5));
            Assert.That(page.Left, Is.GreaterThanOrEqualTo(12 - .5));
            Assert.That(page.Right, Is.LessThanOrEqualTo(280 - 8 + .5));
            Assert.That(page.Bottom, Is.LessThanOrEqualTo(player.Top + .5));
            Assert.That(player.Bottom, Is.LessThanOrEqualTo(shell.BoundsInWindow(tabs).Top + .5));
            Assert.That(shell.BoundsInWindow(shell.Get<Grid>("TabButtons")).Bottom, Is.LessThanOrEqualTo(800 - 24 + .5));
        });

        var field = shell.Get<TextBox>("TestPageField");
        field.Focus();
        shell.View.Insets.Override(new Thickness(12, 24, 8, 24), keyboard: 300);
        shell.Pump();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        Assert.That(shell.BoundsInWindow(content).Bottom, Is.LessThanOrEqualTo(800 - 300 + .5));
        Assert.That(shell.BoundsInWindow(field).Bottom, Is.LessThanOrEqualTo(800 - 300 + .5));
    }

    [AvaloniaTest]
    public async Task Sheets_KeepTheirContentInsideTheSafeAreaAtTheSides()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.View.Insets.Override(new Thickness(40, 24, 32, 16));
        shell.Pump();
        shell.OpenNowPlaying();
        shell.NowPlaying.OpenLayer(Player.NowPlayingLayer.Queue);
        shell.Pump();
        var sheet = shell.View.GetVisualDescendants().OfType<BottomSheet>().Single(s => s.IsEffectivelyVisible);

        Assert.That((sheet.Padding.Left, sheet.Padding.Right), Is.EqualTo((16d + 40, 16d + 32)));
        Assert.That(sheet.Bounds.Height, Is.LessThanOrEqualTo(800 - 24 + .5));
    }

    [AvaloniaTest]
    public async Task TheSystemGestureArea_KeepsTheSwipesAndTheSeekBar_AndFollowsALiveChange()
    {
        await using var shell = ShellHarness.Create();
        var insets = new MutableGestureInsets();
        shell.View.GestureInsets = insets;
        shell.StartAlbum();
        var mini = shell.Get<Player.MiniPlayerView>("MiniPlayer");
        var open = shell.BoundsInWindow(mini.OpenButton);
        var start = new Point(open.Left + 12, open.Center.Y);

        bool MiniFollows()
        {
            shell.Window.MouseDown(start, MouseButton.Left);
            shell.Window.MouseMove(start + new Vector(30, 0));
            shell.Window.MouseMove(start + new Vector(60, 0));
            shell.Pump();
            var follows = mini.Swipe.Offset != 0;
            mini.Swipe.Cancel();
            shell.Window.MouseUp(start + new Vector(60, 0), MouseButton.Left);
            shell.Pump();
            return follows;
        }

        Assert.That(MiniFollows(), Is.True, "outside the area the mini player follows the finger");
        insets.Current = new GestureInsets(24, 0, 24, 0);
        Assert.That(MiniFollows(), Is.False, "the back gesture area at the left edge belongs to the system");

        shell.OpenNowPlaying();
        var view = shell.Get<Player.NowPlayingView>("NowPlaying");
        var cover = shell.BoundsInWindow(view.CoverHost);
        insets.Current = new GestureInsets(cover.Left + 20, 0, 0, 0);
        var press = new Point(cover.Left + 10, cover.Center.Y);
        shell.Window.MouseDown(press, MouseButton.Left);
        shell.Window.MouseMove(press + new Vector(40, 0));
        shell.Window.MouseMove(press + new Vector(80, 0));
        shell.Pump();
        Assert.That(view.CoverSwipe.Offset, Is.Zero, "the cover does not follow a swipe from the area");
        shell.Window.MouseUp(press + new Vector(80, 0), MouseButton.Left);
        shell.Pump();

        var track = (Control)shell.Get<SeekBar>("NowPlayingSeek").Children[0];
        var bar = shell.BoundsInWindow(track);
        var from = new Point(bar.Left + 4, bar.Center.Y);
        var to = new Point(bar.Center.X, bar.Center.Y);
        insets.Current = new GestureInsets(bar.Left + 10, 0, 0, 0);
        shell.Window.MouseDown(from, MouseButton.Left);
        shell.Window.MouseMove(to);
        shell.Window.MouseUp(to, MouseButton.Left);
        shell.Pump();
        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("SeekTo", StringComparison.Ordinal)), Is.Empty, "the seek bar lets the system have it");

        insets.Current = default;
        shell.Window.MouseDown(from, MouseButton.Left);
        shell.Window.MouseMove(to);
        shell.Window.MouseUp(to, MouseButton.Left);
        shell.Pump();
        Assert.That(shell.Playback.Calls.Count(c => c.StartsWith("SeekTo", StringComparison.Ordinal)), Is.EqualTo(1), "without the area it seeks");
    }

    private sealed class MutableGestureInsets : ISystemGestureInsets
    {
        public GestureInsets Current { get; set; }

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }

    [AvaloniaTest]
    public async Task WithoutAccess_TheTabsShowTheGate_KeepTheirStacks_AndTheMusicGoesOn()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Click("TabButton.Library");
        shell.Navigator.Open(new AlbumRef(3));
        Settle(shell);

        shell.Library.Storage.HasCollectionAccess = false;
        shell.Status.Set(PocketMusic.Core.Library.CollectionStatus.WaitingForAccess);
        shell.Library.Storage.RaiseChanged();
        ShellHarness.PumpUntil(() => shell.Shell.IsTabContentGated);
        shell.Pump();

        Assert.That(shell.Get<Control>("AccessGate").IsEffectivelyVisible, Is.True);
        Assert.That(shell.Get<Border>("TabBar").IsEffectivelyVisible, Is.True);
        Assert.That(shell.Playback.Player.IsPlaying, Is.True);
        Assert.That(shell.Shell.HandleBack(), Is.True, "back on a gated tab goes to «Главная»");

        shell.Library.Storage.HasCollectionAccess = true;
        shell.Status.Set(PocketMusic.Core.Library.CollectionStatus.Ready);
        shell.Library.Storage.RaiseChanged();
        ShellHarness.PumpUntil(() => !shell.Shell.IsTabContentGated);
        shell.Click("TabButton.Library");
        Settle(shell);

        Assert.That(shell.Get<Control>("AccessGate").IsVisible, Is.False);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(3)));
    }

    private static ScrollViewer Scroller(ShellHarness shell) =>
        shell.Shell.SelectedTab.Stack.Top.View!.GetVisualDescendantsAndSelf().OfType<ScrollViewer>().First();

    private static void Settle(ShellHarness shell)
    {
        shell.View.FinishTransitions();
        shell.Pump();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
        shell.Pump();
    }
}

file static class VisualExtensions
{
    public static IEnumerable<Visual> GetVisualDescendantsAndSelf(this Visual visual) => new[] { visual }.Concat(visual.GetVisualDescendants());
}
