using System.Collections;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.VisualTree;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.Shell;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.Tests.Shell;
using PocketMusic.Views;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// A language change while the app runs: Android makes a new activity, which builds the shell and its pages again over the same
/// view models; the tab, the open album and «Сейчас играет» stay, and the texts are in the new language. The sound going on and the
/// system surfaces (notification, widget, Android Auto) are checked on a device.
/// </summary>
public sealed class ShellLanguageSwitchTests
{
    [AvaloniaTest]
    public async Task ANewActivityShowsTheSameAlbumAndNowPlayingInTheNewLanguage()
    {
        await using var harness = ShellHarness.Create();
        var shell = harness.Shell;
        shell.SelectTab(TabId.Library);
        harness.Navigator.Open(new AlbumRef(1));
        harness.StartAlbum();
        shell.OpenNowPlaying();
        harness.Pump();
        var album = shell.SelectedTab.Stack.Top;
        var pages = shell.SelectedTab.Stack.Pages.ToList();
        var albumView = album.GetOrCreateView();
        Assert.That(Interface(harness.View, TestLanguage.Russian), Is.Not.Empty, "the shell and «Сейчас играет» speak Russian before the change");

        using (TestLanguage.Use("en"))
        {
            // What MainActivity does when it is created for another language: the cached page views go, a new shell view comes.
            shell.DropPageViews();
            var view = new ShellView { DataContext = shell, Clock = harness.Playback.Clock };
            harness.Window.Content = view;
            harness.Pump();

            Assert.Multiple(() =>
            {
                Assert.That(shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
                Assert.That(shell.SelectedTab.Stack.Pages, Is.EqualTo(pages));
                Assert.That(album.Target, Is.EqualTo(new AlbumRef(1)));
                Assert.That(shell.IsNowPlayingOpen, Is.True);
                Assert.That(harness.Playback.State.Queue.Current, Is.Not.Null, "the music goes on");

                var newAlbumView = album.GetOrCreateView();
                Assert.That(newAlbumView, Is.Not.SameAs(albumView), "the album page is built again");
                Assert.That(newAlbumView.DataContext, Is.SameAs(album.ViewModel));
                Assert.That(Interface(view, TestLanguage.Russian), Is.Empty, "no Russian interface text is left in the shell or «Сейчас играет»");
                Assert.That(Interface(view, TestLanguage.English), Is.Not.Empty);
                Assert.That(AutomationProperties.GetName(Find<Button>(view, "NextButton")), Is.EqualTo(Strings.ResourceManager.GetString("Shell.Next", TestLanguage.English)));
                Assert.That(AutomationProperties.GetName(Find<Button>(view, "TabButton.Library")),
                    Does.StartWith(Strings.ResourceManager.GetString("Shell.Library", TestLanguage.English)!));
            });
        }
    }

    [Test]
    public void AQueueNamedByTheAppIsCalledInTheNewLanguage()
    {
        var tracks = new QueueSource(PlaybackSurfaces.Tracks, null, Strings.ResourceManager.GetString("LibSectionTracks", TestLanguage.English));
        var search = new QueueSource(PlaybackSurfaces.Search, "kino",
            string.Format(TestLanguage.English, Strings.ResourceManager.GetString("Search.PlayingFrom", TestLanguage.English)!, "kino"));
        var playlist = new QueueSource(PlaybackSurfaces.Playlist, "7", Strings.ResourceManager.GetString("LibSectionTracks", TestLanguage.English));

        using (TestLanguage.Use("ru"))
        {
            Assert.Multiple(() =>
            {
                Assert.That(ShellTexts.PlayingFrom(tracks), Does.Contain(Strings.ResourceManager.GetString("LibSectionTracks", TestLanguage.Russian)));
                Assert.That(ShellTexts.FromSource(tracks), Does.Contain(Strings.ResourceManager.GetString("LibSectionTracks", TestLanguage.Russian)));
                Assert.That(ShellTexts.PlayingFrom(search), Does.Contain(PocketMusic.Search.SearchTexts.PlayingFrom("kino")));
                Assert.That(ShellTexts.PlayingFrom(playlist), Does.Contain(Strings.ResourceManager.GetString("LibSectionTracks", TestLanguage.English)),
                    "a playlist the owner called «Tracks» keeps its name");
            });
        }
    }

    [AvaloniaTest]
    public async Task ARecreatedActivityRequestsLightIconsOverTheRestoredPlayerInLightTheme()
    {
        await using var harness = ShellHarness.Create(theme: ThemeVariant.Light);
        harness.StartAlbum();
        harness.OpenNowPlaying();
        var previous = App.Services;
        var requested = new List<bool>();
        var host = new HostAppearance(_ => { }, requested.Add, () => null, () => TimeSpan.FromMilliseconds(400));
        using var services = new ServiceCollection().AddSingleton(harness.Shell).AddSingleton(host).BuildServiceProvider();
        App.Services = services;
        try
        {
            using var language = TestLanguage.Use("en");
            harness.Shell.DropPageViews();
            harness.Window.Content = ((App)Application.Current!).CreateActivityView(host);
            harness.Pump();
            Assert.That(requested, Is.Not.Empty.And.All.True);
            Assert.That(harness.Shell.IsNowPlayingOpen, Is.True);

            harness.Shell.CloseNowPlaying();
            harness.Pump();
            Assert.That(requested.Last(), Is.False);
        }
        finally
        {
            App.Services = previous;
        }
    }

    [AvaloniaTest]
    public async Task AnActivityThatEndsAfterTheNextOneOpenedLeavesItsBarsPickersAndColorsAlone()
    {
        await using var harness = ShellHarness.Create(theme: ThemeVariant.Dark);
        var previous = App.Services;
        var requested = new List<bool>();
        var host = new HostAppearance(_ => { }, requested.Add, () => null, () => TimeSpan.FromMilliseconds(400));
        var files = new AvaloniaImportPicker();
        var exports = new AvaloniaHistoryFilePicker(null!);
        var sheets = new SheetPresenter();
        using var services = new ServiceCollection().AddSingleton(harness.Shell).AddSingleton(host).AddSingleton(sheets)
            .AddSingleton<PocketMusic.Core.Platform.IImportPicker>(files).AddSingleton<PocketMusic.Imports.IHistoryFilePicker>(exports).BuildServiceProvider();
        App.Services = services;
        var app = (App)Application.Current!;
        var next = new Window { Width = 360, Height = 800, RequestedThemeVariant = ThemeVariant.Dark };
        var colors = new ArtworkPalette(new Swatch(new(1, 0, 0), 1));
        try
        {
            harness.Window.Content = app.CreateActivityView(host);
            harness.Pump();
            harness.Shell.SelectedTab.Stack.Top.GetOrCreateView().SetValue(AmbientBackground.PageColorsProperty, colors);
            next.Content = app.CreateActivityView(host);
            next.Show();
            harness.Pump();
            var backdrop = app.Theme.Ambient.Backdrop;
            var shown = sheets.Host;

            harness.Navigator.Open(new AlbumRef(1));
            harness.Pump();
            var album = harness.Shell.SelectedTab.Stack.Top.GetOrCreateView();
            Assert.That(album.GetVisualAncestors(), Does.Contain(next.Content), "only the new shell answers a new page");
            harness.Shell.HandleBack();
            harness.Pump();

            Assert.That(Strips(next), Is.EqualTo(1), "the strips of the first shell do not stay in the header of the page");

            harness.Window.Content = null;
            harness.Pump();

            Assert.Multiple(() =>
            {
                Assert.That(requested, Is.Not.Empty.And.All.True, "the clock stays white over the dark page");
                Assert.That(files.Window.Top, Is.SameAs(next));
                Assert.That(exports.Window.Top, Is.SameAs(next));
                Assert.That(sheets.Host, Is.SameAs(shown).And.Not.Null);
                Assert.That(app.Theme.Ambient.Backdrop, Is.EqualTo(backdrop), "the page keeps the colors of its cover");
                Assert.That(harness.Shell.Surface, Is.SameAs(next.Content));
            });

            next.Content = null;
            harness.Pump();
            Assert.Multiple(() =>
            {
                Assert.That(files.Window.Top, Is.Null);
                Assert.That(exports.Window.Top, Is.Null);
                Assert.That(sheets.Host, Is.Null, "a question is not shown on a shell that is gone");
                Assert.That(app.Theme.Ambient.Backdrop, Is.Not.EqualTo(backdrop), "nothing is left of the page that is gone");
            });

            // The process went on without a window, and the app is opened again.
            next.Content = app.CreateActivityView(host);
            harness.Pump();
            Assert.That(Strips(next), Is.EqualTo(1));
        }
        finally
        {
            next.Close();
            App.Services = previous;
        }

        static int Strips(Window window) => window.GetVisualDescendants().OfType<Control>().Count(control => control.Name == "ScanStatus");
    }

    [AvaloniaTest]
    public async Task AChoiceOfFilesEndsWithTheWindowItWasOpenedFrom()
    {
        var window = new PickerWindow();
        var first = new Window();
        window.Attach(first);
        var never = new TaskCompletionSource<IReadOnlyList<Avalonia.Platform.Storage.IStorageFile>>();
        var waiting = window.WaitAsync(never.Task);
        window.Attach(first);
        window.Detach(new Window());
        Assert.That(waiting.IsCompleted, Is.False);

        window.Detach(first);

        Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Is.Empty);
    }

    [AvaloniaTest]
    [TestCase("track", "Радио · Трек", "Radio · Трек")]
    [TestCase("artist", "Радио · Исполнитель", "Radio · Исполнитель")]
    [TestCase("album", "Радио · Альбом", "Radio · Альбом")]
    [TestCase("playlist", "Радио · Плейлист", "Radio · Плейлист")]
    [TestCase("mine", "Моё радио", "My Radio")]
    [TestCase("mix", "Микс 2", "Mix 2")]
    [TestCase("old mix", "Микс 2", "Mix 2")]
    [TestCase("weekly mood", "Медленные вечера · пост-рок", "Slow evenings · пост-рок")]
    [TestCase("old weekly mood", "Медленные вечера · пост-рок", "Slow evenings · пост-рок")]
    [TestCase("discoveries", "Открытия недели", "Weekly Discoveries")]
    public async Task PlayingSourcesFollowTheNewLanguageAcrossActivityAndSnapshotRestoration(string kind, string russian, string english)
    {
        using var language = TestLanguage.Use("ru");
        await using var harness = ShellHarness.Create();
        await UiCollection.Seed(harness.Library);
        var day = new DateOnly(2026, 12, 1);
        var source = kind switch
        {
            "mine" => RadioSeed.MyRadio.ToSource(russian),
            "mix" => EditionCatalog.Source(new Edition(8, EditionCatalog.Mix, 2, day, [])),
            "old mix" => new QueueSource(EditionCatalog.Mix.Generator, "issue:8", russian),
            "weekly mood" => EditionCatalog.Source(new Edition(9, EditionCatalog.WeeklyMood, 0, day, []) { Subtitle = russian }),
            "old weekly mood" => new QueueSource(EditionCatalog.WeeklyMood.Generator, "7", russian),
            "discoveries" => EditionCatalog.Source(new Edition(5, EditionCatalog.Discoveries, 0, day, [])),
            _ => new RadioSeed(Enum.Parse<RadioSeedKind>(kind, ignoreCase: true), 1).ToSource(russian),
        };
        bool radio = RadioSeed.Of(source) is not null;
        await harness.Playback.PlayContext(new QueueContext(source, [1L]));
        harness.OpenNowPlaying();
        AssertLabels(russian);

        var store = new PlaybackSnapshotStore(harness.Library.Writer, harness.Library.Time, harness.Library.Log.For<PlaybackSnapshotStore>());
        await store.SaveAsync(new PlaybackSnapshot(harness.Session.Queue, 0), writeQueue: true);
        using var newLanguage = TestLanguage.Use("en");
        harness.Shell.DropPageViews();
        harness.Window.Content = new ShellView { DataContext = harness.Shell, Clock = harness.Playback.Clock };
        Assert.That(harness.Session.IsPlaying, Is.True);
        AssertLabels(english);

        var restored = await store.ReadAsync();
        Assert.That(restored.Queue.Source, Is.EqualTo(source));
        harness.Playback.Engine.Restore(restored);
        AssertLabels(english);

        void AssertLabels(string title)
        {
            harness.Pump();
            var root = (ShellView)harness.Window.Content!;
            Assert.That((Find<Button>(root, "SourceButton").Content as TextBlock)?.Text, Does.Contain(title));
            Assert.That(ShellTexts.FromSource(harness.Session.Queue.Source), Does.Contain(title));
            if (radio)
            {
                harness.Shell.CloseNowPlaying();
                root.FinishTransitions();
                harness.Pump();
                Assert.That(Find<TextBlock>(root, "MiniArtist").Text, Does.Contain(title));
                var mini = Find<MiniPlayerView>(root, "MiniPlayer");
                Assert.That(AutomationProperties.GetName(mini.OpenButton), Does.Contain(title));
                harness.Shell.OpenNowPlaying();
            }
        }
    }

    private static T Find<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new AssertionException($"No {name}.");

    // The texts of the page that are interface texts of one language only (not the same in the other one).
    private static List<string> Interface(Control page, CultureInfo language)
    {
        var other = language.Name == TestLanguage.Russian.Name ? TestLanguage.English : TestLanguage.Russian;
        var own = new HashSet<string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Strings.ResourceManager.GetResourceSet(language, true, true)!)
        {
            if (entry.Value is string { Length: > 2 } text && text.IndexOf('{') < 0 &&
                Strings.ResourceManager.GetString((string)entry.Key, other) != text)
                own.Add(text);
        }

        var shown = page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)
            .Concat(page.GetVisualDescendants().OfType<Control>().Select(AutomationProperties.GetName))
            .OfType<string>();
        // «Исполнитель» is also the name of the artist of the test library, shown as data.
        return shown.Where(own.Contains).Where(text => text != "Исполнитель").Distinct().ToList();
    }
}
