using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.Tests.Settings;

namespace PocketMusic.Tests.Shell;

public sealed class CarModeViewTests
{
    private sealed class Picker : IImagePicker
    {
        public Task<string?> PickCoverAsync(long playlist) => Task.FromResult<string?>(null);
    }

    private sealed class Resume(FakeHomeSource source, bool fail) : IContinueProvider
    {
        public IReadOnlyList<ContinueItem> Items => source.Snapshot.Continue;
        public event EventHandler<IReadOnlyList<ContinueItem>>? Changed { add { } remove { } }
        public Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default)
            => fail ? Task.FromException<IReadOnlyList<ContinueItem>>(new IOException("Resume read failed.")) : Task.FromResult(Items);
        public Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);
        public Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => source.ResumeAsync(target);
    }

    private sealed class FailingCoverSource(ITrackInfoSource tracks) : ITrackInfoSource
    {
        public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds) =>
            tracks.GetTracksAsync(trackIds);

        public Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size) =>
            Task.FromException<Bitmap?>(new IOException("Cover read failed."));
    }

    internal static ShellHarness Start(CarHost host, double width = 360, double height = 800, double scale = 1, bool tileReadsFail = false, ThemeVariant? theme = null) =>
        ShellHarness.Create(tracks: 24, width: width, height: height, fontScale: scale, theme: theme, recommendations: true, configureRoots: (h, _) =>
        {
            var lib = h.Library;
            UiCollection.Seed(lib).GetAwaiter().GetResult();
            var settings = new TestSettingsStore();
            var recommendations = h.Recommendations!;
            var recommender = new RecommendationService(lib.Writer, new AffinityStore(lib.Writer, lib.Time, lib.Log.For<AffinityStore>()),
                recommendations.Graph!, settings, lib.Time, lib.Log.For<RecommendationService>());
            var radio = new EndlessQueue(h.Playback, recommender, recommendations.Exposures, recommendations.Reactions, settings, lib.Log.For<EndlessQueue>());
            var playlists = new PlaylistService(lib.Writer, lib.Time);
            ITrackInfoSource artwork = tileReadsFail ? new FailingCoverSource(h.TrackInfo) : h.TrackInfo;
            var actions = new LibraryActions(new(lib.Database), new(lib.Writer), new(lib.Writer), playlists,
                new(lib.Writer, lib.Time, playlists, lib.Events, h.Favorites), h.Navigator,
                lib.Commands, h.Favorites, h.Playback, new Resume(h.HomeSource, tileReadsFail), artwork, h.Snackbars, lib.Events, lib.Storage, new AppDirectories(lib.Root, lib.Root),
                new Picker(), h.Playback.Clock, lib.Log.For<LibraryActions>(), h.Haptics, radio: new RadioActions(radio, h.Snackbars, NullLogger<RadioActions>.Instance));
            h.CarMode = new(host.Mode, h.NowPlaying, actions, h.Haptics, new(lib.Writer), lib.Log.For<CarModeViewModel>());
        });

    private static Button ButtonNamed(Control root, string name) =>
        root.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);

    [AvaloniaTest]
    public async Task DarkThemeTileLabelsUsePrimaryTextAndMeetContrast()
    {
        using var host = new CarHost();
        await using var shell = Start(host, theme: ThemeVariant.Light);
        host.Mode.OpenManually();
        shell.Window.RequestedThemeVariant = ThemeVariant.Dark;
        shell.Pump();

        var tiles = shell.Get<UniformGrid>("CarTiles");
        var primary = tiles.FindResource(ThemeVariant.Dark, "Text.Primary");
        foreach (var title in new[] { "Продолжить", "Моё радио" })
        {
            var card = ButtonNamed(tiles, title);
            var label = card.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == title);
            var sample = ThemeContrastSweepTests.Measure(card).Single(s => s.Text == title);
            Assert.That(sample.Ratio, Is.GreaterThanOrEqualTo(4.5), sample.ToString());
            Assert.That(label.Foreground, Is.EqualTo(primary), title);
            Assert.That(label.GetLogicalParent(), Is.SameAs(card.Content), title);
        }
    }

    [AvaloniaTest]
    [TestCase(1080, 2392, 4)]
    [TestCase(360, 2392d / 3, 4)]
    [TestCase(360, 530, 1)]
    public async Task PortraitKeepsTheCurrentCoverBetweenTheTilesAndBottomTransport(double width, double height, int pinCount)
    {
        using var host = new CarHost();
        await using var h = Start(host, width, height);
        h.Playback.Catalogue.WithArtwork = true;
        var radio = new ResumePointRecord(ResumeObjectType.MyRadio, 0, 3, 0, 0, false, null, 1)
        {
            RadioTitle = "Моё радио",
        };
        await new ResumePointRepository(h.Library.Writer).UpsertAsync(radio);
        var playlists = new PlaylistService(h.Library.Writer, h.Library.Time);
        var pins = new PinService(h.Library.Writer);
        for (var i = 1; i <= pinCount; i++)
        {
            var playlist = await playlists.CreateAsync($"В дорогу {i}", [1]);
            await pins.PinAsync(new PinTarget("playlist", playlist));
        }
        h.HomeSource.Snapshot = h.HomeSource.Snapshot with { Continue = [FakeHomeSource.Item(5, "Недавний альбом")] };
        host.Mode.OpenManually();
        var resume = h.Get<Artwork>("CarContinueCover");
        var personalRadio = h.Get<Artwork>("CarRadioCover");
        var current = h.Get<Artwork>("CarCover");
        var tiles = h.Get<UniformGrid>("CarTiles");
        ShellHarness.RunUntil(() => resume.Source is not null && personalRadio.Source is not null && tiles.Children.Count == pinCount + 2 &&
            current.FallbackSource is not null);
        Assert.That(current.Source, Is.Null);
        Assert.That(current.ShownFallback, Is.EqualTo(PocketMusic.Core.Presentation.ArtworkPlaceholders.ForAlbum(null, null)));
        var radioCover = personalRadio.Source;
        var savedCover = resume.Source;
        Assert.That(h.CarMode!.ContinueTrack, Is.EqualTo(5));
        Assert.That(h.CarMode.RadioTrack, Is.EqualTo(3));
        Assert.That(h.Playback.Calls, Is.Empty);

        h.StartAlbum();
        ShellHarness.RunUntil(() => resume.Source is not null && resume.Source != savedCover && current.Source is not null);
        Assert.That(current.Source, Is.SameAs(h.Session.Cover));
        Assert.That(current.Stretch, Is.EqualTo(Stretch.Uniform));
        Assert.That(current.IsHitTestVisible, Is.False);
        var coverBounds = h.BoundsInWindow(current);
        var tileScroller = h.BoundsInWindow(tiles.FindAncestorOfType<ScrollViewer>()!);
        var transport = h.BoundsInWindow(h.Get<Button>("CarPlay").FindAncestorOfType<UniformGrid>()!);
        Assert.That(coverBounds.Width, Is.EqualTo(coverBounds.Height).Within(1));
        Assert.That(coverBounds.Width, Is.EqualTo(Math.Min(width - 32, transport.Top - 4 - tileScroller.Bottom)).Within(2));
        Assert.That(coverBounds.Center.X, Is.EqualTo(width / 2).Within(1));
        Assert.That(coverBounds.Top, Is.GreaterThanOrEqualTo(tileScroller.Bottom));
        var calls = h.Playback.Calls.ToArray();
        var taps = h.Haptics.Performed.ToArray();
        h.Window.MouseDown(coverBounds.Center, MouseButton.Left);
        h.Window.MouseUp(coverBounds.Center, MouseButton.Left);
        h.Pump();
        Assert.That(h.Playback.Calls, Is.EqualTo(calls));
        Assert.That(h.Haptics.Performed, Is.EqualTo(taps));
        Assert.That(h.Session.IsPlaying, Is.True);
        Assert.That(h.CarMode.ContinueTrack, Is.EqualTo(1));
        Assert.That(personalRadio.Source, Is.SameAs(radioCover));
        Assert.That(new[] { resume.Bounds.Height, personalRadio.Bounds.Height }, Is.All.EqualTo(64));
        foreach (var tile in tiles.Children)
        {
            var bounds = h.BoundsInWindow(tile);
            Assert.That(Math.Min(bounds.Width, bounds.Height), Is.GreaterThanOrEqualTo(76));
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(coverBounds.Top));
        }
        foreach (var name in new[] { "CarPrevious", "CarPlay", "CarNext" })
        {
            var bounds = h.BoundsInWindow(h.Get<Button>(name));
            Assert.That(bounds.Top, Is.GreaterThanOrEqualTo(height * 2 / 3));
            Assert.That(bounds.Top, Is.GreaterThanOrEqualTo(coverBounds.Bottom));
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(height + 1));
            Assert.That(Math.Min(bounds.Width, bounds.Height), Is.GreaterThanOrEqualTo(76));
        }

        var previousCover = current.Source;
        h.Playback.Engine.PlayContext(new QueueContext(RadioSeed.MyRadio.ToSource("Моё радио"), [4, 5], 0));
        ShellHarness.RunUntil(() => personalRadio.Source is not null && personalRadio.Source != radioCover &&
            current.Source is not null && current.Source != previousCover);
        Assert.That(current.Source, Is.SameAs(h.Session.Cover));
        Assert.That(h.CarMode.RadioTrack, Is.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task ArtworkReadFailuresKeepTheTilesAvailableWithoutASnackbar()
    {
        using var host = new CarHost();
        await using var h = Start(host, tileReadsFail: true);
        h.Playback.Catalogue.WithArtwork = true;
        await new ResumePointRepository(h.Library.Writer).UpsertAsync(new(ResumeObjectType.MyRadio, 0, 3, 0, 0, false, null, 1)
        {
            RadioTitle = "Моё радио",
        });

        host.Mode.OpenManually();
        var entries = h.Library.Log.Entries;
        ShellHarness.RunUntil(() => entries.Any(e => e.Message == "Could not read car mode tile cover."));
        Assert.That(entries.Where(e => e.Message.StartsWith("Could not read car mode ", StringComparison.Ordinal))
            .Select(e => (e.Level, e.Message)), Is.EquivalentTo(new[]
        {
            (LogLevel.Debug, "Could not read car mode Continue resume point."),
            (LogLevel.Debug, "Could not read car mode tile cover."),
        }));
        Assert.That(h.CarMode!.RadioTrack, Is.EqualTo(3));
        Assert.That(h.Get<Artwork>("CarContinueCover").Source, Is.Null);
        Assert.That(h.Get<Artwork>("CarRadioCover").Source, Is.Null);
        Assert.That(ButtonNamed(h.Get<UniformGrid>("CarTiles"), "Моё радио").IsEnabled, Is.True);
        Assert.That(h.Snackbars.Current, Is.Null);
    }

    [AvaloniaTest]
    public async Task MenuNeedsNoPermissionAndBackRestoresTheTab()
    {
        using var host = new CarHost();
        await using var h = Start(host, scale: 2);
        h.StartAlbum();
        h.Click("TabButton.Library");
        h.OpenNowPlaying();
        h.Click("NowPlayingMenuButton");
        h.Click(ButtonNamed(h.View.Sheets, "Режим машины"));
        Assert.That(h.Get<Button>("CarPlay").IsFocused, Is.True);
        Assert.That(host.Requests, Is.Zero);
        Assert.That(host.Awake, Is.True);
        Assert.That(h.Get<Control>("TabBar").IsEffectivelyVisible, Is.False);
        Assert.That(h.Get<TextBlock>("CarTitle").Text, Is.EqualTo(h.Session.Title).And.Not.Empty);
        Assert.That(h.Get<TextBlock>("CarArtist").Text, Is.EqualTo(h.Session.Artist).And.Not.Empty);
        var tiles = h.Get<UniformGrid>("CarTiles");
        Assert.That(tiles.Columns, Is.EqualTo(2));
        Assert.That(tiles.Children.Select(AutomationProperties.GetName), Is.EqualTo(new[] { "Продолжить", "Моё радио" }));
        foreach (var name in new[] { "CarPrevious", "CarPlay", "CarNext", "CarFavorite", "CarExit" })
        {
            var button = h.Get<Button>(name);
            var min = name switch { "CarExit" => 56, "CarFavorite" => 72, _ => 96 };
            Assert.That(button.Bounds.Width, Is.GreaterThanOrEqualTo(min));
            Assert.That(button.Bounds.Height, Is.GreaterThanOrEqualTo(min));
            Assert.That(AutomationProperties.GetName(button), Is.Not.Null.And.Not.Empty);
            Assert.That(h.BoundsInWindow(button).Right, Is.LessThanOrEqualTo(h.Window.Bounds.Width));
        }
        h.Haptics.Performed.Clear();
        h.Tap(h.Get<Button>("CarPlay"));
        h.Tap(ButtonNamed(tiles, "Продолжить"));
        h.Tap(h.Get<Button>("CarFavorite"));
        Assert.That(h.Favorites.Tracks, Does.Contain(1L));
        h.Tap(h.Get<Button>("CarNext"));
        h.Tap(h.Get<Button>("CarPrevious"));
        Assert.That(h.Playback.Calls.TakeLast(4), Is.EqualTo(new[] { "Pause", "Play", "Next", "Previous" }));
        Assert.That(h.View.HandleBack(), Is.True);
        h.Pump();
        Assert.That(h.Haptics.Performed, Is.EqualTo(Enumerable.Repeat(Haptic.Confirm, 6)));
        Assert.That(host.Awake || h.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(h.Get<Control>("TabBar").IsEffectivelyVisible, Is.True);
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
        Assert.That(h.Window.FocusManager!.GetFocusedElement() is Control { IsEffectivelyVisible: true }, Is.True);
    }

    [AvaloniaTest]
    public async Task TheDownloadsAskedForOutsideOfTheAppWaitForTheEndOfCarMode()
    {
        using var host = new CarHost();
        await using var h = Start(host);
        h.Navigator.Pages.Register<PocketMusic.Downloads.DownloadsRef>(target => target, _ => new Border { Name = "Downloads" });
        host.Mode.OpenManually();
        h.Shell.OpenDownloadsFromOutside();
        h.Shell.OpenDownloadsFromOutside();
        h.Pump();
        Assert.That(h.Shell.IsCarModeOpen, Is.True);
        Assert.That(h.Shell.Tabs.All(tab => !tab.Stack.CanPop) && h.Shell.SelectedTab.Id == TabId.Home, Is.True);

        host.Mode.Exit();
        h.View.FinishTransitions();
        h.Pump();
        Assert.That(h.Shell.IsCarModeOpen, Is.False);
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
        Assert.That(h.Shell.SelectedTab.Stack.Pages, Has.Count.EqualTo(2));

        // The next ride has nothing to open.
        h.Shell.HandleBack();
        host.Mode.OpenManually();
        host.Mode.Exit();
        Assert.That(h.Shell.SelectedTab.Stack.CanPop, Is.False);
    }

    [AvaloniaTest]
    public async Task ClosingCarModeRestoresFocusAndRestartsRecommendationTimingWithoutScrolling()
    {
        using var host = new CarHost();
        await using var h = Start(host);
        var tab = h.Shell.SelectedTab;
        var button = h.Get<Button>("TabButton.Home");
        Assert.That(button.Focus(), Is.True);
        var row = new Border();
        var samples = 0;
        var shown = new List<long>();
        var watcher = new PocketMusic.Recommendations.RowWatcher(row, tab.Stack.Top.ViewModel, () => h.Shell,
            h.Playback.Clock, () => { samples++; return [1L]; }, shown.AddRange);
        h.View.TabPanel(tab).Children.Add(row);
        watcher.Observe();
        Assert.That(samples, Is.EqualTo(1));
        h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(700));
        host.Mode.OpenManually();
        Assert.That(h.Shell.IsCarModeOpen, Is.True);
        Assert.That(h.Get<Button>("CarExit").IsFocused, Is.True);
        h.Playback.Clock.Advance(TimeSpan.FromSeconds(30));
        host.Mode.Exit();
        Assert.That(h.Shell.IsCarModeOpen, Is.False);
        Assert.That(button.IsFocused, Is.True);
        ShellHarness.RunUntil(() => samples >= 2);
        Assert.That(shown, Is.Empty);
        h.Playback.Clock.Advance(TimeSpan.FromSeconds(1));
        ShellHarness.RunUntil(() => shown.Count == 1);
        Assert.That(shown, Is.EqualTo(new[] { 1L }));
    }

    [AvaloniaTest]
    public async Task LandscapeTilesPlayPinsInOrderAndRadioWithoutLeavingTheScreen()
    {
        using var host = new CarHost();
        await using var h = Start(host, 800, 360, 2);
        h.View.Insets.Override(new Thickness(16, 8, 24, 16));
        h.Playback.Catalogue.WithArtwork = true;
        var pins = new PinService(h.Library.Writer);
        var playlists = new PlaylistService(h.Library.Writer, h.Library.Time);
        for (var i = 1; i <= 5; i++)
        {
            var pin = new PinTarget("playlist", await playlists.CreateAsync($"Плейлист {i}", [1, 2, 3]));
            await pins.PinAsync(pin);
            if (i == 1) await pins.SetActionAsync(pin, "shuffle");
        }
        host.Mode.OpenManually();
        var tiles = h.Get<UniformGrid>("CarTiles");
        var cover = h.Get<Artwork>("CarCover");
        ShellHarness.RunUntil(() => tiles.Children.Count == 6 && cover.FallbackSource is not null);
        h.Pump();
        var coverBounds = h.BoundsInWindow(cover);
        var tileBounds = h.BoundsInWindow(tiles.FindAncestorOfType<ScrollViewer>()!);
        Assert.That(cover.Source, Is.Null);
        Assert.That(cover.IsHitTestVisible, Is.False);
        Assert.That(coverBounds.Width, Is.EqualTo(coverBounds.Height).Within(1));
        Assert.That(coverBounds.Height, Is.EqualTo(tileBounds.Height).Within(1));
        Assert.That(coverBounds.Width, Is.GreaterThanOrEqualTo(96));
        Assert.That(coverBounds.Right, Is.LessThanOrEqualTo(tileBounds.Left));
        Assert.That(coverBounds.Bottom, Is.LessThanOrEqualTo(h.BoundsInWindow(h.Get<Button>("CarPlay")).Top));
        Assert.That(tiles.Columns, Is.EqualTo(3));
        Assert.That(tiles.Children.Skip(2).Select(AutomationProperties.GetName), Is.EqualTo(new[]
        {
            "Перемешать · Плейлист 1", "Играть · Плейлист 2", "Играть · Плейлист 3", "Играть · Плейлист 4"
        }));
        foreach (var tile in tiles.Children)
        {
            Assert.That(h.BoundsInWindow(tile).Bottom, Is.LessThanOrEqualTo(360));
            Assert.That(tile.Bounds.Height, Is.GreaterThanOrEqualTo(48));
        }
        h.Tap(tiles.Children[2]);
        ShellHarness.RunUntil(() => h.Playback.LastContext?.Shuffle == true && cover.Source is not null);
        Assert.That(cover.Source, Is.SameAs(h.Session.Cover));
        Assert.That(h.Session.Queue.Source?.Title, Is.EqualTo("Плейлист 1"));
        Assert.That(h.Session.Queue.Shuffle, Is.True);
        Assert.That(host.Mode.IsOpen, Is.True);
        h.Tap(tiles.Children[3]);
        ShellHarness.RunUntil(() => h.Playback.LastContext?.Shuffle == false);
        Assert.That(h.Session.Queue.Source?.Title, Is.EqualTo("Плейлист 2"));
        Assert.That(h.Session.Queue.Shuffle, Is.False);
        Assert.That(h.Session.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new long[] { 1, 2, 3 }));
        h.Tap(ButtonNamed(tiles, "Моё радио"));
        ShellHarness.RunUntil(() => h.Session.Queue.Source?.Type == "my_radio");
        Assert.That(host.Mode.IsOpen, Is.True);
        h.Tap(h.Get<Button>("CarExit"));
        Assert.That(host.Mode.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public async Task ContinueWithNoQueueResumesTheMostRecentItemOnlyWhenTapped()
    {
        using var host = new CarHost();
        await using var h = Start(host);
        var recent = FakeHomeSource.Item(5, "Недавний альбом");
        h.HomeSource.Snapshot = h.HomeSource.Snapshot with { Continue = [recent, FakeHomeSource.Item(3, "Альбом")] };
        host.Mode.OpenManually();
        h.Pump();
        Assert.That(h.HomeSource.Resumed, Is.Empty);
        h.Tap(ButtonNamed(h.Get<UniformGrid>("CarTiles"), "Продолжить"));
        Assert.That(h.HomeSource.Resumed, Is.EqualTo(new[] { recent.Target }));
        Assert.That(host.Mode.IsOpen, Is.True);
    }

    [AvaloniaTest]
    public async Task BackFromManualModeAsksAboutTheFirstConnectionAndBackFromTheQuestionDismissesIt()
    {
        using var host = new CarHost { Granted = true };
        await using var h = Start(host);
        await host.Mode.ToggleAsync();
        host.Mode.OpenManually();
        host.Connect();
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        Assert.That(h.View.HandleBack(), Is.True);
        h.Pump();
        Assert.That(h.View.Sheets.Current?.Name, Is.EqualTo("CarQuestion"));
        Assert.That(h.View.Sheets.Current!.Header.IsFocused, Is.True);
        Assert.That(h.View.HandleBack(), Is.True);
        h.Pump();
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        Assert.That(host.Mode.Question, Is.Null);
        host.Connect(null);
        host.Connect();
        Assert.That(h.View.Sheets.Current?.Name, Is.EqualTo("CarQuestion"));
    }

    [AvaloniaTest]
    public async Task DecliningTheQuestionKeepsTheCurrentScreenAndDoesNotAskAgain()
    {
        using var host = new CarHost { Granted = true };
        await using var h = Start(host);
        await host.Mode.ToggleAsync();
        host.Connect(0x408);
        h.Pump();
        h.Click(ButtonNamed(h.View.Sheets, "Нет"));
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        host.Connect(null);
        host.Connect(0x408);
        Assert.That(h.View.Sheets.IsOpen || host.Mode.IsOpen, Is.False);
        Assert.That(h.Get<Control>("TabBar").IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task FirstConnectionAsksWhileVisibleAndNeverStartsPlayback()
    {
        using var host = new CarHost { Granted = true };
        await using var h = Start(host);
        await host.Mode.ToggleAsync();
        host.Connect();
        h.Pump();
        Assert.That(AutomationProperties.GetName(h.View.Sheets.Current!.Header), Is.EqualTo("Это машина? Stereo"));
        h.Click(ButtonNamed(h.View.Sheets, "Да, машина"));
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        Assert.That(h.Get<Control>("CarMode").IsEffectivelyVisible, Is.True);
        Assert.That(h.Get<Button>("CarExit").IsFocused, Is.True);
        Assert.That(h.Playback.Calls, Is.Empty);
        h.Playback.Engine.SetOutput(new OutputDevice(OutputKind.Speaker));
        host.Refresh();
        Assert.That(host.Mode.IsOpen, Is.True);
        h.Tap(h.Get<Button>("CarExit"));
        h.Playback.Engine.SetOutput(CarDevices.Output("Stereo", host.Connected));
        host.Refresh();
        Assert.That(host.Mode.IsOpen, Is.False);
        h.Shell.IsInBackground = true;
        h.Shell.IsInBackground = false;
        Assert.That(host.Mode.IsOpen, Is.False);
        host.Connect(null);
        h.Shell.IsInBackground = true;
        host.Connect();
        Assert.That(host.Mode.IsOpen, Is.False);
        h.Shell.IsInBackground = false;
        Assert.That(host.Mode.IsOpen, Is.True);
        host.Connect(null);
        Assert.That(host.Awake || host.Mode.IsOpen, Is.False);
        Assert.That(h.Playback.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public void SettingsAskOnlyOnEnableRecoverFromDenialAndEditTheList()
    {
        using var host = new CarHost();
        host.Mode.SetVisible(true);
        using var fixture = new SettingsViewFixture(carMode: host.Mode);
        var view = new CarSettingsView(fixture.Model);
        var window = DesignTestApp.Show(view, font: new DesignControlTests.Font(2));
        SettingsRow Row(string label) => view.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Label == label);
        void Click(string label) => Row(label).FocusTarget.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            const string toggle = "Режим машины в машине";
            Assert.That(Row(toggle).IsOn, Is.False);
            Click("Включить сейчас");
            Assert.That(host.Mode.IsOpen, Is.True);
            Assert.That(host.Requests, Is.Zero);
            host.Mode.Exit();
            Click(toggle);
            Assert.That(host.Requests, Is.EqualTo(1));
            Assert.That(Row(toggle).IsOn, Is.False);
            Assert.That(Row("Нужен доступ к устройствам рядом").IsVisible, Is.True);
            Click("Нужен доступ к устройствам рядом");
            Assert.That(host.SettingsOpened, Is.True);
            host.Granted = true;
            Click(toggle);
            Assert.That(Row(toggle).IsOn, Is.True);
            host.Connect(0);
            Click("Отметить машиной");
            Assert.That(host.Mode.IsOpen, Is.True);
            host.Mode.Exit();
            Assert.That(AutomationProperties.GetName(Row("Stereo").FocusTarget), Does.Contain("Убрать"));
            Click("Stereo");
            Assert.That(host.Mode.Cars, Is.Empty);
            Click(toggle);
            Assert.That(Row(toggle).IsOn, Is.False);
            Assert.That(host.Requests, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoredSettingsAfterARevokedPermissionShowTheSwitchOffWithTheHint(bool reopened)
    {
        using var host = new CarHost { Granted = true };
        host.Mode.SetVisible(true);
        await host.Devices.SetEnabledAsync(true);
        using var fixture = new SettingsViewFixture(carMode: host.Mode);
        var view = new CarSettingsView(fixture.Model);
        var window = DesignTestApp.Show(view);
        SettingsRow Row(string label) => view.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Label == label);
        const string toggle = "Режим машины в машине";
        const string hint = "Нужен доступ к устройствам рядом";
        try
        {
            Assert.That(Row(toggle).IsOn, Is.True);
            Assert.That(Row(hint).IsVisible, Is.False);

            // The system settings take the access away while the app stays in memory with Settings open.
            host.Granted = false;
            if (reopened)
            {
                window.Content = null;
                window.Content = view;
            }
            else
                host.Mode.RefreshAccess();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.That(Row(toggle).IsOn, Is.False);
            Assert.That(Row(hint).IsVisible, Is.True);
            Assert.That(host.Devices.Enabled, Is.False);
        }
        finally
        {
            window.Close();
        }
    }
}
