using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Core.Search;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Stats;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.Tests.Recaps;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests;

public sealed class ThemeContrastSweepTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ScreenAndSheetTextMeetsContrast(bool dark)
    {
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var app = Application.Current!;
        var previousTheme = app.RequestedThemeVariant;
        app.RequestedThemeVariant = theme;
        Dispatcher.UIThread.RunJobs();
        try
        {
            var failures = new List<string>();
            void Check(string screen, ShellHarness shell, Visual root, string expected)
            {
                shell.Pump();
                Assert.That(shell.Window.ActualThemeVariant, Is.EqualTo(theme));
                var skipped = new List<string>();
                var samples = Measure(root, skipped.Add).ToArray();
                var counts = string.Join(", ", skipped.GroupBy(reason => reason).Select(group => $"{group.Count()} {group.Key}"));
                var exclusions = skipped.Count == 0 ? "0 skipped" : $"{skipped.Count} skipped ({counts})";
                TestContext.Out.WriteLine($"{screen} in {theme}: {samples.Length} measured, {exclusions}");
                Assert.That(samples.Select(s => s.Text), Does.Contain(expected), $"{screen} in {theme}");
                failures.AddRange(samples.Where(s => s.Ratio < s.Minimum).Select(s => $"{screen} in {theme}: {s}"));
            }

            await CheckSearch(theme, Check);
            await MusicLinkViewTests.CheckResolvedAlbumContrast(theme, (shell, view, expected) =>
            {
                foreach (var label in expected)
                    Check("Resolved music link", shell, view, label);
            });
            await Discography.DiscographyViewTests.CheckNetworkAlbumContrast(theme, (shell, view, expected) =>
            {
                foreach (var label in expected)
                    Check("Network album track", shell, view, label);
            });
            await CheckLibrary(theme, Check);
            await CheckShell(theme, Check);

            using var car = new CarHost { Granted = true };
            await using var driving = CarModeViewTests.Start(car, theme: theme);
            await car.Mode.ToggleAsync();
            car.Connect();
            ShellHarness.RunUntil(() => driving.View.Sheets.Current?.Name == "CarQuestion");
            Check("Car mode question", driving, driving.View.Sheets.Current!, "Да, машина");
            Assert.That(driving.View.HandleBack(), Is.True);

            var playlist = await new PlaylistService(driving.Library.Writer, driving.Library.Time).CreateAsync("В дорогу", [1]);
            await new PinService(driving.Library.Writer).PinAsync(new PinTarget("playlist", playlist));
            driving.StartAlbum();
            car.Mode.OpenManually();
            ShellHarness.RunUntil(() => driving.Get<UniformGrid>("CarTiles").Children.Count == 3);
            Check("Car mode", driving, driving.Get<Control>("CarMode"), "В дорогу");

            if (failures.Count > 0)
                Assert.Fail(string.Join(Environment.NewLine, failures));
        }
        finally
        {
            app.RequestedThemeVariant = previousTheme;
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ThePlayerIsDarkInBothThemes_AndSoAreItsAccents(bool dark)
    {
        var app = (App)Application.Current!;
        var previousTheme = app.RequestedThemeVariant;
        app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Dispatcher.UIThread.RunJobs();
        try
        {
            await using var shell = ShellHarness.Create();
            shell.StartAlbum();
            shell.OpenNowPlaying();
            shell.Playback.Engine.SetShuffle(true);
            shell.Playback.Engine.SetRepeat(Core.Playback.RepeatMode.All);
            shell.Click("FavoriteToggle");
            shell.Pump();

            var accent = AccentResolver.Resolve(app.Theme.Global.Palette, dark: true, app.Theme.ArtworkEnabled);
            var wrong = AccentResolver.Resolve(app.Theme.Global.Palette, dark: false, app.Theme.ArtworkEnabled);
            var painted = shell.Get<NowPlayingView>("NowPlaying").GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible)
                .SelectMany(control => new[]
                {
                    (control as Border)?.Background, (control as TextBlock)?.Foreground, (control as TemplatedControl)?.Foreground,
                    (control as Avalonia.Controls.Shapes.Shape)?.Fill,
                }.OfType<ISolidColorBrush>().Select(brush => (Control: control, brush.Color))).ToList();

            var accents = painted.Where(p => p.Color == Of(accent)).Select(p => p.Control).ToList();
            Assert.That(painted.Where(p => p.Color == Of(wrong)).Select(p => p.Control), Is.Empty, "no accent of the light palette on the dark player");
            Assert.That(accents.Any(c => c.FindAncestorOfType<SeekBar>() is not null), Is.True, "the filled part of the seek bar");
            Assert.That(accents.Any(c => c.FindAncestorOfType<Button>() is { Name: "FavoriteToggle" }), Is.True, "♥");
            Assert.That(accents.OfType<Avalonia.Controls.Shapes.Shape>().Count(), Is.EqualTo(2), "the marks of shuffle and repeat");
            Assert.That(accent.Contrast(Rgb.FromBytes(0x26, 0x2A, 0x33)), Is.GreaterThanOrEqualTo(4.4), "readable on the lightest surface of the player");
        }
        finally
        {
            app.RequestedThemeVariant = previousTheme;
            Dispatcher.UIThread.RunJobs();
        }

        static Color Of(Rgb color) => Color.FromUInt32(0xFF000000 | color.Packed);
    }

    private static async Task CheckSearch(ThemeVariant theme, Action<string, ShellHarness, Visual, string> check)
    {
        var source = new FakeSource
        {
            Results = _ => [Raws.Track("vid00000001", "Creep", "Radiohead"), Raws.Album("MPREb_okcomputer", "OK Computer", "Radiohead")],
        };
        var rig = SearchRig.Start(theme: theme, online: library => OnlineRig.Create(library, source), arrange: library =>
        {
            var track = GoldenCollection.TrackId(library, "Группа крови", "Кино");
            LyricsSearchViewTests.SetLyrics(library, track, new LyricsText("Группа крови на рукаве", null));
        });
        await using var shell = rig.Harness;

        var field = rig.View.Field.Box;
        check("Collection search before typing", shell, shell.View, field.PlaceholderText!);
        field.Text = "земфира";
        ShellHarness.RunUntil(() => rig.Model.State == SearchScreenState.Results);
        check("Collection search", shell, shell.View, "Земфира");

        field.Text = "на рукаве";
        ShellHarness.RunUntil(() => rig.Model.Results?.Query == field.Text);
        await rig.Model.SelectChipAsync(SearchChip.Lyrics);
        ShellHarness.RunUntil(() => shell.Find<TextBlock>("LyricsHitLine") is not null);
        check("Lyrics results", shell, shell.View, "Группа крови");
        check("Lyrics search", shell, shell.Get<TextBlock>("LyricsHitLine"), "на рукаве");

        field.Text = "";
        await rig.Model.SelectModeAsync(SearchMode.FindAndDownload);
        check("Online search before typing", shell, shell.View, field.PlaceholderText!);
        field.Text = "radiohead";
        ShellHarness.RunUntil(() => rig.Model.Query == "radiohead");
        await rig.Model.FindOnlineAsync(SearchTrigger.Find);
        Assert.That(rig.Model.OnlineState, Is.EqualTo(OnlineScreenState.Results));
        check("Online search", shell, shell.View, "Creep");
    }

    private static async Task CheckLibrary(ThemeVariant theme, Action<string, ShellHarness, Visual, string> check)
    {
        var library = new LibraryScreenTests();
        try
        {
            await using var shell = library.Start(theme: theme);
            LibraryScreenTests.Rendered(shell, "Недавно добавлено");
            check("Library", shell, shell.View, "Недавно добавлено");

            Assert.That(shell.Navigator.Open(new AlbumRef(1)), Is.True);
            shell.View.FinishTransitions();
            LibraryScreenTests.Rendered(shell, "Song 000004");
            check("Album", shell, shell.View, "Song 000004");

            var album = LibraryScreenTests.Screen(shell).Model;
            var actions = album.Actions;
            await actions.Playlists.CreateAsync("В дорогу", [1]);
            var tracks = actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: 4));
            await actions.MenuAsync((await tracks.GetPageAsync(0)).Single(), album);
            var menu = shell.View.Sheets.Current!;
            check("Library track menu", shell, menu, Strings.LibActionToPlaylist);
            shell.Click(LibraryScreenTests.Button(menu, Strings.LibActionToPlaylist));
            ShellHarness.RunUntil(() => shell.View.Sheets.Current is { } sheet && sheet != menu &&
                LibraryScreenTests.Find<TextBlock>(sheet, t => t.Text == "В дорогу") is not null);
            check("Add to playlist sheet", shell, shell.View.Sheets.Current!, "В дорогу");
            Assert.That(shell.View.HandleBack(), Is.True);

            Assert.That(shell.Navigator.Open(new ArtistRef(1)), Is.True);
            shell.View.FinishTransitions();
            LibraryScreenTests.Rendered(shell, "Ваше любимое");
            check("Artist", shell, LibraryScreenTests.Screen(shell), "Ваше любимое");

            await SmartPlaylistEditor.OpenAsync(LibraryScreenTests.Screen(shell).Model.Actions);
            check("Smart playlist sheet", shell, shell.View.Sheets.Current!, "Добавлено за 30 дней");
        }
        finally
        {
            library.DisposeServices();
        }
    }

    private static async Task CheckShell(ThemeVariant theme, Action<string, ShellHarness, Visual, string> check)
    {
        await using var shell = ShellHarness.Create(theme: theme, equalizer: true, configureRoots: (h, _) =>
        {
            h.HomeSource.Snapshot = h.HomeSource.Snapshot with
            {
                Continue = [FakeHomeSource.Item(1, "Продолженный альбом")],
                Recent = [FakeHomeSource.Album(1, "Новый альбом")],
            };
            UiCollection.Seed(h.Library).GetAwaiter().GetResult();
        });
        using var settings = new SettingsViewFixture(navigator: shell.Navigator, equalizer: shell.Equalizer);
        shell.Navigator.Pages.Register<SettingsRef>(_ => settings.Model, _ => new SettingsView(settings.Model));
        check("Home", shell, shell.View, "Продолженный альбом");

        void Open(NavRef target)
        {
            Assert.That(shell.Navigator.Open(target), Is.True);
            shell.View.FinishTransitions();
            shell.Pump();
        }

        Open(new SettingsRef());
        check("Settings", shell, shell.View, "Настройки");
        Assert.That(shell.View.HandleBack(), Is.True);
        shell.View.FinishTransitions();

        await shell.Library.Writer.ExecuteAsync(connection =>
        {
            for (var track = 1; track <= 10; track++)
                RecapRig.Play(connection, track, new DateTime(2026, 2, 20, 12, track, 0));
        });
        var recaps = new RecapStore(shell.Library.Writer, shell.Library.Time);
        var recapService = new RecapService(shell.Library.Writer, recaps, shell.Library.Time, shell.Library.Log.For<RecapService>());
        await recapService.RunDueAsync();
        StatisticsView.Register(shell.Navigator.Pages, () => new StatisticsViewModel(
            new StatisticsReader(shell.Library.Writer, shell.Library.Time), shell.Settings, shell.Navigator, shell.Shell, shell.Playback,
            shell.Library.Time, NullLogger<StatisticsViewModel>.Instance, recaps));
        shell.Navigator.Pages.Register<RecapsRef>(target => target, _ => new RecapsView(recaps, shell.Navigator,
            shell.Library.Time, NullLogger<RecapsView>.Instance));
        shell.Navigator.Pages.Register<RecapRef>(
            target => new RecapViewModel(target, recaps, shell.Navigator, shell.Playback, new SharedImageFiles(shell.Library.Root, shell.Library.Time),
                new UnusedImageShare(), shell.Snackbars, shell.Library.Time, NullLogger<RecapViewModel>.Instance),
            model => new RecapView((RecapViewModel)model));
        Open(new StatisticsRef());
        var stats = (StatisticsViewModel)shell.Shell.SelectedTab.Stack.Top.ViewModel;
        ShellHarness.RunUntil(() => stats.State == ReportState.Ready);
        check("Statistics", shell, shell.View, "30 дней");

        Open(new RecapsRef());
        var archive = (RecapsView)shell.Shell.SelectedTab.Stack.Top.View!;
        await archive.Pending;
        var recap = (await recaps.ArchiveAsync()).Single();
        check("Recap archive", shell, shell.View, recap.Title);
        Open(new RecapRef(recap.Id, recap.Period));
        var recapModel = (RecapViewModel)shell.Shell.SelectedTab.Stack.Top.ViewModel;
        ShellHarness.RunUntil(() => recapModel.Cards.Count > 0);
        check("Recap cards", shell, shell.View, recap.Title);

        shell.EqualizerState.ReportOutput(OutputKind.Bluetooth);
        await shell.EqualizerStore.SetAsync(EqualizerSettings.Enabled, true);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        shell.Click("TitleButton");
        check("Now Playing", shell, shell.Get<NowPlayingView>("NowPlaying"), shell.Session.Title);
        shell.Playback.Clock.Advance(NowPlayingView.TitleTipDuration);

        shell.Click("QueueButton");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        check("Queue", shell, shell.View.Sheets.Current!, "Очередь");
        var row = shell.Queue.Rows.First(r => r.IsUpcoming);
        var menuButton = shell.Get<Control>("QueueRow" + row.EntryId)
            .GetVisualDescendants().OfType<Button>().Single(b => b.Name == "QueueRowMenu");
        shell.Click(menuButton);
        ShellHarness.RunUntil(() => shell.View.IsQueueRowMenuOpen);
        check("Queue row menu", shell, shell.View.LastQueueRowMenu!, row.Text);
        Assert.That(shell.View.HandleBack(), Is.True);
        Assert.That(shell.View.HandleBack(), Is.True);

        shell.Click("NowPlayingMenuButton");
        check("Now Playing menu", shell, shell.View.Sheets.Current!, "Эквалайзер");
        NowPlayingViewTests.ClickByName(shell, "Эквалайзер");
        check("Equalizer sheet", shell, shell.View.Sheets.Current!, "Bluetooth");
    }

    private sealed class UnusedImageShare : IShareImage
    {
        public bool Share(string path) => false;
    }

    [AvaloniaTest]
    public void SweepReportsAnIntentionalDarkLabelOnADarkTile()
    {
        var broken = new TextBlock { Name = "BrokenLabel", Text = "Слишком тёмная надпись", Foreground = Brushes.Black };
        var tile = new Border { Name = "DarkTile", Background = Brushes.Black, Child = broken };
        var window = DesignTestApp.Show(tile, ThemeVariant.Dark);
        try
        {
            var failure = Measure(tile).Single(s => s.Ratio < s.Minimum);
            Assert.That(failure.Ratio, Is.EqualTo(1));
            Assert.That(failure.ToString(), Does.Contain("DarkTile").And.Contain("BrokenLabel")
                .And.Contain("Слишком тёмная надпи…").And.Contain("#000000 on #000000"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void SweepCompositesTranslucentBrushesAndUsesTheLargeTextThreshold()
    {
        var labels = new StackPanel();
        foreach (var (size, weight) in new[] { (23d, FontWeight.Normal), (24d, FontWeight.Normal), (19d, FontWeight.SemiBold), (19d, FontWeight.Bold) })
            labels.Children.Add(new TextBlock { Text = "Образец", FontSize = size, FontWeight = weight, Foreground = new SolidColorBrush(Colors.Black, .55) });

        var fill = new Border { Background = new SolidColorBrush(Color.FromArgb(204, 255, 255, 255)) };
        var panel = new Border
        {
            Background = Brushes.Black,
            Child = new Panel { Opacity = .75, Children = { fill, labels } },
        };
        var window = DesignTestApp.Show(panel);
        try
        {
            var samples = Measure(panel).ToArray();
            Assert.That(samples.Select(s => s.Background.Packed), Is.All.EqualTo(0x999999u));
            Assert.That(samples.Select(s => s.Foreground.Packed), Is.All.EqualTo(0x454545u));
            Assert.That(samples.Select(s => s.Minimum), Is.EqualTo(new[] { 4.5, 3, 4.5, 3 }));
            Assert.That(samples.Select(s => s.Ratio >= s.Minimum), Is.EqualTo(new[] { false, true, false, true }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void SweepMeasuresRunsAndTypedTextAndReportsUnsupportedBrushes()
    {
        var rich = new TextBlock { Foreground = Brushes.Black };
        var span = new Span();
        span.Inlines.Add(new Run("на рукаве") { Foreground = Brushes.DarkRed, FontWeight = FontWeight.Bold });
        rich.Inlines!.Add(new Run("Группа крови "));
        rich.Inlines.Add(span);
        var typed = new TextBox { Text = "Введённый запрос", Background = Brushes.White, Foreground = Brushes.Black };
        var gradient = new LinearGradientBrush { GradientStops = [new(Colors.Black, 0), new(Colors.White, 1)] };
        var panel = new StackPanel
        {
            Background = Brushes.White,
            Children =
            {
                rich,
                typed,
                new TextBlock { Text = "Градиентный текст", Foreground = gradient },
                new TextBlock { Text = "Текст на градиенте", Background = gradient },
            },
        };
        var window = DesignTestApp.Show(panel);
        try
        {
            var skipped = new List<string>();
            var samples = Measure(panel, skipped.Add).ToArray();
            Assert.That(samples.Where(s => s.Element == rich).Select(s => (s.Text, s.Foreground.Packed)),
                Is.EqualTo(new[] { ("Группа крови ", 0u), ("на рукаве", 0x8B0000u) }));
            Assert.That(samples.Single(s => s.Element is TextPresenter).Text, Is.EqualTo(typed.Text));
            Assert.That(skipped, Is.EquivalentTo(new[] { "without a solid foreground", "over an image or non-solid background" }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void SelectionChangesKeepContrastAndPreservePressTransitions(bool dark)
    {
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var app = Application.Current!;
        var previousTheme = app.RequestedThemeVariant;
        app.RequestedThemeVariant = theme;
        var first = Ui.Segment("Коллекция", "First", () => { });
        var second = Ui.Segment("Найти и скачать", "Second", () => { });
        var chip = new Chip("Всё", selected: true);
        Ui.SelectSegment(first, true);
        var panel = new StackPanel { Children = { first, second, chip } };
        var window = DesignTestApp.Show(panel, theme);
        try
        {
            Ui.SelectSegment(first, false);
            Ui.SelectSegment(second, true);
            chip.SetSelected(false);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var samples = Measure(panel).ToArray();
            Assert.That(samples, Has.Length.EqualTo(3));
            Assert.That(samples.Where(s => s.Ratio < s.Minimum), Is.Empty);
            foreach (var button in new Button[] { first, chip })
            {
                var duration = button.Presenter!.Transitions!.OfType<BrushTransition>().Single().Duration;
                Assert.That(duration, Is.EqualTo(DesignSystem.Motion.Motion.Press));
            }

            var press = second.TranslatePoint(new Rect(second.Bounds.Size).Center, window)!.Value;
            window.MouseDown(press, MouseButton.Left);
            Assert.That(second.IsPressed, Is.True);
            var pressed = Measure(second).Single();
            Assert.That(pressed.Ratio, Is.GreaterThanOrEqualTo(pressed.Minimum), pressed.ToString());
            window.MouseUp(press, MouseButton.Left);
        }
        finally
        {
            window.Close();
            app.RequestedThemeVariant = previousTheme;
            Dispatcher.UIThread.RunJobs();
        }
    }

    internal static IEnumerable<Sample> Measure(Visual root, Action<string>? skip = null)
    {
        var top = TopLevel.GetTopLevel(root)!;
        foreach (var element in root.GetVisualDescendants().Prepend(root))
        {
            if (element is PmIcon || element is not (TextBlock or TextPresenter) ||
                !element.IsEffectivelyVisible || VisibleBounds(element, top) is not { } bounds)
                continue;

            foreach (var content in TextOf(element))
            {
                if (string.IsNullOrWhiteSpace(content.Text))
                    continue;
                if (content.Foreground is not ISolidColorBrush foreground)
                {
                    skip?.Invoke("without a solid foreground");
                    continue;
                }
                if (Fill(content.Background) is not { } inlineFill ||
                    MeasureColors(element, foreground, inlineFill, top, bounds.Center) is not { } colors)
                {
                    skip?.Invoke("over an image or non-solid background");
                    continue;
                }
                // Avalonia font sizes are in DIPs (96 per inch), while the contrast rule uses points (72 per inch).
                var large = content.FontSize >= 18 * 96d / 72 || (content.FontWeight >= FontWeight.Bold && content.FontSize >= 14 * 96d / 72);
                yield return new Sample(element, content.Text, colors.Text, colors.Background, large ? 3 : 4.5);
            }
        }
    }

    private static IEnumerable<TextContent> TextOf(Visual element)
    {
        switch (element)
        {
            case TextBlock { Inlines.Count: > 0 } block:
                foreach (var run in Runs(block.Inlines))
                    yield return new TextContent(run.Text, run.Foreground, run.FontSize, run.FontWeight, run.Background);
                break;
            case TextBlock block:
                yield return new TextContent(block.Text, block.Foreground, block.FontSize, block.FontWeight);
                break;
            case TextPresenter presenter:
                yield return new TextContent(presenter.Text, presenter.Foreground, presenter.FontSize, presenter.FontWeight);
                break;
        }
    }

    private static IEnumerable<Run> Runs(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run)
                yield return run;
            else if (inline is Span span)
                foreach (var nested in Runs(span.Inlines))
                    yield return nested;
        }
    }

    private static (Rgb Text, Rgb Background)? MeasureColors(Visual label, ISolidColorBrush foreground, Layer background, TopLevel top, Point point)
    {
        var text = Ink(foreground).Over(background);
        Visual previous = label;
        foreach (var visual in label.GetVisualAncestors().Prepend(label))
        {
            if (background.Opacity < 1)
            {
                if (PaintBehind(visual, previous, top, point) is not { } paint)
                    return null;
                text = text.Over(paint);
                background = background.Over(paint);
            }
            // A visual fades its whole group, including the text and all fills within it.
            text = text.Fade(visual.Opacity);
            background = background.Fade(visual.Opacity);
            previous = visual;
        }

        var underlay = Ink((ISolidColorBrush)top.FindResource(top.ActualThemeVariant, "Bg.Base")!);
        return (text.Over(underlay).Color, background.Over(underlay).Color);
    }

    private static Rect? VisibleBounds(Visual label, TopLevel top)
    {
        var bounds = BoundsIn(label, top).Intersect(new Rect(top.ClientSize));
        foreach (var ancestor in label.GetVisualAncestors().Prepend(label))
        {
            if (ancestor.Opacity == 0)
                return null;
            if (ancestor.ClipToBounds)
                bounds = bounds.Intersect(BoundsIn(ancestor, top));
        }
        return bounds.Width > 0 && bounds.Height > 0 ? bounds : null;
    }

    private static Rect BoundsIn(Visual visual, Visual top) =>
        visual.TransformToVisual(top) is { } transform ? new Rect(visual.Bounds.Size).TransformToAABB(transform) : default;

    private static Layer? PaintBehind(Visual visual, Visual? content, TopLevel top, Point point)
    {
        if (visual is AmbientBackground)
        {
            // The calm default: nothing plays in color here. AmbientBackgroundTests measure the covers.
            var backdrop = AmbientBackdrop.Of(null, top.ActualThemeVariant == ThemeVariant.Dark);
            var y = point.Y / (top.ClientSize.Height * AmbientBackdrop.HeightShare);
            return new(backdrop.At(point.X / top.ClientSize.Width, y), 1);
        }

        var painted = default(Layer);
        // Card templates and artwork backdrops paint sibling layers below the content presenter.
        foreach (var child in visual.GetVisualChildren().OrderBy(child => child.ZIndex).TakeWhile(child => child != content).Reverse())
        {
            if (!child.IsVisible || child.Opacity == 0 || !BoundsIn(child, top).Contains(point))
                continue;
            if (PaintBehind(child, null, top, point) is not { } paint)
                return null;
            painted = painted.Over(paint.Fade(child.Opacity));
            if (painted.Opacity == 1)
                return painted;
        }

        // Images and gradients have no single background color for the comparison.
        if (visual is Image { Source: not null } || Fill(Background(visual)) is not { } fill)
            return null;
        return painted.Over(fill);
    }

    private static IBrush? Background(Visual visual) => visual switch
    {
        Border border => border.Background,
        Panel panel => panel.Background,
        ContentPresenter presenter => presenter.Background,
        TextPresenter presenter => presenter.Background,
        TextBlock label => label.Background,
        // A template usually paints the property with its own border or presenter.
        TemplatedControl control when !control.GetVisualChildren().Any() => control.Background,
        _ => null,
    };

    private static Layer Ink(ISolidColorBrush brush) =>
        new(Rgb.FromBytes(brush.Color.R, brush.Color.G, brush.Color.B), brush.Color.A / 255d * brush.Opacity);

    private static Layer? Fill(IBrush? brush) => brush switch
    {
        null => default(Layer),
        ISolidColorBrush solid => Ink(solid),
        _ => null,
    };

    private readonly record struct TextContent(string? Text, IBrush? Foreground, double FontSize, FontWeight FontWeight, IBrush? Background = null);

    private readonly record struct Layer(Rgb Color, double Opacity)
    {
        internal Layer Fade(double opacity) => new(Color, Opacity * opacity);

        internal Layer Over(Layer backdrop)
        {
            var opacity = Opacity + backdrop.Opacity * (1 - Opacity);
            return opacity == 0 ? default : new(backdrop.Color.Mix(Color, Opacity / opacity), opacity);
        }
    }

    internal sealed record Sample(Visual Element, string Text, Rgb Foreground, Rgb Background, double Minimum)
    {
        internal double Ratio => Foreground.Contrast(Background);

        public override string ToString()
        {
            var path = string.Join("/", Element.GetVisualAncestors().Reverse().Append(Element)
                .Select(v => v.Name is { } name ? $"{v.GetType().Name}#{name}" : v.GetType().Name));
            var text = Text.Length > 20 ? Text[..20] + "…" : Text;
            return $"{path} «{text}» #{Foreground.Packed:X6} on #{Background.Packed:X6}: {Ratio:F2}:1 (minimum {Minimum}:1)";
        }
    }
}
