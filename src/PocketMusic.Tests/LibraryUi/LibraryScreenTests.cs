using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Media;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Core.Text;
using Avalonia.Headless.NUnit;
using Avalonia.Headless;
using Avalonia.Input;
using PocketMusic.Core.Library.Scanning;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Library;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Discography;
using PocketMusic.Discography;
using PocketMusic.ViewModels;
using PocketMusic.Home;

namespace PocketMusic.Tests.LibraryUi;

public sealed partial class LibraryScreenTests
{
    private sealed class Continue : IContinueProvider
    {
        public IReadOnlyList<ContinueItem> Items { get; set; } = [];
        public List<ContinueObjectRef> Resumed { get; } = [];
        public bool Fails { get; set; }
        public event EventHandler<IReadOnlyList<ContinueItem>>? Changed { add { } remove { } }
        public int FeedReads { get; private set; }
        public Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default)
        {
            FeedReads++;
            return Task.FromResult(Items);
        }

        public Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default)
            => Task.FromResult(Items.Where(item => item.Target == target && !item.Finished).Select(item => (long?)item.TrackId).FirstOrDefault());
        public Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default)
        {
            Resumed.Add(target);
            return Task.FromResult(!Fails);
        }
    }
    private sealed class Picker : IImagePicker
    {
        public int Calls { get; private set; }
        public string? Photo { get; set; }

        public Task<string?> PickCoverAsync(long playlist)
        {
            Calls++;
            return Task.FromResult(Photo);
        }
    }

    private LibraryActions actions = null!;
    private Continue resume = null!;
    private ServiceProvider services = null!;
    internal ShellHarness Start(int tracks = 24, double width = 360, double scale = 1, Action<ShellHarness>? arrange = null, LibraryDbWriter? readiness = null, double height = 800, bool journal = false,
        bool player = false, ITrackInfoSource? artwork = null, IPublishFileSystem? files = null, LibraryScrollProbe? scrollProbe = null,
        Action<ShellHarness, TabRootRegistry>? configureRoots = null, bool recommendations = false, Action<ShellHarness, IServiceCollection>? register = null,
        Func<ShellHarness, PocketMusic.Editions.RadioActions>? radio = null, bool network = false, ThemeVariant? theme = null, bool sharing = false)
    {
        var shell = ShellHarness.Create(sharing: sharing, tracks: Math.Min(100, Math.Max(tracks, 24)), width: width, height: height, fontScale: scale, theme: theme, recommendations: recommendations, network: network, configureRoots: (h, roots) =>
        {
            var lib = h.Library;
            if (tracks > 0) UiCollection.Seed(lib, tracks).GetAwaiter().GetResult();
            var playlists = new PlaylistService(lib.Writer, lib.Time);
            actions = new(new(lib.Database, lib.Time), new(lib.Writer), new(lib.Writer), playlists,
                new(lib.Writer, lib.Time, playlists, lib.Events, h.Favorites), h.Navigator, lib.Commands, journal ? new PocketMusic.Core.Library.Favorites.FavoritesService(lib.Writer, new(new(lib.Writer), lib.Time), lib.Events) : h.Favorites,
                h.Playback, resume = new Continue(), artwork ?? h.TrackInfo, h.Snackbars, lib.Events, lib.Storage, new AppDirectories(lib.Root, lib.Root),
                new Picker(), h.Playback.Clock, lib.Log.For<LibraryActions>(), h.Haptics, h.Announcer, readiness, files: files, scrollProbe: scrollProbe, recommendations: h.Recommendations, radio: radio?.Invoke(h), network: h.Network?.Actions, share: h.Sharing, choices: h.Playback.Choices);
            arrange?.Invoke(h);
            var collection = new ServiceCollection().AddSingleton(actions);
            if (player)
            {
                // What the lyrics screen of a track needs beyond the library: the player, the facts of the track, «Найти текст».
                collection.AddSingleton(h.Session).AddSingleton<PocketMusic.Player.ITrackFacts>(h.Facts)
                    .AddSingleton<PocketMusic.Core.Metadata.Lrclib.ILyricsFinder>(h.Finder).AddSingleton<PocketMusic.Player.IShareText>(h.Share);
            }

            if (h.Network is { } streams) collection.AddSingleton(streams.Actions);
            register?.Invoke(h, collection);
            services = collection.BuildServiceProvider();
            LibraryPages.Register(h.Navigator.Pages, services);
            LibraryPages.Root(roots, actions);
            h.Home = new HomeViewModel(h.HomeSource, h.Navigator, library: actions, recommendations: h.Recommendations);
            ShellRoots.Register(roots, h.Home);
            configureRoots?.Invoke(h, roots);
        });
        shell.Shell.SelectTab(TabId.Library);
        shell.View.FinishTransitions();
        shell.Pump();
        return shell;
    }

    [TearDown]
    public void DisposeServices() => services?.Dispose();

    internal static LibraryScreen Screen(ShellHarness h) => (LibraryScreen)h.Shell.SelectedTab.Stack.Top.GetOrCreateView();
    internal static T? Find<T>(Control root, Func<T, bool> match) where T : Control =>
        (root is SheetHost host
            ? host.Children.Skip(1).Where(layer => layer.IsEnabled).SelectMany(layer => layer.GetVisualDescendants())
            : root.GetVisualDescendants()).OfType<T>().FirstOrDefault(c => c.IsEffectivelyVisible && match(c));
    private static string? Label(Button b) => b.Content as string ?? AutomationProperties.GetName(b);
    internal static Button Button(Control root, string label)
    {
        Button? button = null;
        ShellHarness.PumpUntil(() => (button = Find<Button>(root, b => Label(b) == label || AutomationProperties.GetName(b) == label || (b is Chip && AutomationProperties.GetName(b)?.StartsWith(label + ",") == true))) != null);
        return button ?? throw new AssertionException($"No visible button '{label}'");
    }
    private static bool Shown(ShellHarness h, string label) => Find<TextBlock>(Screen(h), t => t.Text == label) != null ||
        Find<ListBox>(Screen(h), _ => true)?.Items.LastOrDefault() is ListSlot { Content: TextBlock footer } && footer.Text == label;
    internal static void Rendered(ShellHarness h, string label)
    {
        ShellHarness.PumpUntil(() => Shown(h, label));
        Assert.That(Shown(h, label), Is.True, label);
    }

    // What a change of the library brings: the screen reads the catalogue again 500 ms after the last change, on a dispatcher timer that
    // runs only while the dispatcher loop does. Under load the timer starts late, so no fixed wait is long enough: wait for the label.
    private static void Refreshed(ShellHarness h, string label)
    {
        ShellHarness.RunUntil(() => Shown(h, label));
        Assert.That(Shown(h, label), Is.True, label);
    }

    [AvaloniaTest]
    public async Task LibraryMenusUseDistinctIconsAndKeepSharingAboveTheLastDivider()
    {
        await using var h = Start(recommendations: true, sharing: true);
        actions.Show(1, TrackMenuContext.Search);
        var sheet = h.View.Sheets;
        var last = Button(sheet, LibraryLabels.Action(LibraryAction.Trash));
        var rows = ((StackPanel)last.Parent!).Children;
        var labels = rows.OfType<Button>().Select(AutomationProperties.GetName).ToList();
        Assert.That(labels.IndexOf(PocketMusic.Texts.EditionTexts.TrackRadio), Is.EqualTo(2));
        Assert.That(labels[^3], Is.EqualTo(LibraryLabels.Action(LibraryAction.LessLike)));
        Assert.That(labels[^4], Is.EqualTo("Исключить исполнителя, Pearl Jam"), "in one step from the track");
        Assert.That(rows.OfType<Border>().Count(), Is.LessThanOrEqualTo(3));
        foreach (var group in new[]
        {
            TrackMenuBuilder.Build("visible", false, true, true, false, false, reactions: true).SelectMany(a => a),
            ObjectMenuBuilder.Build(Section.Playlists, false, reactions: true).SelectMany(a => a),
        })
        {
            var icons = group.Select(a => actions.Item(a, () => Task.CompletedTask).Glyph).ToArray();
            Assert.That(icons, Is.Unique);
            Assert.That(icons, Does.Not.Contain(Icons.ChevronRight));
        }
    }

    [AvaloniaTest]
    public async Task TheAlbumMenuKeepsTheLastGroupForVisibilityAndRemoval()
    {
        await using var h = Start(recommendations: true);
        h.Navigator.Open(new AlbumRef(1));
        Rendered(h, "Album 1");
        h.Click(Button(Screen(h), "Ещё"));
        var trash = Button(h.View.Sheets, LibraryLabels.Action(LibraryAction.Trash));
        var rows = ((StackPanel)trash.Parent!).Children;
        Assert.That(rows.OfType<Border>().Count(), Is.LessThanOrEqualTo(3));
        Assert.That(rows.OfType<Button>().Last(), Is.SameAs(trash));
        Assert.That(rows.OfType<Button>().Select(b => Find<PmIcon>(b, _ => true)!.Text), Is.Unique);
    }

    [AvaloniaTest]
    public async Task TheTrackMenuSharesAndIsPaleWithTheReasonWhileNothingCanGiveTheFile()
    {
        await using var h = Start(height: 1100, sharing: true);
        actions.Show(1, TrackMenuContext.Search);
        var row = Button(h.View.Sheets, "Поделиться, Активируйте Soulseek, чтобы поделиться этим треком");
        Assert.That((row.IsEnabled, ((Control)row.Content!).Opacity), Is.EqualTo((true, .38)));
        h.Pump();
        h.Click(row);
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That((h.Snackbars.Current!.Text, h.Snackbars.Current.ActionLabel), Is.EqualTo(("Активируйте Soulseek, чтобы поделиться этим треком", "Настройки")));

        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO provenance(file_id,source,source_id,url,fetched_at)
            SELECT file_id,'download','YouTube:dQw4w9WgXcQ','https://youtu.be/dQw4w9WgXcQ',1 FROM track_file WHERE track_id=1
            """));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        actions.Show(1, TrackMenuContext.Queue);
        row = Button(h.View.Sheets, "Поделиться");
        h.Pump();
        h.Click(row);
        ShellHarness.PumpUntil(() => h.Share.Shared.Count == 1);
        var link = h.Share.Shared.Single().Split('\n')[^1];
        Assert.That(link, Does.StartWith("https://tsarev-is.github.io/PocketMusic/t/#YdQw4w9WgXcQ~"), "the link of the site with the names of the track");
        Assert.That(PocketMusic.Core.Sharing.ShareLinks.Unwrap(link), Is.EqualTo("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
    }

    [AvaloniaTest]
    public async Task TransferredAlbumBadgeAndFilterShowTheMarkedRelease()
    {
        await using var h = Start(height: 1100);
        var library = h.Library;
        var store = new PocketMusic.Core.Acquisition.WishlistStore(library.Writer, library.Time);
        var transfers = new PocketMusic.Core.Sources.Imports.AccountTransferService(library.Database, library.Writer, store,
            new PocketMusic.Core.Sources.Imports.IdleImportNetworkFactory(),
            library.Log.For<PocketMusic.Core.Sources.Imports.AccountTransferService>());
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO transfer_item(source,kind,item_key,local_ref,name,batch_key,state)
            VALUES('spotify','album','synthetic',1,'Album 1','transfer-test','applied')
            """));
        var original = App.Services;
        using var provider = new ServiceCollection().AddSingleton(transfers).BuildServiceProvider();
        App.Services = provider;
        try
        {
            h.Navigator.Open(new AlbumRef(1));
            Rendered(h, "Сохранён в Spotify");
            h.Shell.HandleBack();
            h.View.FinishTransitions();
            h.Pump();
            h.Click(Button(Screen(h), "Альбомы"));
            var root = Screen(h);
            h.Click(Button(root, "Фильтры"));
            CheckBox? filter = null;
            ShellHarness.PumpUntil(() => (filter = Find<CheckBox>(h.View.Sheets, row =>
                AutomationProperties.GetName(row) == "Сохранённые в сервисах")) is not null);
            Assert.That(filter, Is.Not.Null);
            h.Tap(filter!);
            Assert.That(filter!.IsChecked, Is.True);
            h.View.Sheets.TryCloseTop();
            Assert.That(root.Model.MakeSpec().State.Active.SavedInServices, Is.True);
            Assert.That(await actions.Catalogue.List(root.Model.MakeSpec()).CountAsync(), Is.EqualTo(1));
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task ArtistKeepsItsCollectionAlbumsWhenTheDiscographyIsOffline()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        catalog.Metadata.Network.Offline = true;
        await using var h = Start();
        var id = h.Library.Read(c => c.Scalar<long>("SELECT album_artist_id FROM release ORDER BY id LIMIT 1"));
        using var provider = catalog.Services().AddSingleton(actions)
            .AddSingleton<INavigator>(h.Navigator).AddSingleton(h.Shell).AddSingleton(h.Snackbars).BuildServiceProvider();
        LibraryPages.Register(h.Navigator.Pages, provider);
        Assert.That(h.Navigator.Open(new ArtistRef(id)), Is.True);

        var screen = Screen(h);
        var list = Find<ListBox>(screen, _ => true)!;
        bool CatalogIsListed() => list.Items.OfType<ListSlot>().Any(slot => slot.Content is DiscographySection);
        ShellHarness.PumpUntil(CatalogIsListed);
        Assert.That(CatalogIsListed(), Is.True);
        var slots = list.Items.OfType<ListSlot>().ToList();
        var position = slots.FindIndex(slot => slot.Content is DiscographySection);
        Assert.That(slots.Take(position).Any(slot => slot.Spec?.Section == Section.Albums && slot.Source is not null), Is.True);
        list.ScrollIntoView(position);
        h.Pump();
        ShellHarness.PumpUntil(() => Find<TextBlock>(screen, t => t.Text == "Нет сети") is not null);
        Assert.That(Find<TextBlock>(screen, t => t.Text == "Нет сети"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task SpecialArtistPagesOnlyShowCollectionAlbums()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        await using var h = Start();
        var ids = h.Library.Read(c => c.Query("SELECT DISTINCT album_artist_id FROM release ORDER BY id LIMIT 2", r => r.GetInt64(0)));
        Assert.That(ids, Has.Count.EqualTo(2));
        await h.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE artist SET kind='unknown' WHERE id=@id", ("@id", ids[0]));
            c.Execute("UPDATE artist SET kind='various' WHERE id=@id", ("@id", ids[1]));
        });
        using var provider = catalog.Services().AddSingleton(actions)
            .AddSingleton<INavigator>(h.Navigator).AddSingleton(h.Shell).AddSingleton(h.Snackbars).BuildServiceProvider();
        LibraryPages.Register(h.Navigator.Pages, provider);
        foreach (var id in ids)
        {
            Assert.That(h.Navigator.Open(new ArtistRef(id)), Is.True);
            var list = Find<ListBox>(Screen(h), _ => true)!;
            ShellHarness.PumpUntil(() => list.Items.OfType<ListSlot>().Any(slot => slot.Spec?.Section == Section.Albums));
            Assert.That(list.Items.OfType<ListSlot>().Any(slot => slot.Spec?.Section == Section.Albums), Is.True);
            Assert.That(list.Items.OfType<ListSlot>().Any(slot => slot.Content is DiscographySection), Is.False);
        }
        Assert.That(catalog.Metadata.Network.Requests, Is.Empty);
        Assert.That(catalog.Runtime.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task SectionAutomationExposesOnlyUserFacingNames()
    {
        await using var h = Start();
        static IEnumerable<AutomationPeer> Walk(AutomationPeer peer) =>
            peer.GetChildren().SelectMany(child => Walk(child).Prepend(child));
        foreach (var section in new[] { "", "Плейлисты", "Исполнители", "Альбомы", "Треки", "Папки" })
        {
            if (section.Length > 0) h.Click(Button(Screen(h), section));
            var list = Find<ListBox>(Screen(h), _ => true)!;
            ShellHarness.PumpUntil(() => list.Items.OfType<ListSlot>().Any(slot => slot.Spec?.Section == Screen(h).Model.MakeSpec().Section || slot.Content is Shelf));
            h.Pump();
            var names = Walk(ControlAutomationPeer.CreatePeerForElement(list)).Select(peer => peer.GetName()).ToList();
            Assert.That(names.Any(name => !string.IsNullOrEmpty(name)), Is.True, section);
            foreach (var container in list.GetRealizedContainers())
                Assert.That(ControlAutomationPeer.CreatePeerForElement(container).GetName(), Is.Null.Or.Empty, section);
            Assert.That(names.Where(name => name?.Contains('{') == true || name?.Contains("ListSlot") == true ||
                name?.Contains("PocketMusic.") == true || name?.Contains("Avalonia.") == true), Is.Empty, section);
            Assert.That(list.Background, Is.EqualTo(Brushes.Transparent));
            Assert.That(h.BoundsInWindow(list).Width, Is.EqualTo(Screen(h).Bounds.Width).Within(1));
        }
    }

    [AvaloniaTest]
    public async Task PodcastsChipOpensTheConsentPageWithoutARequest()
    {
        await using var rig = await Podcasts.PodcastRig.CreateAsync(enabled: false);
        await using var h = Start(scale: 2, register: (_, services) => services.AddSingleton(rig.Model));
        Rendered(h, "Недавно добавлено");
        h.Click(Button(Screen(h), "Подкасты"));
        h.View.FinishTransitions();
        h.Pump();
        Assert.That(h.Get<Button>("PodcastEnable").IsEffectivelyVisible, Is.True);
        Assert.That(rig.Http.Calls, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(2)]
    public async Task SectionControlsFitAndShelfSharesTheTitleEdge(double scale)
    {
        await using var h = Start(scale: scale);
        Rendered(h, "Недавно добавлено");
        var root = Screen(h);
        var title = Find<TextBlock>(root, t => t.Text == "Библиотека")!;
        var shelf = Find<TextBlock>(root, t => t.Text == "Недавно добавлено")!;
        Assert.That(h.BoundsInWindow(shelf).X, Is.EqualTo(h.BoundsInWindow(title).X).Within(1));
        var create = Button(root, "Создать");
        Assert.That(create.Bounds.Height, Is.GreaterThanOrEqualTo(48));
        var heading = Find<TextBlock>(root, t => t.Text == "Плейлисты" && AutomationProperties.GetHeadingLevel(t) == 2)!;
        Assert.That(h.BoundsInWindow(heading).Top - h.BoundsInWindow(Find<Shelf>(root, _ => true)!).Bottom, Is.GreaterThanOrEqualTo(16));
        Assert.That(Find<PmIcon>(create, icon => icon.Text == Icons.Add), Is.Not.Null);
        Assert.That(Find<ChipStrip>(root, _ => true)!.Bounds.Width, Is.EqualTo(root.Bounds.Width));
        h.Click(Button(root, "Альбомы"));
        Rendered(h, "3 альбома");
        h.Pump();
        var albums = (Chip)Button(root, "Альбомы");
        Assert.That(albums.Selected, Is.True);
        var strip = Find<ChipStrip>(root, _ => true)!;
        Assert.That(h.BoundsInWindow(albums).Right, Is.LessThanOrEqualTo(root.Bounds.Width),
            $"offset={strip.Offset.X} viewport={strip.Viewport.Width} extent={strip.Extent.Width} chip={albums.Bounds}");
        var controls = new[] { "Сортировка: Дата добавления", "Фильтры", "Вид", "Выбрать", "Поиск в списке" }
            .Select(label => h.BoundsInWindow(Button(root, label))).ToList();
        for (int i = 1; i < controls.Count; i++)
            Assert.That(controls[i].Left, Is.GreaterThanOrEqualTo(controls[i-1].Right - 1));
        Assert.That(controls[^1].Right, Is.LessThanOrEqualTo(root.Bounds.Width));
        h.Click(Button(root, "Сортировка: Дата добавления"));
        var option = Button(h.View.Sheets, "Последнее прослушивание");
        Assert.That(((TextBlock)option.Content!).TextWrapping, Is.EqualTo(TextWrapping.Wrap));
        h.Click(Button(h.View.Sheets, "Готово"));
        strip.Offset = new Vector(strip.Extent.Width, 0);
        h.Pump();
        var folders = Button(root, "Папки");
        var bounds = h.BoundsInWindow(folders);
        Assert.That(bounds.Left, Is.GreaterThanOrEqualTo(0));
        Assert.That(bounds.Right, Is.LessThanOrEqualTo(root.Bounds.Width));
        h.Tap(folders);
        Assert.That(root.Model.RootSection, Is.EqualTo(Section.Folders));
    }

    [AvaloniaTest]
    public async Task NarrowLibraryAtLargeTypeKeepsLongAlbumAndTrackTitlesInsideTheirRows()
    {
        const string albumName = "Очень длинное название альбома для проверки раскладки на экране библиотеки";
        const string trackName = "Очень длинное название трека, которое целиком не помещается";
        await using var h = Start(width: 280, scale: 1.3, height: 1000, arrange: shell =>
            shell.Library.Writer.ExecuteAsync(db =>
            {
                db.Execute("UPDATE release SET title=@title,title_norm=@title WHERE id=1", ("@title", albumName));
                db.Execute("UPDATE recording SET title=@title WHERE id=1", ("@title", trackName));
                db.Execute("UPDATE track SET title_norm=@title,disc_no=1 WHERE id=1", ("@title", trackName));
            }).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Альбомы"));
        Rendered(h, albumName);
        var root = Screen(h);
        var card = Find<AlbumCard>(root, card => card.Tag is ListRow { Id: 1 })!;
        var cardTitle = Find<TextBlock>(card, text => text.Text == albumName)!;
        Assert.That(cardTitle.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
        DesignControlTests.AssertInside(cardTitle, card);
        var neighbor = card.FindAncestorOfType<RowPlace>()!.GetVisualDescendants().OfType<AlbumCard>().FirstOrDefault(other => other != card && other.IsVisible);
        if (neighbor is not null)
            Assert.That(h.BoundsInWindow(card).Intersects(h.BoundsInWindow(neighbor)), Is.False);
        DesignResourceTests.AssertSharedRows(root);

        h.Navigator.Open(new AlbumRef(1));
        Rendered(h, trackName);
        root = Screen(h);
        var heading = Find<TextBlock>(root, text => text.Name == "AlbumHeading")!;
        var track = Find<PocketMusic.DesignSystem.Controls.TrackRow>(root, row => row.Model.Title == trackName)!;
        var trackTitle = Find<TextBlock>(track, label => label.Text == trackName)!;
        var menu = track.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("icon"));
        Assert.Multiple(() =>
        {
            Assert.That(heading.Text, Is.EqualTo(albumName));
            Assert.That(heading.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(trackTitle.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(h.BoundsInWindow(trackTitle).Right, Is.LessThanOrEqualTo(h.BoundsInWindow(menu).Left));
            DesignControlTests.AssertInside(heading, root);
            DesignControlTests.AssertInside(menu, track);
        });
        DesignResourceTests.AssertSharedRows(root);
    }

    [AvaloniaTest]
    public async Task PausedPlaybackStaysQuietThroughTabsAlbumNavigationAndScrolling()
    {
        await using var h = Start(90);
        h.StartAlbum();
        h.Playback.Player.PositionMs = 12_345;
        var buffered = h.Session.Queue.Upcoming.First().EntryId;
        h.Click("MiniPlayPause");
        ShellHarness.RunUntil(() => !h.Session.IsPlaying);
        var calls = h.Playback.Calls.Count;
        h.Shell.SelectTab(TabId.Home);
        h.View.FinishTransitions();
        h.Shell.SelectTab(TabId.Library);
        h.View.FinishTransitions();
        Rendered(h, "Недавно добавлено");
        h.Click(Find<AlbumCard>(Screen(h), _ => true)!);
        ShellHarness.RunUntil(() => h.Shell.SelectedTab.Stack.Top.Target is AlbumRef);
        // A failure of the buffered successor was reported while playing and delivered after the pause.
        h.Playback.Engine.OnPlayerError(Core.Playback.PlaybackIssue.DecodeFailed, buffered, play: true);
        Assert.That(h.Playback.Player.WantsPlayback, Is.False);
        h.View.FinishTransitions();
        ShellHarness.RunUntil(() => Find<TextBlock>(Screen(h), t => t.Name == "AlbumHeading") is not null);
        var list = h.Get<ListBox>("LibraryList");
        list.ScrollIntoView(list.ItemCount - 1);
        h.Pump();
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        ShellHarness.RunUntil(() => !ScrollIndicatorTests.Shown(scroll));
        var line = (ScaleTransform)h.Get<Border>("MiniProgress").RenderTransform!;
        var changes = 0;
        line.PropertyChanged += (_, _) => changes++;
        // A paused session must not even sample the platform position.
        h.Playback.Player.PositionMs++;
        h.Playback.Clock.Advance(TimeSpan.FromSeconds(30));
        h.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(h.Playback.Calls.Skip(calls), Is.Empty);
            Assert.That(h.Playback.Player.WantsPlayback, Is.False);
            Assert.That(h.Session.PositionMs, Is.EqualTo(12_345));
            Assert.That(changes, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task AlbumHeroScrollsIntoToolbarAndFooterEndsList()
    {
        await using var h = Start(90);
        h.Navigator.Open(new AlbumRef(1));
        Rendered(h, "Album 1");
        var root = Screen(h);
        var list = Find<ListBox>(root, _ => true)!;
        var title = Find<TextBlock>(list, t => t.Name == "AlbumHeading")!;
        var back = Button(root, "Назад");
        var toolbar = (Grid)back.Parent!;
        var small = toolbar.Children.OfType<TextBlock>().Single();
        Assert.That(small.IsVisible, Is.False);
        Assert.That(Button(root, "Поиск в списке").Parent, Is.SameAs(toolbar));
        Assert.That(Find<Button>(root, b => Label(b) == "Выбрать"), Is.Null);
        var play = Button(root, "Играть");
        var shuffle = Button(root, "Перемешать");
        Assert.That(play.Classes, Does.Contain("primary"));
        Assert.That(shuffle.Classes, Does.Contain("secondary"));
        Assert.That(Find<PmIcon>(play, i => i.Text == Icons.PlayArrow), Is.Not.Null);
        Assert.That(Find<PmIcon>(shuffle, i => i.Text == Icons.Shuffle), Is.Not.Null);
        Assert.That(play.Bounds.Width, Is.EqualTo(shuffle.Bounds.Width).Within(1));
        Assert.That(play.Bounds.Height, Is.EqualTo(48).Within(1));
        Assert.That(h.BoundsInWindow(play).X, Is.EqualTo(h.BoundsInWindow(title).X).Within(1));
        Assert.That(list.Items.OfType<ListSlot>().Select(slot => slot.Content).OfType<TextBlock>()
            .Select(label => label.Text), Does.Not.Contain("2001"));
        Assert.That(list.Items[^1], Is.TypeOf<ListSlot>());
        Assert.That(((ListSlot)list.Items[^1]!).Content, Is.TypeOf<Shelf>());
        list.ScrollIntoView(list.ItemCount - 1);
        h.Pump();
        Assert.That(small.IsVisible, Is.True);
        var scrollViewer = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.That(ScrollIndicatorTests.Shown(scrollViewer), Is.True, "the bar shows while the list scrolls");
        ShellHarness.RunUntil(() => !ScrollIndicatorTests.Shown(scrollViewer));
        h.Click(Button(root, "Ещё"));
        h.Click(Button(h.View.Sheets, "Выбрать"));
        Assert.That(root.Model.Selecting, Is.True);
    }

    [AvaloniaTest]
    public async Task TheAlbumMarksTheTrackThatPlays_AndMovesTheMarkWithoutRebuildingTheList()
    {
        await using var h = Start(height: 1400);
        var original = App.Services;
        using var provider = new ServiceCollection().AddSingleton(h.Session).BuildServiceProvider();
        App.Services = provider;
        try
        {
            h.Navigator.Open(new AlbumRef(1));
            Rendered(h, "Album 1");
            h.View.FinishTransitions();
            h.Pump();
            var rows = Screen(h).GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.TrackRow>().ToList();
            var ids = rows.Select(r => ((ListRow)r.Tag!).Id).ToArray();
            Assert.That(ids, Has.Length.GreaterThan(1));

            h.Playback.Engine.PlayContext(new(new("album", "1", "Album 1"), ids));
            h.Pump();
            Assert.That(Playing(), Is.EqualTo(new[] { ids[0] }));
            h.Playback.Engine.Next();
            h.Pump();
            Assert.That(Playing(), Is.EqualTo(new[] { ids[1] }));
            Assert.That(Screen(h).GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.TrackRow>(), Is.EqualTo(rows), "the same rows");

            long[] Playing() => [.. rows.Where(r => r.State == Core.Presentation.TrackState.Playing).Select(r => ((ListRow)r.Tag!).Id)];
        }
        finally { App.Services = original; }
    }

    [AvaloniaTest]
    public async Task HoldingATrackSelectsItAndOverflowStillOpensActions()
    {
        await using var h = Start(height: 1400);
        h.Navigator.Open(new AlbumRef(1));
        Rendered(h, "Диск 1");
        h.View.FinishTransitions();
        h.Pump();
        var root = Screen(h);
        var track = Find<PocketMusic.DesignSystem.Controls.TrackRow>(root, _ => true)!;
        var row = (ListRow)track.Tag!;
        var point = h.BoundsInWindow(track).Center;
        h.Window.MouseDown(point, MouseButton.Left);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(600));
        h.Window.MouseUp(point, MouseButton.Left);
        Rendered(h, "Выбрано 1");
        Assert.That(root.Model.Selection.Contains(row.Id), Is.True);
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        h.Shell.HandleBack();
        h.Click(Button(root, string.Format(PocketMusic.Resources.Strings.More, row.Title)));
        Assert.That(Button(h.View.Sheets, "Играть следующим"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task RecentLibraryShelfDefersMetadataRefreshUntilTheOriginalCardOpens()
    {
        await using var h = Start();
        Rendered(h, "Недавно добавлено");
        var screen = Screen(h);
        var shelf = Find<Shelf>(screen, _ => true)!;
        var cards = shelf.GetVisualDescendants().OfType<AlbumCard>().ToArray();
        Assert.That(cards, Has.Length.EqualTo(3));
        var originalServices = App.Services;
        App.Services = new ShelfPressServices(originalServices);
        try
        {
            var point = h.BoundsInWindow(cards[1]).Center;
            h.Window.MouseDown(point, MouseButton.Left);
            Assert.That(cards[1].IsPressed, Is.True);
            await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET added_at=100 WHERE release_id=1"));
            // Wait for the read to end (put off for the finger or done), not for a time: a late read cannot pass for a kept card.
            var loads = screen.LoadsFinished;
            screen.RefreshCatalogue();
            ShellHarness.RunUntil(() => screen.LoadsFinished > loads);
            Assert.That(shelf.GetVisualDescendants().OfType<AlbumCard>().ElementAt(1), Is.SameAs(cards[1]));
            h.Window.MouseUp(point, MouseButton.Left);
            ShellHarness.PumpUntil(() => h.Shell.SelectedTab.Stack.Top.Target is AlbumRef);
            Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(2)));
        }
        finally
        {
            App.Services = originalServices;
        }
    }

    private sealed class ShelfPressServices(IServiceProvider? fallback) : IServiceProvider
    {
        // This gesture stays a click while the test waits for an asynchronous catalogue write.
        private static readonly HostAppearance Host = new(_ => { }, _ => { }, () => null, () => TimeSpan.FromMinutes(1));

        public object? GetService(Type serviceType) =>
            serviceType == typeof(HostAppearance) ? Host : fallback?.GetService(serviceType);
    }

    [AvaloniaTest]
    public async Task RecentLibraryShelfRefreshesInPlaceAfterLibraryChanges()
    {
        await using var h = Start();
        Rendered(h, "Недавно добавлено");
        var screen = Screen(h);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at)
            VALUES(4,'New scan album','new scan album',1,100);
            UPDATE track SET release_id=4,added_at=100 WHERE id=1;
            """));
        h.Library.Events.Raise(new LibraryChange([1], LibraryChangeKind.Added));
        Refreshed(h, "New scan album");
        Assert.That(Screen(h), Is.SameAs(screen));
    }

    [AvaloniaTest]
    public async Task HoldingARecentHomeAlbumOpensTheLibraryAlbumMenu()
    {
        await using var h = Start();
        h.HomeSource.Snapshot = new(3, [], [FakeHomeSource.Album(1, "Album 1")], 0);
        h.HomeSource.RaiseChanged();
        h.Shell.SelectTab(TabId.Home);
        h.View.FinishTransitions();
        h.Pump();
        var shelf = h.Get<Control>("RecentShelf");
        ShellHarness.PumpUntil(() => shelf.GetVisualDescendants().OfType<AlbumCard>().Any());
        var card = shelf.GetVisualDescendants().OfType<AlbumCard>().Single();
        var point = h.BoundsInWindow(card).Center;
        h.Window.MouseDown(point, MouseButton.Left);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(850));
        h.Window.MouseUp(point, MouseButton.Left);
        Assert.That(Button(h.View.Sheets, "Играть"), Is.Not.Null);
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.Null);
    }

    [AvaloniaTest]
    public async Task OneTrackAlbumShowsTheOtherAlbumAsATitledShelfWithArtwork()
    {
        await using var h = Start(tracks: 3, height: 1100, arrange: host =>
            host.Library.Writer.ExecuteAsync(c => c.Execute("""
                UPDATE release SET title='Eat It',title_norm='eat it' WHERE id=1;
                UPDATE release SET title='Br@t',title_norm='br@t' WHERE id=3;
                UPDATE recording SET duration_ms=180000 WHERE id=1
                """)).GetAwaiter().GetResult());
        h.Navigator.Open(new AlbumRef(1));
        h.View.FinishTransitions();
        Rendered(h, "Ещё у исполнителя");
        var screen = Screen(h);
        var shelf = Find<Shelf>(screen, s => s.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Ещё у исполнителя"))!;
        var card = shelf.GetVisualDescendants().OfType<AlbumCard>().Single();
        Assert.That(card.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Br@t"), Is.True);
        Assert.That(card.Cover.IsEffectivelyVisible && card.Cover.Bounds.Width >= 48, Is.True);
        Assert.That(screen.GetVisualDescendants().OfType<TextBlock>().Count(x => x.Text == "1 трек · 3 мин"), Is.Zero,
            "The album header already includes the track count and duration.");
    }

    [AvaloniaTest]
    public async Task TrackActionMenuLoadsEmbeddedArtwork()
    {
        await using var h = Start(arrange: h =>
        {
            h.Playback.Catalogue.WithArtwork = true;
            h.Library.Writer.ExecuteAsync(c => c.Execute("""
                INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES
                    (1,'album-cover','embedded','other.mp3','image/jpeg'),(2,'track-cover','embedded','test.mp3','image/jpeg');
                UPDATE release SET artwork_id=1 WHERE id=1;
                UPDATE file SET artwork_id=2 WHERE id=1;
                """)).GetAwaiter().GetResult();
        });
        var tracks = actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: 1));
        Assert.That((await tracks.GetPageAsync(0)).Single().Cover, Is.EqualTo("track-cover"));
        actions.Show(1, TrackMenuContext.NowPlaying);
        Button(h.View.Sheets, "Играть следующим");
        Assert.That(Find<Artwork>(h.View.Sheets, art => art.Source is CoverImage), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task AReplacedLibraryRootLeavesSectionRequestsToTheVisibleView()
    {
        await using var h = Start();
        var model = new LibraryScreenModel(actions);
        var window = new Window { Content = new LibraryScreen(model), Width = 360, Height = 800 };
        window.Show();
        try
        {
            window.Content = null;
            model.ShowSection(Section.Albums);
            Assert.That(model.RootSection, Is.EqualTo(Section.Albums));
            var current = new LibraryScreen(model);
            window.Content = current;
            ShellHarness.PumpUntil(() => current.LoadsFinished > 0 && current.Quiet);
            model.ShowSection(Section.Tracks);
            ShellHarness.PumpUntil(() => current.Quiet);
            Assert.That(current.GetVisualDescendants().OfType<DesignSystem.Controls.TrackRow>(), Is.Not.Empty);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task RootSectionTogglesAndBackReturnsThroughOverview()
    {
        await using var h = Start();
        Rendered(h, "Недавно добавлено");
        h.Click(Button(Screen(h), "Альбомы"));
        Rendered(h, "3 альбома");
        Assert.That(Screen(h).Model.RootSection, Is.EqualTo(Section.Albums));
        Assert.That(h.Shell.HandleBack(), Is.True);
        Assert.That(Screen(h).Model.Overview, Is.True);
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "24 трека · 24 мин");
        h.Click(Button(Screen(h), "Треки"));
        Assert.That(Screen(h).Model.Overview, Is.True);
        h.Shell.HandleBack();
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
    }

    [AvaloniaTest]
    public async Task ImportOpenRoutesSingleAlbumAndMixedBatchesInsideCurrentStack()
    {
        await using var h = Start();
        IImportNavigator import = new LibraryImportNavigator(h.Navigator, actions.Catalogue, NullLogger<LibraryImportNavigator>.Instance);
        Assert.That(import.CanOpen, Is.True);
        import.OpenTracks([1], []);
        ShellHarness.PumpUntil(() => h.Shell.SelectedTab.Stack.Top.Target is AlbumRef);
        Rendered(h, "Album 1");
        Assert.That(Screen(h).Model.Target, Is.EqualTo(new AlbumRef(1)));
        Rendered(h, "Диск 1");
        Find<ListBox>(Screen(h), _ => true)!.ScrollIntoView(5);
        h.Pump();
        Rendered(h, "Диск 2");
        import.OpenTracks([1, 2], [1, 2]);
        Rendered(h, "Недавно добавлено");
        Rendered(h, "3 альбома");
        Assert.That(Screen(h).Model.Target, Is.TypeOf<RecentlyAddedRef>());
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
    }

    [AvaloniaTest]
    public async Task TrackSearchSelectionAndSortUseTheRealVirtualList()
    {
        await using var h = Start(90);
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "90 треков · 1 ч 30 мин");
        h.Click(Button(Screen(h), "К букве…"));
        h.Click(Button(h.View.Sheets, "S"));
        h.Click(Button(Screen(h), "Поиск в списке"));
        var query = Find<TextBox>(Screen(h), t => t.PlaceholderText == "Поиск в списке")!;
        Assert.That(query.FindAncestorOfType<PocketMusic.Search.SearchField>(), Is.Not.Null);
        query.Text = "Song 000014";
        Rendered(h, "1 трек · 1 мин");
        h.Click(Button(Screen(h), "Выбрать"));
        Rendered(h, "Выбрано 0");
        var check = Find<CheckBox>(Screen(h), _ => true);
        ShellHarness.PumpUntil(() => (check = Find<CheckBox>(Screen(h), _ => true)) != null);
        check!.IsChecked = true;
        Rendered(h, "Выбрано 1");
        h.Click(Button(Screen(h), "В конец очереди"));
        ShellHarness.PumpUntil(() => h.Playback.Calls.Contains("AddToEnd(14)"));
        Assert.That(h.Playback.Calls, Does.Contain("AddToEnd(14)"));
        Assert.That(Screen(h).Model.Selecting, Is.False);
        h.Shell.HandleBack();
        Rendered(h, "90 треков · 1 ч 30 мин");
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(3)]
    public async Task EmptyPlaylistsOfferActionsForTheStateOfTheCollection(int tracks)
    {
        await using var import = await Import.ImportFixture.CreateAsync();
        await using var h = Start(tracks, arrange: shell =>
        {
            var lib = import.Library;
            var folders = new FolderStepViewModel(shell.Status, lib.AppState,
                new FolderFinder(lib.Storage, NullLogger<FolderFinder>.Instance), import.Service, lib.Storage, import.Data.Files,
                NullLogger<FolderStepViewModel>.Instance);
            shell.ImportEntry = new ImportEntryViewModel(import.Service, new Import.FakePicker(), folders, NullLogger<ImportEntryViewModel>.Instance);
        });
        h.Click(Button(Screen(h), "Плейлисты"));
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        Rendered(h, "Своих плейлистов пока нет");
        Rendered(h, "Любимое");
        Assert.That(Find<EmptyState>(Screen(h), _ => true), Is.Null);
        Assert.That(Shown(h, "0 плейлистов"), Is.False);
        h.Tap(Button(Screen(h), "Создать"));
        var sheet = h.View.Sheets.Current!;
        Assert.That(sheet.GetVisualDescendants().OfType<ItemSurface>().Select(Label),
            Is.EqualTo(new[] { "Плейлист", "Умный плейлист", "Папка" }));
        h.Tap(Button(sheet, "Умный плейлист"));
        ShellHarness.RunUntil(() => h.View.Sheets.Current?.Name == "SmartEditor");
    }

    [AvaloniaTest]
    public async Task EmptyFavoritesAndCreatePlaylistHaveReachableActions()
    {
        await using var h = Start(0);
        h.Click(Button(Screen(h), "Плейлисты"));
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        Rendered(h, "Пока пусто");
        h.Click(Button(Screen(h), "Создать"));
        h.Click(Button(h.View.Sheets, "Плейлист"));
        var name = Find<TextBox>(h.View.Sheets, _ => true)!;
        var create = Button(h.View.Sheets, "Создать");
        Assert.That(name.IsFocused, Is.True);
        Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Text == "Введите название"), Is.Null);
        name.Text = "  ";
        h.Pump();
        Assert.That(create.IsEnabled, Is.False);
        Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Text == "Введите название"), Is.Null);
        h.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        h.Pump();
        Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Text == "Введите название"), Is.Not.Null);
        name.Text = "Дорога";
        h.Pump();
        Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Text == "Введите название"), Is.Null);
        name.Focus();
        double height = h.Window.ClientSize.Height;
        var pane = new Rect(0, height - 324, h.Window.ClientSize.Width, 300);
        h.View.Insets.Override(new Thickness(0, 0, 0, 24), InsetsHost.KeyboardOverlap(height, pane));
        h.Pump();
        Assert.That(h.BoundsInWindow(create).Bottom, Is.LessThanOrEqualTo(pane.Top));
        Assert.That(h.Shell.HandleBack(), Is.True);
        Assert.That(h.View.Sheets.IsOpen, Is.True);
        h.View.Insets.Override(default);
        h.Pump();
        Assert.That(h.Shell.HandleBack(), Is.True);
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        Assert.That(await actions.Playlists.FindByNameAsync("Дорога"), Is.Null);
        h.Click(Button(Screen(h), "Создать"));
        h.Click(Button(h.View.Sheets, "Плейлист"));
        Find<TextBox>(h.View.Sheets, _ => true)!.Text = "Дорога";
        h.Pump();
        h.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        ShellHarness.PumpUntil(() => h.Shell.SelectedTab.Stack.Top.Target is PlaylistRef);
        Rendered(h, "Плейлист пока пуст");
        Assert.That(Button(Screen(h), "Добавить треки").IsEnabled, Is.True);
        h.Click(Button(Screen(h), "Изменить"));
        Assert.That(Button(Screen(h), "Готово").IsEnabled, Is.True);
        h.Shell.HandleBack();
        Assert.That(Screen(h).Model.Editing, Is.False);
    }

    [AvaloniaTest]
    public async Task FilteringAndPersistentSortChangeRowsAndOfferReset()
    {
        await using var h = Start(arrange: h => h.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO lyrics(recording_id,plain,source,fetched_at,outcome) VALUES(3,'words','tag',1,'plain'),(4,'words','tag',1,'plain')")).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "24 трека · 24 мин");
        h.Click(Button(Screen(h), "Фильтры"));
        void Check(string label)
        {
            CheckBox? box = null;
            ShellHarness.PumpUntil(() => (box = Find<CheckBox>(h.View.Sheets, b => Equals(b.Content, label))) != null);
            Assert.That(box, Is.Not.Null, label);
            box!.IsChecked = true;
        }
        Check("FLAC"); Check("Opus"); Check("С текстом");
        h.Click(Button(h.View.Sheets, "Готово"));
        Rendered(h, "2 трека · 2 мин");
        h.Click(Button(Screen(h), "Фильтры (2)"));
        Check("Только любимое");
        h.Click(Button(h.View.Sheets, "Готово"));
        Rendered(h, "Ничего не подходит под фильтры");
        h.Tap(Button(Screen(h), "Сбросить фильтры"));
        Rendered(h, "24 трека · 24 мин");
        h.Click(Button(Screen(h), "Сортировка: Название"));
        h.Click(Button(h.View.Sheets, "Длительность"));
        h.Click(Button(h.View.Sheets, "По убыванию"));
        h.Click(Button(h.View.Sheets, "Готово"));
        ShellHarness.PumpUntil(() => Screen(h).Model.State?.Descending == true);
        Assert.That(Screen(h).Model.State!.Sort, Is.EqualTo(ListSort.Duration));
        Rendered(h, "Song 000024");
        h.Click(Button(Screen(h), "Исполнители"));
        Rendered(h, "2 исполнителя");
        Assert.That(Find<Button>(Screen(h), b => Label(b) == "Фильтры"), Is.Null);
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "Song 000024");
        Assert.That(Screen(h).Model.State!.Descending, Is.True);
    }

    [AvaloniaTest]
    [TestCase(360, 1, 2)]
    [TestCase(720, 1, 4)]
    [TestCase(360, 1.5, 1)]
    public async Task AlbumGridRespondsToViewportAndFontAndRemembersList(double width, double scale, int columns)
    {
        await using var h = Start(width: width, scale: scale);
        h.Click(Button(Screen(h), "Альбомы"));
        Rendered(h, "3 альбома");
        h.Pump();
        var list = Find<ListBox>(Screen(h), _ => true)!;
        Assert.That(list.ItemsPanelRoot, Is.InstanceOf<VirtualizingStackPanel>());
        Assert.That(((ListSlot)list.Items[0]!).Columns, Is.EqualTo(columns));
        var cards = list.GetVisualDescendants().OfType<AlbumCard>().ToList();
        var peer = ControlAutomationPeer.CreatePeerForElement(cards[0]);
        Assert.That(peer.GetChildren(), Is.Empty);
        Assert.That(((Control)cards[0].Content!).IsHitTestVisible, Is.False);
        Assert.That(peer.GetName(), Does.Contain("Album"));
        if (scale >= 1.5)
        {
            var title = Find<TextBlock>(cards[0], text => text.Text?.StartsWith("Album") == true)!;
            Assert.That(title.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(title.MaxLines, Is.Zero);
        }
        if (columns == 2)
        {
            var left = h.BoundsInWindow(cards[0]);
            var right = h.BoundsInWindow(cards[1]);
            Assert.That(left.X, Is.EqualTo(16).Within(1));
            Assert.That(right.Left - left.Right, Is.EqualTo(16).Within(1));
            Assert.That(h.BoundsInWindow(cards[2]).Top - left.Bottom, Is.EqualTo(16).Within(1));
            Assert.That(right.Right, Is.EqualTo(width - 16).Within(1));
        }
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busyWriter = h.Library.Writer.ExecuteAsync(_ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The view did not release the pending write.");
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            h.Click(Button(Screen(h), "Вид"));
            Assert.That(Screen(h).Model.State?.Grid, Is.False);
            h.Click(Button(Screen(h), "Треки")); h.Click(Button(Screen(h), "Альбомы"));
            // The read has reached the saved state and waits for the blocked write instead of taking what is stored now.
            ShellHarness.RunUntil(() => Screen(h).WaitingForListState);
            Assert.That(Screen(h).Model.State, Is.Null);
        }
        finally
        {
            release.Set();
            await busyWriter;
        }
        Rendered(h, "3 альбома");
        ShellHarness.PumpUntil(() => Screen(h).Model.State is not null);
        Assert.That(Screen(h).Model.State!.Grid, Is.False);
    }

    [AvaloniaTest]
    public async Task ScanInsertsAboveAnchorAndVirtualizesTwoThousandRows()
    {
        await using var h = Start(2500);
        h.Click(Button(Screen(h), "Треки"));
        var list = Find<ListBox>(Screen(h), _ => true)!;
        ShellHarness.PumpUntil(() => list.ItemCount == 2501);
        list.ScrollIntoView(2100);
        h.Pump();
        ShellHarness.PumpUntil(() => Find<TextBlock>(list, t => t.Text == "Song 002101") != null);
        var before = Find<TextBlock>(list, t => t.Text == "Song 002101")!;
        var y = h.BoundsInWindow(before).Y;
        var source = list.ItemsSource;
        var chip = Button(Screen(h), "Треки");
        var search = Button(Screen(h), "Поиск в списке");
        var title = Find<TextBlock>(Screen(h), t => t.Text == "Библиотека")!;
        Assert.That(title.Classes.Contains("TextHeadline"), Is.True);
        Assert.That(list.GetRealizedContainers().Count(), Is.LessThan(80));
        Assert.That(h.BoundsInWindow(Button(Screen(h), "Поиск в списке")).Y, Is.InRange(0, 320));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<300)
            INSERT INTO track(recording_id,release_id,title_norm,added_at) SELECT 1,1,'ария',1 FROM n
            """));
        h.Library.Events.Raise(new([1], LibraryChangeKind.Added));
        ShellHarness.RunUntil(() => list.ItemCount == 2801 && Find<TextBlock>(list, t => t.Text == "Song 002101") != null);
        h.Pump();
        Assert.That(list.ItemCount, Is.EqualTo(2801));
        Assert.That(list.ItemsSource, Is.SameAs(source));
        Assert.That(Button(Screen(h), "Треки"), Is.SameAs(chip));
        Assert.That(Button(Screen(h), "Поиск в списке"), Is.SameAs(search));
        Assert.That(Find<TextBlock>(Screen(h), t => t.Text == "Библиотека"), Is.SameAs(title));
        Assert.That(h.BoundsInWindow(Find<TextBlock>(list, t => t.Text == "Song 002101")!).Y, Is.EqualTo(y).Within(2));
    }

    [AvaloniaTest]
    public async Task ScrollingDuringCatalogueReadPreservesTheNewViewport()
    {
        await using var h = Start(2500);
        h.Click(Button(Screen(h), "Треки"));
        var list = Find<ListBox>(Screen(h), _ => true)!;
        ShellHarness.PumpUntil(() => list.ItemCount == 2501);
        list.ScrollIntoView(1600);
        h.Pump();
        Rendered(h, "Song 001601");
        list.ScrollIntoView(400);
        h.Pump();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO track(recording_id,release_id,title_norm,added_at) VALUES (1,1,'ария',1)
            """));
        // The read is held open once it has started (a read put off for the scroll just before starts with the next refresh); the list
        // moves while it runs.
        var screen = Screen(h);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        screen.ReadGate = () =>
        {
            started.TrySetResult();
            return release.Task;
        };
        screen.RefreshCatalogue();
        ShellHarness.RunUntil(() => started.Task.IsCompleted);
        screen.ReadGate = null;
        list.ScrollIntoView(1600);
        h.Pump();
        Rendered(h, "Song 001601");
        var y = h.BoundsInWindow(Find<TextBlock>(list, t => t.Text == "Song 001601")!).Y;
        Assert.That(list.ItemCount, Is.EqualTo(2501), "the held read has not changed the list");
        release.SetResult();
        // The read that saw the scroll puts itself off; the next one lands.
        ShellHarness.RunUntil(() => list.ItemCount == 2502);
        Assert.That(list.ItemCount, Is.EqualTo(2502));
        Rendered(h, "Song 001601");
        Assert.That(h.BoundsInWindow(Find<TextBlock>(list, t => t.Text == "Song 001601")!).Y,
            Is.EqualTo(y).Within(2));
    }

    [AvaloniaTest]
    public async Task SearchResultFavoriteRecordsTheSearchSurface()
    {
        await using var h = Start(journal: true);
        actions.Show(1, TrackMenuContext.Search);
        h.Click(Button(h.View.Sheets, PocketMusic.Resources.Strings.FavoriteAddAction));
        ShellHarness.PumpUntil(() => actions.Favorites.IsTrackFavorite(1));
        Assert.That(h.Library.Read(c => c.Scalar<string>(
            "SELECT surface FROM feedback WHERE kind='like' AND target_type='recording' AND target_id=1")), Is.EqualTo("search"));
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task ArtistRowsAndPinsOpenFromEveryCorner(int corner)
    {
        await using var h = Start(arrange: _ => actions.Pins.PinAsync(new("release", 1)).GetAwaiter().GetResult());
        var pin = Button(Screen(h), "Альбом „Album 1“, по нажатию: открыть");
        DesignControlTests.TapRowCorner(h.Window, pin, corner);
        Assert.That(Screen(h).Model.Target, Is.EqualTo(new AlbumRef(1)));
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        h.Click(Button(Screen(h), "Исполнители"));
        ItemSurface? artist = null;
        ShellHarness.PumpUntil(() =>
            (artist = Find<ItemSurface>(Screen(h), row => AutomationProperties.GetName(row)?.StartsWith("Земфира,", StringComparison.Ordinal) == true)) is not null);
        Assert.That(artist?.Parent, Is.TypeOf<ItemRow>());
        var row = (ItemRow)artist!.Parent!;
        var menu = row.Children.OfType<Button>().Single(button => button != artist);
        DesignControlTests.AssertItemFeedback(h.Window, row, artist);
        DesignControlTests.TapRowCorner(h.Window, row, corner, rightInset: menu.Bounds.Width);
        Assert.That(Screen(h).Model.Target, Is.EqualTo(new ArtistRef(1)));
    }

    [AvaloniaTest]
    [TestCase(1, 3)]
    [TestCase(1.5, 1)]
    public async Task PinAutomationTapOrderAndLimitAreObservable(double scale, int columns)
    {
        await using var h = Start(scale: scale, arrange: h =>
        {
            foreach (var target in new[] { new PinTarget("release", 1), new("release", 2), new("release", 3), new("artist", 1), new("artist", 2) })
                actions.Pins.PinAsync(target).GetAwaiter().GetResult();
            actions.Pins.SetActionAsync(new("release", 1), "play").GetAwaiter().GetResult();
        });
        var tile = Button(Screen(h), "Альбом „Album 1“, по нажатию: играть");
        Assert.That(tile.GetVisualAncestors().OfType<UniformGrid>().First().Columns, Is.EqualTo(columns));
        h.Click(Button((StackPanel)tile.Parent!, "Ещё"));
        var shuffle = Button(h.View.Sheets, "Перемешать");
        var choices = ((StackPanel)shuffle.Parent!).Children.OfType<Button>().Take(3);
        Assert.That(choices.Select(b => Find<PmIcon>(b, _ => true)!.Text), Is.EqualTo(new[] { Icons.ChevronRight, Icons.Check, Icons.Shuffle }));
        h.View.Sheets.TryCloseTop();
        h.View.FinishTransitions();
        h.Click(tile);
        ShellHarness.PumpUntil(() => h.Playback.Calls.Contains("PlayContext(album)"));
        Assert.That(h.Playback.Calls, Does.Contain("PlayContext(album)"));
        Assert.That(Screen(h).Model.Overview, Is.True);
        for (int i = 1; i <= 4; i++)
            await actions.Pins.PinAsync(new("playlist", await actions.Playlists.CreateAsync($"Playlist {i}")));
        await actions.ExecuteAsync(LibraryAction.Pin, new(5, "Новый", "", Section.Playlists), Screen(h).Model);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Закреплено 9 из 9 · открепите что-нибудь"));
        Assert.That(h.Haptics.Performed.Count(x => x == Haptic.Reject), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task NowPlayingMenuQueuesAndOpensMultipleArtistChooser()
    {
        await using var h = Start();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO recording_artist(recording_id,artist_id,role,position) VALUES(1,1,'feat',1)"));
        actions.Show(1, TrackMenuContext.NowPlaying);
        h.Click(Button(h.View.Sheets, "Играть следующим"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current?.Operation != null);
        Assert.That(h.Snackbars.Current!.Text, Does.Contain("Song 000001"));
        Assert.That(h.Haptics.Performed.Count(x => x == Haptic.Confirm), Is.EqualTo(1));
        h.Snackbars.Activate(h.Snackbars.Current);
        Assert.That(h.Playback.Calls.Any(x => x == "Undo"), Is.True);
        actions.Show(1, TrackMenuContext.NowPlaying);
        h.Click(Button(h.View.Sheets, "К исполнителю"));
        h.Click(Button(h.View.Sheets, "Pearl Jam"));
        Rendered(h, "Pearl Jam");
        Assert.That(Screen(h).Model.Target, Is.EqualTo(new ArtistRef(2)));
        Rendered(h, "Ваше любимое");
    }

    [AvaloniaTest]
    public async Task PickerAddsOnlyNewTracksAndRemovalUndoRestoresPositions()
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Вечер", [1]);
        h.Navigator.Open(new PlaylistRef(id));
        h.Click(Button(Screen(h), "Добавить треки"));
        Rendered(h, "Добавить треки");
        CheckBox Check(string label)
        {
            CheckBox? result = null;
            ShellHarness.PumpUntil(() => (result = Find<CheckBox>(Screen(h), c => c.Tag is ListRow row && row.Title == label)) != null);
            return result!;
        }
        Assert.That(Check("Song 000001").IsEnabled, Is.False);
        var second = Check("Song 000002");
        Assert.That(Find<TextBox>(Screen(h), t => t.PlaceholderText == "Поиск в списке")!.IsFocused, Is.False, "the keyboard would cover the list to choose from");
        Assert.That(Find<Button>(Screen(h), b => Label(b) == "Добавить (0)"), Is.Null);
        Assert.That(second.Classes, Does.Contain("row"));
        var track = Find<DesignSystem.Controls.TrackRow>(second, _ => true)!;
        Assert.That(track.ShowActions, Is.False);
        Assert.That(track.Model.Artist, Is.Not.Empty);
        Assert.That(track.ArtworkSlot.IsEffectivelyVisible, Is.True);
        Assert.That(AutomationProperties.GetName(second), Does.Contain(track.Model.Artist));
        h.Tap(second);
        Assert.That(second.IsChecked, Is.True);
        Check("Song 000003").IsChecked = true;
        Check("Song 000004").IsChecked = true;
        var add = Button(Screen(h), "Добавить (3)");
        Assert.That(add.Bounds.Width, Is.EqualTo(Screen(h).Bounds.Width - 32).Within(1));
        h.Click(add);
        ShellHarness.PumpUntil(() => Screen(h).Model.Target is PlaylistRef);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Добавлено 3 трека в „Вечер“"));
        var model = Screen(h).Model;
        await actions.RemoveEntriesAsync(id, (await actions.Playlists.ItemsAsync(id)).Skip(1).Select(item => item.EntryId).ToList());
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Убрано 3 трека из „Вечер“"));
        h.Snackbars.Activate(h.Snackbars.Current);
        ShellHarness.PumpUntil(() => actions.Playlists.ItemsAsync(id).GetAwaiter().GetResult().Count == 4);
        Assert.That((await actions.Playlists.ItemsAsync(id)).Select(i => i.Track), Is.EqualTo(new[] { 1, 2, 3, 4 }));
        await actions.ExecuteAsync(LibraryAction.Delete, (await actions.ObjectAsync(new PlaylistRef(id)))!, model);
        Assert.That(h.Shell.SelectedTab.Stack.CanPop, Is.False);
        h.Snackbars.Activate(h.Snackbars.Current!);
        ShellHarness.PumpUntil(() => actions.Playlists.FindByNameAsync("Вечер").GetAwaiter().GetResult() == id);
        Assert.That(await actions.Playlists.FindByNameAsync("Вечер"), Is.EqualTo(id));
    }

    [AvaloniaTest]
    public async Task SlowReadShowsSkeletonsAndFailedReadCanBeRetried()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            await using var ready = new LibraryDbWriter(new LibraryDatabase(path), NullLogger<LibraryDbWriter>.Instance);
            await using var h = Start(readiness: ready);
            h.Click(Button(Screen(h), "Альбомы"));
            ShellHarness.RunUntil(() => Find<Skeleton>(Screen(h), _ => true) != null);
            Assert.That(Find<Skeleton>(Screen(h), _ => true), Is.Not.Null);
            await h.Library.Writer.ExecuteAsync(c => c.Execute("ALTER TABLE ui_list_state RENAME TO broken"));
            await ready.MigrateAsync(new MigrationRunner());
            Rendered(h, "Не удалось открыть список. Повторите.");
            Assert.That(Find<ListBox>(Screen(h), _ => true)!.ItemsPanelRoot, Is.InstanceOf<VirtualizingStackPanel>());
            Assert.That(h.Snackbars.Current, Is.Null);
            await h.Library.Writer.ExecuteAsync(c => c.Execute("ALTER TABLE broken RENAME TO ui_list_state"));
            h.Tap(Button(Screen(h), "Повторить"));
            Rendered(h, "3 альбома");
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task GroupHideDecreasesTotalAndOneUndoRestoresAllRows()
    {
        await using var h = Start(12);
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "12 треков · 12 мин");
        h.Click(Button(Screen(h), "Выбрать"));
        Rendered(h, "Выбрано 0");
        Assert.That(Button(Screen(h), "Играть").IsEffectivelyEnabled, Is.False);
        h.Click(Button(Screen(h), "Выбрать все"));
        Rendered(h, "Выбрано 12");
        h.Click(Find<Button>(Screen(h), b => Equals(b.Content, "Ещё"))!);
        h.Click(Button(h.View.Sheets, "Скрыть"));
        Rendered(h, "Треков пока нет");
        Assert.That(Screen(h).Model.Selecting, Is.False);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Скрыто 12 треков"));
        h.Snackbars.Activate(h.Snackbars.Current);
        Refreshed(h, "12 треков · 12 мин");
    }

    [AvaloniaTest]
    public async Task EditPersistsWhileTypingAndCancelledPhotoKeepsCover()
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Вечер", [1, 2, 3]);
        await actions.Playlists.EditAsync(id, "Вечер", "Описание", "original.jpg");
        h.Navigator.Open(new PlaylistRef(id));
        h.Click(Button(Screen(h), "Изменить"));
        TextBox? name = null;
        ShellHarness.PumpUntil(() => (name = Find<TextBox>(Screen(h), t => t.PlaceholderText == "Название")) != null);
        name!.Text = "Дорога";
        ShellHarness.PumpUntil(() => actions.Playlists.FindByNameAsync("Дорога").GetAwaiter().GetResult() == id);
        // The write is announced before it ends: once no edit is being written, the screen has decided about a read; a read it scheduled
        // would run before the screen is quiet.
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        Assert.That(Find<TextBox>(Screen(h), t => t.PlaceholderText == "Название"), Is.SameAs(name));
        var cover = Find<Button>(Screen(h), button => button.Name == "PlaylistCoverButton")!;
        Assert.That(AutomationProperties.GetName(cover), Is.EqualTo("Выбрать обложку"));
        h.Tap(cover);
        Assert.That(((Picker)actions.Picker).Calls, Is.EqualTo(1));
        var choose = Find<SettingsRow>(Screen(h), row => row.Label == "Выбрать обложку")!;
        Assert.That(choose.FindAncestorOfType<SettingsCard>(), Is.Not.Null);
        h.Click((Button)choose.FocusTarget);
        Assert.That(((Picker)actions.Picker).Calls, Is.EqualTo(2));
        Assert.That((await actions.ObjectAsync(new PlaylistRef(id)))!.Cover, Is.EqualTo("original.jpg"));
        name.Text = "  ";
        h.Click(Button(Screen(h), "Готово"));
        Rendered(h, "Дорога");
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Название не может быть пустым"));
        Assert.That(await actions.Playlists.FindByNameAsync("Дорога"), Is.EqualTo(id));
    }

    [AvaloniaTest]
    public async Task TypingAsTheCoverIsSavedKeepsThePhotoAndDoneFinishesTheEdit()
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Вечер", [1, 2, 3]);
        h.Navigator.Open(new PlaylistRef(id));
        h.Click(Button(Screen(h), "Изменить"));
        TextBox? name = null;
        ShellHarness.PumpUntil(() => (name = Find<TextBox>(Screen(h), t => t.PlaceholderText == "Название")) is not null);
        var restore = Find<SettingsRow>(Screen(h), row => row.Label == "Вернуть мозаику")!;
        Assert.That(restore.IsEnabled, Is.False);
        ((Picker)actions.Picker).Photo = "chosen.jpg";
        using var release = new ManualResetEventSlim();
        var pending = h.Library.Writer.ExecuteAsync(_ =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        });
        try
        {
            h.Tap(Find<Button>(Screen(h), b => b.Name == "PlaylistCoverButton")!);
            name!.Text = "Дорога";
            h.Pump();
        }
        finally { release.Set(); }
        await pending;
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        Assert.That((await actions.ObjectAsync(new PlaylistRef(id)))!.Cover, Is.EqualTo("chosen.jpg"));
        Assert.That(restore.IsEnabled, Is.True);
        h.Click((Button)restore.FocusTarget);
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        Assert.That((await actions.ObjectAsync(new PlaylistRef(id)))!.Cover, Is.Null);
        Assert.That(Find<TextBox>(Screen(h), t => t.PlaceholderText == "Название"), Is.SameAs(name));
        name!.Focus();
        h.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Rendered(h, "Дорога");
        Assert.That(Screen(h).Model.Editing, Is.False);
    }

    [AvaloniaTest]
    public async Task PlaylistChooserReportsAlreadyPresentAndOpensInCallingTab()
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Музыка", [1, 2, 3]);
        await actions.PlaylistSheets.ChoosePlaylistAsync([1, 2, 3]);
        var bounds = h.BoundsInWindow(Button(h.View.Sheets, "Музыка"));
        Assert.That(bounds.Height, Is.GreaterThanOrEqualTo(48));
        DesignControlTests.Tap(h.Window, new Point(bounds.Right - 2, bounds.Bottom - 2));
        ShellHarness.PumpUntil(() => h.Snackbars.Current != null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Уже в „Музыка“"));
        h.Snackbars.Dismiss(h.Snackbars.Current);
        await actions.PlaylistSheets.ChoosePlaylistAsync(Enumerable.Range(1, 20).Select(i => (long)i).ToArray());
        h.Click(Button(h.View.Sheets, "Музыка"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current != null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Добавлено 17 в „Музыка“, 3 уже были"));
        h.Snackbars.Activate(h.Snackbars.Current);
        Rendered(h, "Музыка");
        Assert.That(Screen(h).Model.Target, Is.EqualTo(new PlaylistRef(id)));
        await actions.PlaylistSheets.ChoosePlaylistAsync([22]);
        h.Click(Button(h.View.Sheets, "Новый плейлист"));
        Find<TextBox>(h.View.Sheets, _ => true)!.Text = "Новый";
        h.Click(Button(h.View.Sheets, "Создать"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current != null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Добавлено в „Новый“"));
        Assert.That((await actions.Playlists.ItemsAsync((await actions.Playlists.FindByNameAsync("Новый"))!.Value)).Single().Track, Is.EqualTo(22));
    }

    [AvaloniaTest]
    public async Task ScrubberFollowsLettersInAStripOfItsOwn()
    {
        await using var h = Start(90, arrange: h => h.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track SET title_norm=CASE WHEN id<=30 THEN 'ария' WHEN id<=60 THEN 'музыка' ELSE 'ритм' END||id
            """)).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "90 треков · 1 ч 30 мин");
        var scrubber = Find<AlphabetScrubber>(Screen(h), _ => true)!;
        var rail = Find<UniformGrid>(scrubber, _ => true)!;
        h.View.FinishTransitions();
        h.Pump();
        var bounds = h.BoundsInWindow(rail);
        var track = Find<DesignSystem.Controls.TrackRow>(Screen(h), r => h.BoundsInWindow(r).Top < bounds.Bottom && h.BoundsInWindow(r).Bottom > bounds.Top)!;
        var menu = Button(track, string.Format(PocketMusic.Resources.Strings.More, track.Model.Title));
        var menuBounds = h.BoundsInWindow(menu);
        Assert.That(menuBounds.Right, Is.LessThanOrEqualTo(bounds.Left));
        h.Tap(menu);
        Button(h.View.Sheets, LibraryLabels.Action(LibraryAction.Next));
        h.View.Sheets.TryCloseTop();
        h.View.FinishTransitions();
        h.Pump();
        var first = new Point(bounds.Center.X, bounds.Y + bounds.Height / 6);
        h.Window.MouseDown(first, MouseButton.Left);
        h.Pump();
        var bubble = Find<Border>(scrubber, b => b.Parent is Canvas)!;
        var top = Canvas.GetTop(bubble);
        Assert.That(bounds.Width, Is.EqualTo(32));
        h.Window.MouseMove(new Point(bounds.Center.X, bounds.Bottom - 1));
        h.Pump();
        Assert.That(Canvas.GetTop(bubble), Is.GreaterThan(top));
        Assert.That(h.Haptics.Performed.Count(x => x == Haptic.Tick), Is.EqualTo(2));
        h.Window.MouseUp(bounds.Center, MouseButton.Left);
        h.Click(Button(Screen(h), "К букве…"));
        h.Click(Button(h.View.Sheets, "Р"));
        var list = Find<ListBox>(Screen(h), _ => true)!;
        Assert.That(list.GetRealizedContainers().Any(row => list.IndexFromContainer(row) == 60), Is.True);
        Assert.That(scrubber.IsVisible, Is.True);
    }

    [AvaloniaTest]
    public void EachVisibleAlphabetLabelSelectsItsOwnBucketAtLargeType()
    {
        var buckets = Enumerable.Range(0, 50).ToDictionary(i => i.ToString(), i => i);
        var selected = -1;
        var strip = new AlphabetScrubber(new ListBox(), buckets, i => selected = i, null) { Height = 400 };
        var window = DesignTestApp.Show(strip, font: new DesignControlTests.Font(1.5));
        try
        {
            var rail = Find<UniformGrid>(strip, _ => true)!;
            Assert.That(rail.Children.Count, Is.InRange(2, 24));
            foreach (var label in rail.Children.Cast<TextBlock>())
            {
                var point = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.That(selected, Is.EqualTo(buckets[label.Text!]), label.Text);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task DenseAlphabetFitsAndBubbleFollowsPointer()
    {
        const string letters = "абвгдежзийклмнопрстуфхцчшщъыьэюяabcdefghijklmnopqrstuvwxyz";
        await using var h = Start(letters.Length * 2, height: 640, arrange: h =>
            h.Library.Writer.ExecuteAsync(c => c.Execute(
                "UPDATE track SET title_norm=substr(@letters,1+(id-1)%length(@letters),1)||id",
                ("@letters", letters))).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Треки"));
        var scrubber = Button(Screen(h), "К букве…");
        var control = Find<AlphabetScrubber>(Screen(h), _ => true)!;
        var rail = Find<UniformGrid>(control, _ => true)!;
        h.Pump();
        Assert.That(rail.Children.Count, Is.InRange(2, letters.Length - 1));
        var bounds = h.BoundsInWindow(rail);
        var from = new Point(bounds.Center.X, bounds.Y + 40);
        var to = new Point(bounds.Center.X, bounds.Bottom - 40);
        h.Window.MouseDown(from, MouseButton.Left);
        h.Pump();
        var bubble = Find<Border>(control, b => b.Parent is Canvas)!;
        var previous = Canvas.GetTop(bubble);
        h.Window.MouseMove(to);
        h.Pump();
        Assert.That(Canvas.GetTop(bubble), Is.GreaterThan(previous));
        Assert.That(h.BoundsInWindow(bubble).Center.Y, Is.EqualTo(to.Y).Within(1));
        h.Window.MouseUp(to, MouseButton.Left);
        h.Click(scrubber);
        Assert.That(Button(h.View.Sheets, "Z"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task ArtistHeaderScrollsIntoASingleToolbarTitle()
    {
        await using var h = Start(100);
        h.Navigator.Open(new ArtistRef(2));
        Rendered(h, "Ваше любимое");
        var screen = Screen(h);
        var list = Find<ListBox>(screen, _ => true)!;
        var headings = screen.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Text == "Pearl Jam" && t.Classes.Contains("TextTitle1")).ToList();
        var toolbar = headings.Single(t => !t.GetVisualAncestors().Contains(list));
        Assert.That(toolbar.IsVisible, Is.False);
        Assert.That(headings.Single(t => t.Name == "ArtistHeading").IsEffectivelyVisible, Is.True);
        Assert.That(Button(screen, "Играть").Classes, Does.Contain("primary"));
        Assert.That(Button(screen, "Перемешать").Classes, Does.Contain("secondary"));
        Assert.That(Button(screen, "Играть").Bounds.Width, Is.EqualTo(Button(screen, "Перемешать").Bounds.Width).Within(1));
        Assert.That(Button(screen, "Поиск в списке").Parent, Is.SameAs(toolbar.Parent));
        list.ScrollIntoView(list.ItemCount - 1);
        h.Pump();
        Assert.That(toolbar.IsEffectivelyVisible, Is.True);
        Assert.That(toolbar.Classes.Contains("TextHeadline"), Is.True);
        list.ScrollIntoView(0);
        h.Pump();
        Assert.That(toolbar.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task HorizontalShelfScrollKeepsTheRootToolbarCompact()
    {
        await using var h = Start(height: 640, arrange: h =>
            h.Library.Writer.ExecuteAsync(c => c.Execute("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<30)
                INSERT INTO playlist(name,name_norm) SELECT 'List '||i,'list '||i FROM n
                """)).GetAwaiter().GetResult());
        Rendered(h, "Недавно добавлено");
        var list = Find<ListBox>(Screen(h), _ => true)!;
        var vertical = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        var shelf = Find<Shelf>(list, _ => true)!;
        var horizontal = Find<ScrollViewer>(shelf, _ => true)!;
        var title = Find<TextBlock>(Screen(h), t => t.Text == "Библиотека")!;
        vertical.Offset = new Vector(0, 60);
        h.Pump();
        Assert.That(title.Classes.Contains("TextHeadline"), Is.True);
        Assert.That(((Grid)title.Parent!).Bounds.Height, Is.EqualTo(48), "the row of the buttons, at the top of the list too");
        horizontal.Offset = new Vector(100, 0);
        h.Pump();
        Assert.That(horizontal.Offset.X, Is.Positive);
        Assert.That(title.Classes.Contains("TextHeadline"), Is.True);
    }

    [AvaloniaTest]
    public async Task LongHistoryUsesTimeOrderWithoutAnAlphabetRail()
    {
        await using var h = Start(arrange: h => h.Library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<60)
            INSERT INTO playlist(id,name,name_norm) SELECT i,'List '||i,'list '||i FROM n;
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,surface_id,initiated_by,route,counted,ended_at_utc,last_checkpoint_at_utc)
            SELECT 1,1,'p'||id,id,0,'playlist',cast(id AS TEXT),'user','speaker',1,id,id FROM playlist;
            """)).GetAwaiter().GetResult());
        h.Navigator.Open(new RecentlyPlayedRef());
        Rendered(h, "List 60");
        var list = Find<ListBox>(Screen(h), _ => true)!;
        Assert.That(list.ItemCount, Is.EqualTo(61));
        Assert.That(Find<AlphabetScrubber>(Screen(h), _ => true), Is.Null);
        Assert.That(Find<Button>(Screen(h), b => Label(b) == "К букве…"), Is.Null);
    }

    [AvaloniaTest]
    public async Task PlaylistReorderAndReplacePreserveAccessibleOrderAndUndo()
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Вечер", [1, 2, 3]);
        h.Navigator.Open(new PlaylistRef(id));
        Rendered(h, "Вечер");
        var row = (await actions.Catalogue.List(LibraryScreenModel.Contents(new PlaylistRef(id))).GetPageAsync(0))[0];
        await actions.ExecuteAsync(LibraryAction.Down, row, Screen(h).Model);
        Assert.That((await actions.Playlists.ItemsAsync(id)).Select(i => i.Track), Is.EqualTo(new[] { 2, 1, 3 }));
        Assert.That(h.Announcer.Messages, Does.Contain("Позиция 2 из 3"));
        await h.Playback.AddToEnd([10, 11]);
        var old = h.Playback.State.Queue.Entries;
        await actions.ExecuteAsync(LibraryAction.Replace, (await actions.ObjectAsync(new PlaylistRef(id)))!, Screen(h).Model);
        Assert.That(h.Playback.State.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new[] { 2, 1, 3 }));
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Очередь заменена"));
        h.Snackbars.Activate(h.Snackbars.Current);
        Assert.That(h.Playback.State.Queue.Entries, Is.EqualTo(old));
    }

    [AvaloniaTest]
    public async Task ScanStripCollapsesWithoutMovingScrolledTrack()
    {
        await using var h = Start(100);
        h.Library.Progress.Report(new(ScanPhase.Reading, 12, 100, true));
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "100 треков · 1 ч 40 мин");
        var strip = Find<PocketMusic.Views.ScanStatusStripView>(Screen(h), _ => true)!;
        Assert.That(strip.IsVisible, Is.True);
        var list = Find<ListBox>(Screen(h), _ => true)!;
        list.ScrollIntoView(68);
        h.Pump();
        Rendered(h, "Song 000069");
        var row = Find<TextBlock>(list, t => t.Text == "Song 000069")!;
        var y = h.BoundsInWindow(row).Y;
        h.Library.Progress.Report(new(ScanPhase.Hashing, 0, 100, true));
        // The list moved a moment ago: the strip leaves once it stands still.
        ShellHarness.RunUntil(() => !strip.IsVisible);
        h.Pump();
        Assert.That(strip.IsVisible, Is.False);
        Assert.That(h.BoundsInWindow(row).Y, Is.EqualTo(y).Within(2));
    }

    [AvaloniaTest]
    public async Task TrackDragFromTenToTwoUpdatesPlaylist()
    {
        await using var h = Start(height: 1550);
        var id = await actions.Playlists.CreateAsync("Вечер", Enumerable.Range(1, 12).Select(i => (long)i).ToArray());
        h.Navigator.Open(new PlaylistRef(id));
        h.Click(Button(Screen(h), "Изменить"));
        Button Handle(long track)
        {
            Button? result = null;
            ShellHarness.PumpUntil(() => (result = Find<Button>(Screen(h), b => AutomationProperties.GetName(b) == "Переместить"
                && b.GetVisualAncestors().OfType<Control>().Any(c => c.Tag is ListRow r && r.Id == track))) != null);
            return result!;
        }
        var from = Handle(10);
        var to = Handle(2);
        h.View.FinishTransitions(); h.Pump();
        var end = h.BoundsInWindow(to).Center;
        h.Window.MouseDown(h.BoundsInWindow(from).Center, MouseButton.Left);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(460));
        h.Window.MouseMove(end); h.Pump();
        h.Window.MouseUp(end, MouseButton.Left); h.Pump();
        ShellHarness.PumpUntil(() => actions.Playlists.ItemsAsync(id).GetAwaiter().GetResult()[1].Track == 10);
        Assert.That((await actions.Playlists.ItemsAsync(id))[1].Track, Is.EqualTo(10));
        Assert.That(h.Haptics.Performed, Does.Contain(Haptic.LongPress));
        Assert.That(h.Announcer.Messages, Does.Contain("Позиция 2 из 12"));
    }

    [AvaloniaTest]
    public async Task PinCaptureLossCancelsMoveAndCompletedDragCommitsOnce()
    {
        await using var h = Start(height: 1300, arrange: h =>
        {
            for (int i = 1; i <= 7; i++)
            {
                var id = Task.Run(() => actions.Playlists.CreateAsync($"Плейлист {i}")).GetAwaiter().GetResult();
                actions.Pins.PinAsync(new("playlist", id)).GetAwaiter().GetResult();
            }
        });
        var seventh = Button(Screen(h), "Плейлист „Плейлист 7“, по нажатию: открыть");
        var first = Button(Screen(h), "Плейлист „Плейлист 1“, по нажатию: открыть");
        IPointer? pointer = null;
        seventh.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        h.View.FinishTransitions(); h.Pump();
        var start = h.BoundsInWindow(seventh).Center;
        var end = h.BoundsInWindow(first).Center;
        void Drag()
        {
            h.Window.MouseDown(start, MouseButton.Left);
            ShellHarness.Wait(TimeSpan.FromMilliseconds(470));
            h.Window.MouseMove(end); h.Pump();
        }
        Drag(); pointer!.Capture(null); h.Window.MouseUp(end, MouseButton.Left); h.Pump();
        Assert.That((await actions.Pins.ReadAsync())[0].Target.Id, Is.EqualTo(1));
        Drag(); h.Window.MouseUp(end, MouseButton.Left); h.Pump();
        ShellHarness.PumpUntil(() => actions.Pins.ReadAsync().GetAwaiter().GetResult()[0].Target.Id == 7);
        Assert.That((await actions.Pins.ReadAsync())[0].Target.Id, Is.EqualTo(7));
        Assert.That(h.Haptics.Performed, Does.Contain(Haptic.Tick));
        Assert.That(h.Announcer.Messages, Does.Contain("Позиция 1 из 7"));
    }

    [AvaloniaTest]
    public async Task MissingFileOffersRemovalAndUndoAndFoldersPlayDescendants()
    {
        await using var h = Start();
        h.Click(Button(Screen(h), "Папки"));
        Rendered(h, "Artist");
        h.Click(Button(Screen(h), "Artist, 24 трека"));
        Rendered(h, "Album 1");
        Assert.That(Find<TextBlock>(Screen(h), t => t.Text == "Треков пока нет"), Is.Null);
        h.Click(Button(Screen(h), "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.Calls.Contains("PlayContext(folder)"));
        Assert.That(h.Playback.State.Queue.Entries.Length, Is.EqualTo(24));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=1"));
        h.Navigator.Open(new AlbumRef(1));
        var row = (await actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: 1)).GetPageAsync(0)).Single();
        Assert.That(row.Status, Is.EqualTo("missing"));
        await actions.ExecuteAsync(LibraryAction.Find, row, Screen(h).Model);
        Assert.That(h.Snackbars.Current!.ActionLabel, Is.EqualTo("Убрать"));
        h.Snackbars.Activate(h.Snackbars.Current);
        ShellHarness.PumpUntil(() => h.Snackbars.Current?.Operation != null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Убрано из библиотеки"));
        h.Snackbars.Activate(h.Snackbars.Current);
        ShellHarness.PumpUntil(() => h.Library.Read(c => c.Scalar<string>("SELECT state FROM track WHERE id=1")) == "active");
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT state FROM track WHERE id=1")), Is.EqualTo("active"));
    }

    [AvaloniaTest]
    public async Task ASongOfAnotherMusicFolder_SaysSoOnAComputer()
    {
        await using var h = Start();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=1"));
        var row = (await actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: 1)).GetPageAsync(0)).Single();
        var before = HostFeatures.Current;
        try
        {
            HostFeatures.Current = new(IsPhone: false);
            Assert.That(actions.MissingReason(row), Is.EqualTo("Файл не найден"), "it lay in the folder in use");

            h.Library.Storage.ChosenFolder = Path.Combine(h.Library.Root, "Other");
            Assert.That(actions.MissingReason(row), Is.EqualTo("В другой папке с музыкой"));

            HostFeatures.Current = new();
            Assert.That(actions.MissingReason(row), Is.EqualTo("Файл не найден"), "a phone has one folder");
        }
        finally
        {
            HostFeatures.Current = before;
        }
    }

    [AvaloniaTest]
    public async Task JournalHeartsPopulateFavoritesAndAlbumMetadataReflectsFiles()
    {
        await using var h = Start(journal: true);
        h.Navigator.Open(new FavoritesRef());
        Rendered(h, "Пока пусто");
        await actions.Favorites.ToggleAsync(3, "library");
        await actions.Favorites.ToggleAsync(4, "library");
        Refreshed(h, "2 трека · 2 мин");
        Assert.That(Find<PocketMusic.DesignSystem.Controls.TrackRow>(Screen(h), _ => true)!.Model.Title, Is.EqualTo("Song 000004"));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET codec='mp3',bitrate=320"));
        h.Navigator.Open(new AlbumRef(1));
        Rendered(h, "Альбом · 2001 · 8 треков · 8 мин · MP3 320");
        var cover = Find<Artwork>(Screen(h), art => art.Width == 220);
        h.Click(Button(Screen(h), PocketMusic.Resources.Strings.FavoriteAddAction));
        ShellHarness.RunUntil(() => Find<Button>(Screen(h), b => Label(b) == Resources.Strings.FavoriteRemoveAction) != null);
        Assert.That(actions.Favorites.IsReleaseFavorite(1), Is.True);
        Assert.That(Find<Artwork>(Screen(h), art => art.Width == 220), Is.SameAs(cover));
        h.Navigator.Open(new FavoritesRef());
        h.Click(Button(Screen(h), "Альбомы"));
        Rendered(h, "1 альбом");
        Assert.That(Find<AlbumCard>(Screen(h), _ => true), Is.Not.Null);
        h.Click(Button(Screen(h), "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.State.Queue.Entries.Length == 8);
        Assert.That(h.Playback.State.Queue.Entries.Select(e => e.TrackId), Is.EquivalentTo(new[] { 1, 4, 7, 10, 13, 16, 19, 22 }));
    }

    [AvaloniaTest]
    public async Task AnAlbumKeepsTheHeartBesidePlaybackAndNamesTheSavedTrack()
    {
        await using var h = Start();
        resume.Items = [new(ResumeObjectType.Album, 1, "Album 1", null, null, 4, 1500, false, 1)];
        h.Navigator.Open(new AlbumRef(1));
        var page = Screen(h);
        var heart = Button(page, Resources.Strings.FavoriteAddAction);
        var play = Button(page, Resources.Strings.LibActionPlay);
        var shuffle = Button(page, Resources.Strings.LibActionShuffle);
        h.View.FinishTransitions();
        h.Pump();
        Assert.That(h.BoundsInWindow(heart).Center.Y, Is.EqualTo(h.BoundsInWindow(play).Center.Y).Within(1));
        Assert.That(h.BoundsInWindow(heart).Left, Is.GreaterThanOrEqualTo(h.BoundsInWindow(shuffle).Right));
        var next = Button(page, "Продолжить: Song 000004");
        Assert.That(h.BoundsInWindow(next).Top, Is.GreaterThanOrEqualTo(h.BoundsInWindow(play).Bottom));
        h.Click(next);
        Assert.That(resume.Resumed, Is.EqualTo(new[] { new ContinueObjectRef(ResumeObjectType.Album, 1) }));
        Assert.That(resume.FeedReads, Is.Zero, "the page does not wait for the whole shelf");

        resume.Fails = true;
        h.Click(Button(page, "Продолжить: Song 000004"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current?.Text, Is.EqualTo(Resources.Strings.LibActionFailed));
    }

    [AvaloniaTest]
    public async Task AListWithNothingLeftToPlayOffersNoContinue()
    {
        await using var h = Start(recommendations: true);
        const string label = "Продолжить: Song 000001";
        var id = await actions.Playlists.CreateAsync("Night", [1]);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist(id,name,name_norm,kind,source,created_at,modified_at) VALUES(50,'Микс 1','микс 1','generated',@mix,1,7);
            INSERT INTO playlist_item(playlist_id,pos,track_id) VALUES(50,0,1),(50,1,2);
            """, ("@mix", Core.Recommendations.RecommendationSurfaces.Mix)));
        resume.Items = [new(ResumeObjectType.Playlist, id, "Night", null, null, 1, 1500, false, 1), new(ResumeObjectType.Playlist, 50, "Микс 1", null, null, 1, 1500, false, 1)];

        bool Offers(long playlist)
        {
            h.Navigator.Open(new PlaylistRef(playlist));
            h.View.FinishTransitions();
            Button(Screen(h), "Играть");
            var offers = Find<Button>(Screen(h), b => Label(b) == label) is not null;
            h.Shell.SelectedTab.Stack.PopToRoot();
            h.View.FinishTransitions();
            return offers;
        }

        Assert.That((Offers(id), Offers(50)), Is.EqualTo((true, true)));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM playlist_item WHERE playlist_id = @id", ("@id", id)));
        await h.Recommendations!.Reactions.ReactAsync(1, Core.Recommendations.Control.TasteReaction.LessLike, "mix");
        Assert.That(Offers(50), Is.True, "another track is left to begin with");
        await h.Recommendations.Reactions.ReactAsync(2, Core.Recommendations.Control.TasteReaction.LessLike, "mix");
        Assert.That((Offers(id), Offers(50)), Is.EqualTo((false, false)));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnAlbumIsAsOldAsItsPress(bool pressedFirst)
    {
        await using var h = Start();
        var station = new Core.InternetRadio.RadioStation(Core.InternetRadio.RadioSource.RadioBrowser, "uuid", "Station", "http://s.example/live");
        if (!pressedFirst)
            await h.Playback.StartRadio(station);

        // Its tracks are being read, and the answer needs this thread.
        var play = actions.PlayAsync(new(Section.Tracks, new(ListSort.Name), Album: 1), "Album 1");
        if (pressedFirst)
            await h.Playback.StartRadio(station);
        await play;

        Assert.That(h.Playback.State.Radio is not null, Is.EqualTo(pressedFirst));
    }

    [AvaloniaTest]
    public async Task ATileOfHomeThatCannotGoOnSaysSo()
    {
        await using var h = Start();
        var gone = FakeHomeSource.Item(2, "Очередь") with { ObjectType = ResumeObjectType.Queue };
        h.HomeSource.Snapshot = new PocketMusic.Home.HomeSnapshot(10, [gone], [], 0);
        h.HomeSource.Missing.Add(gone.Target);
        await h.Home.RefreshAsync();
        h.Shell.SelectTab(TabId.Home);
        h.View.FinishTransitions();
        h.Pump();

        h.Click("ContinueTile2");
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);

        Assert.That(h.Snackbars.Current?.Text, Is.EqualTo(Resources.Strings.LibActionFailed));
    }

    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(20)]
    public async Task PlaylistToolsFollowTheHeaderOnlyForLongLists(int count)
    {
        await using var h = Start(height: 1100);
        var id = await actions.Playlists.CreateAsync("Night", Enumerable.Range(1, count).Select(i => (long)i).ToArray());
        h.Navigator.Open(new PlaylistRef(id));
        Rendered(h, "Song 000001");
        var page = Screen(h);
        var filter = Find<Button>(page, b => Label(b) == "Фильтры");
        Assert.That(filter is not null, Is.EqualTo(count > 5));
        var title = Find<TextBlock>(page, t => t.Name == "PlaylistHeading")!;
        var picture = Find<Artwork>(page, _ => true)!;
        Assert.That(h.BoundsInWindow(title).Top - h.BoundsInWindow(picture).Bottom, Is.EqualTo(16).Within(1));
        if (filter != null)
        {
            Assert.That(h.BoundsInWindow(filter).Top, Is.GreaterThanOrEqualTo(h.BoundsInWindow(Button(page, "Играть")).Bottom));
            Assert.That(h.BoundsInWindow(filter).Bottom, Is.LessThanOrEqualTo(h.BoundsInWindow(Find<DesignSystem.Controls.TrackRow>(page, _ => true)!).Top));
        }
        else Assert.That(Shown(h, "1 трек · 1 мин"), Is.False);
    }

    [AvaloniaTest]
    public async Task OpeningAnAlreadyLikedAlbumShowsTheFilledAccentHeart()
    {
        await using var h = Start(journal: true);
        await actions.Favorites.ToggleReleaseAsync(1, "library");
        h.Navigator.Open(new AlbumRef(1));
        var heart = (PmIcon)Button(Screen(h), PocketMusic.Resources.Strings.FavoriteRemoveAction).Content!;
        Assert.That((heart.Text, heart.IsFilled), Is.EqualTo((Icons.Favorite, true)));
        Assert.That(heart.Foreground, Is.EqualTo(heart.FindResource(heart.ActualThemeVariant, "Accent")));
    }

    [AvaloniaTest]
    public async Task FavoritesSelectionLivesInThePageMenuAndStartsSelectionMode()
    {
        await using var h = Start(journal: true);
        await actions.Favorites.ToggleAsync(3, "library");
        h.Navigator.Open(new FavoritesRef());
        var screen = Screen(h);
        Rendered(h, "1 трек · 1 мин");
        Assert.That(Find<Button>(screen, button => Label(button) == "Выбрать"), Is.Null);
        h.Click(Button(screen, "Ещё"));
        h.Click(Button(h.View.Sheets, "Выбрать"));
        Assert.That(screen.Model.Selecting, Is.True);
    }

    [AvaloniaTest]
    public async Task ArtistTypeChipsFilterEditionsAndHiddenArtistsLeaveCollection()
    {
        await using var h = Start(24, height: 1500, arrange: h => h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO release_group(id,mbid,title,primary_type) VALUES(2,'ep-2','Album 3','EP');
            UPDATE release SET release_group_id=2 WHERE id=3;
            """)).GetAwaiter().GetResult());
        h.Navigator.Open(new ArtistRef(2));
        Rendered(h, "3 альбома · 12 треков в библиотеке");
        var albums = (Chip)Button(Screen(h), "Альбомы 1");
        Assert.That(albums.Selected, Is.True);
        h.Click(Button(Screen(h), "EP 1"));
        ShellHarness.PumpUntil(() => Screen(h).Model.ArtistType == "ep");
        Rendered(h, "Все треки");
        var ids = await actions.Catalogue.List(LibraryScreenModel.Contents(new ArtistRef(2))).IdsAsync();
        Assert.That(ids, Does.Contain(5));
        await h.Library.Commands.HideTracksAsync(ids);
        Refreshed(h, "У исполнителя не осталось треков в библиотеке");
        h.Tap(Button(Screen(h), "К библиотеке"));
        Assert.That(h.Shell.SelectedTab.Stack.CanPop, Is.False);
    }

    [AvaloniaTest]
    public async Task DrawingAcrossCheckboxesSelectsRangeAndDisablesRowSwipe()
    {
        await using var h = Start(height: 1300);
        h.Click(Button(Screen(h), "Треки"));
        h.Click(Button(Screen(h), "Выбрать"));
        Rendered(h, "Выбрано 0");
        Point Check(int index)
        {
            CheckBox? box = null;
            ShellHarness.PumpUntil(() => (box = Find<CheckBox>(Screen(h), b => b.Tag is ListRow row && row.Title == $"Song {index:D6}")) != null);
            h.Pump();
            var bounds = h.BoundsInWindow(box!);
            return new(bounds.Left + 16, bounds.Center.Y);
        }
        var start = Check(3);
        var end = Check(8);
        h.View.FinishTransitions();
        h.Window.MouseDown(start, MouseButton.Left);
        h.Pump();
        h.Window.MouseMove(end);
        h.Pump();
        h.Window.MouseUp(end, MouseButton.Left);
        h.Pump();
        Rendered(h, "Выбрано 6");
        Assert.That(h.Playback.Calls, Is.Empty);
        h.Shell.HandleBack();
        Assert.That(Screen(h).Model.Selecting, Is.False);
        Assert.That(Screen(h).Model.Selection.Count(24), Is.Zero);
    }

    [AvaloniaTest]
    public async Task PlaylistUsesFirstFourDifferentCoversAndRelativeModificationDate()
    {
        await using var h = Start(24, height: 1300);
        var id = await actions.Playlists.CreateAsync("Вечер", [1, 2, 3, 4, 5]);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at) VALUES(4,'Four','four',1,1);
            UPDATE track SET release_id=4 WHERE id=5;
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime)
            SELECT id,'art-'||id,'embedded','song','image/jpeg' FROM release;
            UPDATE release SET artwork_id=id;
            UPDATE playlist SET modified_at=@yesterday WHERE id=@id;
            """, ("@yesterday", actions.Time.GetUtcNow().AddDays(-1).ToUnixTimeMilliseconds()), ("@id", id)));
        h.Navigator.Open(new PlaylistRef(id));
        Rendered(h, "Плейлист · 5 треков · 5 мин · изменён вчера");
        Assert.That(await actions.Catalogue.CoversAsync(id, Section.Playlists), Is.EqualTo(new[] { "art-1", "art-2", "art-3", "art-4" }));
        var grid = Find<UniformGrid>(Screen(h), g => g.Columns == 2 && g.Rows == 2);
        Assert.That(grid!.Children, Has.Count.EqualTo(4));

        var colors = new[] { SkiaSharp.SKColors.Red, SkiaSharp.SKColors.Green, SkiaSharp.SKColors.Blue, SkiaSharp.SKColors.White };
        var paths = new List<string>();
        foreach (var color in colors)
        {
            using var tile = new SkiaSharp.SKBitmap(48, 24);
            tile.Erase(color);
            using var data = tile.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            var path = Path.Combine(h.Library.Root, Guid.NewGuid() + ".png");
            File.WriteAllBytes(path, data.ToArray());
            paths.Add(path);
        }
        using var rendered = SkiaSharp.SKBitmap.Decode(LibraryMosaicCache.Compose(paths));
        for (var index = 0; index < 4; index++)
        {
            var pixel = rendered.GetPixel(index % 2 * 160 + 80, index / 2 * 160 + 80);
            Assert.That((int)pixel.Red, Is.EqualTo((int)colors[index].Red).Within(3));
            Assert.That((int)pixel.Green, Is.EqualTo((int)colors[index].Green).Within(3));
            Assert.That((int)pixel.Blue, Is.EqualTo((int)colors[index].Blue).Within(3));
        }
    }

    [AvaloniaTest]
    public async Task OverviewShowsFiftyEditionsAndAllIncludesOlderAlbums()
    {
        await using var h = Start(64, arrange: h => h.Library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 4 UNION ALL SELECT i+1 FROM n WHERE i<64)
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at)
            SELECT i,'Album '||i,'album '||i,1,i FROM n;
            UPDATE track SET release_id=id;
            UPDATE file SET publish_state='missing' WHERE id=64;
            """)).GetAwaiter().GetResult());
        Rendered(h, "Недавно добавлено");
        var shelf = Find<Shelf>(Screen(h), _ => true)!;
        var preview = shelf.GetVisualDescendants().OfType<AlbumCard>()
            .Select(card => ControlAutomationPeer.CreatePeerForElement(card).GetName()).ToList();
        Assert.That(preview, Has.Count.EqualTo(50));
        Assert.That(preview, Does.Contain("Album 64"), "A missing file keeps its album in the preview.");
        Assert.That(preview, Does.Not.Contain("Album 1"));
        h.Click(Button(shelf, "Все"));
        Rendered(h, "64 альбома");
        Assert.That(Screen(h).Model.Target, Is.TypeOf<RecentlyAddedRef>());
    }

    [AvaloniaTest]
    public async Task RecentlyPlayedCardsNameTheArtistAndEndAfterTheirTexts()
    {
        await using var h = Start(journal: true, height: 1500, arrange: shell => shell.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,surface_id,initiated_by,route,counted,ended_at_utc,last_checkpoint_at_utc)
            VALUES(1,1,'a',1,0,'album','1','user','speaker',1,2,2),(2,2,'b',3,0,'album','2','user','speaker',1,4,4)
            """)).GetAwaiter().GetResult());
        Rendered(h, "Недавно игравшее");
        var shelf = Find<Shelf>(Screen(h), s => VisibleTexts(s).Contains("Недавно игравшее"))!;
        var cards = shelf.GetVisualDescendants().OfType<AlbumCard>().ToList();
        Assert.That(cards, Has.Count.EqualTo(2));
        foreach (var card in cards)
        {
            var texts = card.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible && text.Text is { Length: > 0 }).ToList();
            Assert.That(texts, Has.Count.EqualTo(2), "the title and the artist");
            Assert.That(h.BoundsInWindow(card).Bottom - texts.Max(text => h.BoundsInWindow(text).Bottom), Is.InRange(0, 12));
        }
    }

    [AvaloniaTest]
    public async Task APlaylistAmongTheRecentlyPlayedAlbumsIsACardOfTheSameSize()
    {
        await using var h = Start(journal: true, height: 1500, arrange: shell =>
        {
            var playlist = Task.Run(() => actions.Playlists.CreateAsync("Вечер", [2])).GetAwaiter().GetResult();
            shell.Library.Writer.ExecuteAsync(c => c.Execute("""
                INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,surface_id,initiated_by,route,counted,ended_at_utc,last_checkpoint_at_utc)
                VALUES(1,1,'a',1,0,'album','1','user','speaker',1,2,2),(2,2,'b',3,0,'playlist',@playlist,'user','speaker',1,4,4)
                """, ("@playlist", playlist.ToString()))).GetAwaiter().GetResult();
        });
        Rendered(h, "Недавно игравшее");
        var shelf = Find<Shelf>(Screen(h), s => VisibleTexts(s).Contains("Недавно игравшее"))!;
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        var cards = shelf.GetVisualDescendants().OfType<AlbumCard>().ToList();
        Assert.That(cards, Has.Count.EqualTo(2));
        Assert.That(cards.Select(card => card.Bounds.Width).Distinct().Count(), Is.EqualTo(1));
        var pictures = cards.Select(card => card.GetVisualDescendants().OfType<Artwork>().First().Bounds.Size).ToList();
        Assert.That(pictures[0], Is.EqualTo(pictures[1]).And.EqualTo(new Size(144, 144)));
        h.Click(cards.Single(card => VisibleTexts(card).Contains("Вечер")));
        ShellHarness.RunUntil(() => Screen(h).Model.Target is PlaylistRef);
    }

    [AvaloniaTest]
    public async Task OverviewKeepsShelfOrderAndAllDoesNotChangeAlbumSort()
    {
        await using var h = Start(journal: true, height: 1800);
        // The first overview is read before the changes: it cannot mix with them.
        Rendered(h, "Недавно добавлено");
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        await actions.States.SaveAsync("library.albums", new(ListSort.Name));
        await actions.Playlists.CreateAsync("Вечер", [2]);
        await actions.Favorites.ToggleAsync(2, "library");
        await actions.Pins.PinAsync(new("release", 1));
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,surface_id,initiated_by,route,counted,ended_at_utc,last_checkpoint_at_utc)
            VALUES(2,2,'a',1,0,'album','1','user','speaker',1,2,2)
            """));
        var list = Find<ListBox>(Screen(h), _ => true)!;
        List<ListSlot> Blocks() => list.Items.Cast<ListSlot>().ToList();
        // Every change is in: the pin, the history, the heart and the playlist.
        ShellHarness.RunUntil(() => Blocks().Any(b => b.Content is UniformGrid { Children.Count: > 0 }) && Shown(h, "Недавно игравшее")
            && Blocks().Any(b => b.Content is Control c && Find<Button>(c, x => AutomationProperties.GetName(x)?.StartsWith("Любимое") == true) != null)
            && Shown(h, "Вечер"));
        var blocks = Blocks();
        Assert.That(blocks[0].Content, Is.TypeOf<UniformGrid>());
        Assert.That(blocks[1].Content, Is.TypeOf<Shelf>());
        Assert.That(blocks[2].Content, Is.TypeOf<Shelf>());
        Assert.That(VisibleTexts(blocks[3].Content!), Does.Contain("Плейлисты"));
        Assert.That(Find<Button>(blocks[3].Content!, b => Label(b) == "Создать"), Is.Not.Null);
        Assert.That(VisibleTexts(blocks[4].Content!), Does.Contain("Любимое"));
        Assert.That(blocks[5].Spec!.Section, Is.EqualTo(Section.Playlists));
        h.Click(Button(blocks[1].Content!, "Все"));
        Rendered(h, "3 альбома");
        Assert.That(Screen(h).Model.Target, Is.InstanceOf<RecentlyAddedRef>());
        Assert.That((await actions.States.ReadAsync("library.albums", SortCatalog.Default(Section.Albums))).Sort, Is.EqualTo(ListSort.Name));
    }

    // «Текст» of the track menu

    private static List<string?> VisibleTexts(Control root) => root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();

    private PocketMusic.Player.LyricsView OpenLyricsFromTheMenu(ShellHarness h, long track)
    {
        actions.Show(track, PocketMusic.Player.TrackMenuContext.Search);
        h.Click(Button(h.View.Sheets, "Текст"));
        h.View.FinishTransitions();
        PocketMusic.Player.LyricsView? view = null;
        ShellHarness.PumpUntil(() => (view = h.View.GetVisualDescendants().OfType<PocketMusic.Player.LyricsView>().FirstOrDefault()) != null);
        h.Pump();
        return view!;
    }

    [AvaloniaTest]
    public async Task TheLyricsOfATrackMenu_TakeTheWholeScreen_DarkWithVisibleControls_AndBackGivesTheTabBarBack()
    {
        await using var h = Start(player: true);
        var view = OpenLyricsFromTheMenu(h, 1);

        Assert.Multiple(() =>
        {
            Assert.That(h.View.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "TabBar").IsVisible, Is.False, "the screen is whole");
            Assert.That(h.View.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "MiniSlot").IsVisible, Is.False);
            Assert.That(view.ActualThemeVariant, Is.EqualTo(Avalonia.Styling.ThemeVariant.Dark), "a dark page in a light app");
            foreach (var name in new[] { "LyricsClose", "LyricsMenuButton" })
            {
                var button = view.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == name);
                if (button is null) continue;
                Assert.That(PocketMusic.Tests.Shell.LyricsScreenTests.Contrast(button.Foreground, PocketMusic.Player.LyricsView.PageBrush),
                    Is.GreaterThanOrEqualTo(4.5), name + " was #111318 on #0B0C0F");
            }
        });

        h.Click(view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "LyricsClose"));
        h.View.FinishTransitions();
        h.Pump();
        Assert.That(h.View.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "TabBar").IsVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task TrackMenu_OffersTextForATrackWithoutLyrics_AndItsScreenFindsThemByTheButtonOnly()
    {
        await using var h = Start(player: true);

        var view = OpenLyricsFromTheMenu(h, 1);

        var model = (PocketMusic.Player.LyricsViewModel)view.DataContext!;
        // The harness names its tracks «Трек N»; what plays is nothing, so the title can only be the chosen track's.
        var title = (await h.TrackInfo.GetTracksAsync([1]))[1].Title;
        Assert.Multiple(() =>
        {
            Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new TrackLyricsRef(1)));
            Assert.That(model.State, Is.EqualTo(PocketMusic.Player.LyricsScreenState.Empty));
            Assert.That(VisibleTexts(view), Does.Contain("Текста нет"));
            Assert.That(Find<TextBlock>(view, t => t.Name == "LyricsTitle")!.Text, Is.EqualTo(title), "the title of the chosen track, not of what plays");
            Assert.That(h.Finder.Asked, Is.Empty, "opening the screen asks nothing");
        });

        h.Finder.Result = PocketMusic.Core.Metadata.Lrclib.LyricsFindResult.Found;
        h.Finder.Found = new PocketMusic.Core.Lyrics.LyricsText(null, "[00:05.00]Первая\n[02:05.00]Вторая");
        Find<Button>(view, b => b.Name == "LyricsEmptyAction")!.Command!.Execute(null);
        ShellHarness.PumpUntil(() => model.State == PocketMusic.Player.LyricsScreenState.Text);
        h.Pump();

        Assert.That(h.Finder.Asked, Is.EqualTo(new long[] { 1 }));
        Assert.That(view.Lines.OfType<Button>().Select(b => AutomationProperties.GetName(b)), Is.EqualTo(new[] { "Первая", "Вторая" }));
    }

    [AvaloniaTest]
    public async Task LyricsOfATrackThatDoesNotPlay_AreNotFollowed_AndATouchOnALineStartsItThereInItsList()
    {
        await using var h = Start(player: true);
        h.Facts.Lyrics[1] = new PocketMusic.Core.Lyrics.LyricsText(null, "[00:05.00]Первая\n[02:05.00]Вторая");

        var view = OpenLyricsFromTheMenu(h, 1);
        var model = (PocketMusic.Player.LyricsViewModel)view.DataContext!;
        var lines = view.Lines.OfType<Button>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(model.IsCurrentTrack, Is.False);
            Assert.That(model.CurrentIndex, Is.EqualTo(-1), "no line is highlighted");
            Assert.That(lines.Select(l => ((TextBlock)l.Content!).Classes.Contains("TextTitle2")), Is.All.False);
            Assert.That(lines.Select(l => ActionMarker.LabelOf(AutomationProperties.GetAutomationId(l))), Is.All.EqualTo("Играть с этой строки"));
        });

        h.Click(lines[1]);
        ShellHarness.PumpUntil(() => h.Playback.Calls.Any(c => c.StartsWith("PlayContext")));

        Assert.Multiple(() =>
        {
            Assert.That(h.Playback.Calls.Count(c => c.StartsWith("PlayContext")), Is.EqualTo(1), "the track starts in the list its menu was opened from");
            Assert.That(h.Playback.LastContext?.StartPositionMs, Is.EqualTo(125000), "from the time mark of the line, given with the queue");
            Assert.That(h.Playback.Calls.Any(c => c.StartsWith("SeekTo")), Is.False, "a seek after the queue is lost when the previous queue had ended");
        });
    }

    [AvaloniaTest]
    public async Task BackOnTheLyricsOfATrack_EndsTheSelectionFirst_ThenLeavesTheScreen()
    {
        await using var h = Start(player: true);
        h.Facts.Lyrics[1] = new PocketMusic.Core.Lyrics.LyricsText("Раз\nДва\nТри", null);
        var view = OpenLyricsFromTheMenu(h, 1);
        var model = (PocketMusic.Player.LyricsViewModel)view.DataContext!;

        h.Click(Find<Button>(view, b => b.Name == "LyricsMenuButton")!);
        h.Click(Button(h.View.Sheets, "Выбрать строки"));
        h.Click(view.Lines.OfType<Button>().First());
        h.Click(view.Lines.OfType<Button>().ElementAt(1));
        Assert.That(model.SelectedCount, Is.EqualTo(2));

        h.Click(Find<Button>(view, b => b.Name == "LyricsShare")!);
        Assert.That(h.Share.Shared, Has.Count.EqualTo(1));
        Assert.That(h.Share.Shared[0], Does.StartWith("Раз\nДва\n\n"), "the lines, then the artist and the title");
        Assert.That(model.IsSelecting, Is.False);

        model.BeginSelection();
        h.Pump();
        Assert.That(h.View.HandleBack(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(model.IsSelecting, Is.False, "«назад» ends the selection");
            Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new TrackLyricsRef(1)), "the screen stays");
        });

        Assert.That(h.View.HandleBack(), Is.True);
        h.View.FinishTransitions();
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.Not.InstanceOf<TrackLyricsRef>());
    }
}
