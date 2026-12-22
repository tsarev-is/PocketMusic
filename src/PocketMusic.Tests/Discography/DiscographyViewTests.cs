using Avalonia.Styling;
using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources;
using PocketMusic.ViewModels;
using static PocketMusic.Tests.Discography.DiscographyDownloadsTests;
using static PocketMusic.Tests.Discography.EditionAndCandidateTests;

namespace PocketMusic.Tests.Discography;

public sealed class DiscographyViewTests
{
    private sealed class Screen : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceProvider? _original = App.Services;

        internal Screen(DiscographyRig rig, SoundCloudRig? soundCloud = null, ISourceLinkLauncher? links = null, double fontScale = 1, ThemeVariant? theme = null)
        {
            DownloadsViewModel? downloadModel = null;
            Shell = ShellHarness.Create(fontScale: fontScale, theme: theme, configureRoots: (h, roots) =>
            {
                downloadModel = new DownloadsViewModel(rig.Work.Coordinator, h.Navigator, h.Settings, rig.Work.Library.Storage,
                    announcer: h.Announcer, time: rig.Work.Library.Time, wishlist: new WishlistSink(rig.Wishlist, rig.Work.Library.Time),
                    wishlistStore: rig.Wishlist, wishlistDownloads: rig.WishlistDownloads);
                h.AddDownloads(downloadModel);
            });
            DownloadModel = downloadModel!;
            Playback = new TestSearchHost(Shell);
            var services = rig.Services().AddSingleton(Shell.Shell).AddSingleton(Shell.Snackbars)
                .AddSingleton<INavigator>(Shell.Navigator).AddSingleton(DownloadModel).AddSingleton<ISearchHost>(Playback)
                .AddSingleton<Core.Playback.IPlaybackService>(Shell.Playback).AddSingleton<Core.Platform.INetworkStatus>(rig.Work.Network)
                .AddSingleton<AlbumTotals>();
            if (links is not null)
                services.AddSingleton(links);
            if (soundCloud is not null)
            {
                services.AddSingleton(_ => new PreviewController(Shell.Playback, Shell.Playback,
                    new SoundCloudStreamResolver(soundCloud.Client, soundCloud.Services), NullLogger<PreviewController>.Instance,
                    services: soundCloud.Services));
                services.AddSingleton(sp => new NetworkSearchActions(rig.Work.Coordinator, sp.GetRequiredService<PreviewController>(),
                    rig.Wishlist, OnlineRig.Create(rig.Work.Library, [soundCloud.NewSearch()]), Shell.Snackbars, sp));
            }
            _provider = services.BuildServiceProvider();
            App.Services = _provider;
            Pages = _provider.GetRequiredService<DiscographyPages>();
            NetworkPages.Register(Shell.Navigator.Pages, _provider);
        }

        internal ShellHarness Shell { get; }
        internal DiscographyPages Pages { get; }
        internal TestSearchHost Playback { get; }
        internal AlbumTotals Totals => _provider.GetRequiredService<AlbumTotals>();
        internal DownloadsViewModel DownloadModel { get; }

        internal BottomSheet? Sheet => Shell.View.GetVisualDescendants().OfType<BottomSheet>()
            .LastOrDefault(s => s.IsEffectivelyVisible && s.IsEffectivelyEnabled);

        internal List<T> Controls<T>() where T : Control => Shell.View.GetVisualDescendants().OfType<T>()
            .Where(c => c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList();

        internal bool HasText(string fragment) => Controls<TextBlock>().Any(t => t.Text?.Contains(fragment, StringComparison.Ordinal) == true);
        internal bool HasButton(string text) => Controls<Button>().Any(b => ButtonText(b) == text);
        internal void Click(string text) => Shell.Click(Controls<Button>().Single(b => ButtonText(b) == text));

        private static string? ButtonText(Button button) => button is Chip
            ? button.GetVisualDescendants().OfType<TextBlock>().Single(label => label is not PmIcon).Text
            : button.Content as string;

        internal void WaitFor(Func<bool> condition)
        {
            ShellHarness.PumpUntil(() =>
            {
                Shell.Pump();
                return condition();
            });
            Assert.That(condition(), Is.True);
        }

        public async ValueTask DisposeAsync()
        {
            App.Services = _original;
            await Shell.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private static void CatalogFixture(DiscographyRig rig, IReadOnlyList<DiscographyEdition> editions)
    {
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"), JsonSerializer.Serialize(new
        {
            release_group_count = editions.Count,
            release_groups = editions.Select(e => new { id = e.GroupId, title = e.Title,
                primary_type = e.PrimaryType ?? (e.Types == ReleaseTypes.Ep ? "EP" : e.Types == ReleaseTypes.Single ? "Single" : "Album"),
                first_release_date = e.Date }),
        }).Replace('_', '-'));
        foreach (var e in editions)
        {
            var response = JsonSerializer.Serialize(new
            {
                releases = new[] { new { id = e.Id, title = e.Title, date = e.Date, status = "Official", media = new[] { new
                {
                    tracks = e.Tracks.Select(t => new { position = t.Number, title = t.Title, length = t.DurationMs, recording = new { id = t.RecordingMbid } }),
                } } } },
            });
            rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release" && u.Query.Contains("release-group=" + e.GroupId + "&", StringComparison.Ordinal), response);
        }
    }

    [AvaloniaTest]
    public async Task ArtistChipsAndSortShowOnlySelectedTypesNewestFirstWithUndatedLast()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var dated = Edition(1, "dated", "Zulu", "dated") with { Date = "2001" };
        var older = Edition(1, "older", "Beta", "older") with { Date = "1999" };
        var undated = Edition(1, "undated", "Alpha", "undated") with { Date = "" };
        var single = Edition(1, "single", "A Single", "single") with { Types = ReleaseTypes.Single };
        CatalogFixture(rig, [undated, dated, older, single]);
        var artist = new DiscographyArtist("Radiohead", NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => CardOrder().Count == 3);
        Assert.That(CardOrder(), Is.EqualTo(new[] { "dated", "older", "undated" }));
        view.Shell.Click("DiscographySort");
        view.WaitFor(() => view.Sheet is not null);
        view.Click("Сначала старые");
        view.WaitFor(() => CardOrder().FirstOrDefault() == "older");
        Assert.That(CardOrder(), Is.EqualTo(new[] { "older", "dated", "undated" }));
        view.WaitFor(() => view.Sheet is null);
        Assert.That((await rig.Store.OptionsAsync(artist)).OldestFirst, Is.True, "the choice is remembered");
        view.Shell.Click("DiscographySort");
        view.WaitFor(() => view.Sheet is not null);
        view.Click("По названию");
        view.WaitFor(() => CardOrder().FirstOrDefault() == "undated");
        Assert.That(CardOrder(), Is.EqualTo(new[] { "undated", "older", "dated" }));

        view.Click("Синглы 1");
        view.WaitFor(() => CardOrder().Contains("single"));
        view.Shell.Click("DiscographyType.Album");
        view.WaitFor(() => CardOrder().SequenceEqual(new[] { "single" }));

        List<string> CardOrder() => view.Controls<Button>().Select(b => b.Name)
            .OfType<string>().Where(n => n.StartsWith("DiscographyRelease.", StringComparison.Ordinal))
            .Select(n => n["DiscographyRelease.".Length..]).ToList();
    }

    [AvaloniaTest]
    public async Task NarrowDiscographyAtLargeTypeKeepsLongTitlesAndCoversInsideTheirCards()
    {
        const string title = "Очень длинное название издания для проверки раскладки дискографии";
        await using var rig = await DiscographyRig.CreateAsync();
        var longRelease = Edition(1, "long-title", title, "long-title") with { Date = "1999" };
        var other = Edition(1, "other-release", "Альбом", "other-release") with { Date = "2001" };
        CatalogFixture(rig, [longRelease, other]);
        var artist = new DiscographyArtist("Исполнитель с очень длинным именем для проверки раскладки", NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);
        view.Shell.Window.Width = 280;
        Typography.Apply(view.Shell.Window.Resources, new DesignControlTests.Font(1.3));

        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => view.Controls<MediaCard>().Count(b => b.Name?.StartsWith("DiscographyRelease.", StringComparison.Ordinal) == true) == 2);
        var card = view.Controls<MediaCard>().Single(b => b.Name == "DiscographyRelease.long-title");
        var neighbor = view.Controls<MediaCard>().Single(b => b.Name == "DiscographyRelease.other-release");
        var label = card.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
        var cover = card.GetVisualDescendants().OfType<Artwork>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(label.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.CharacterEllipsis));
            Assert.That(view.Shell.BoundsInWindow(label).Top, Is.GreaterThanOrEqualTo(view.Shell.BoundsInWindow(cover).Bottom));
            Assert.That(view.Shell.BoundsInWindow(card).Intersects(view.Shell.BoundsInWindow(neighbor)), Is.False);
            DesignControlTests.AssertInside(label, card);
            DesignControlTests.AssertInside(cover, card);
        });
        DesignResourceTests.AssertSharedRows(view.Shell.Shell.SelectedTab.Stack.Top.View!);
    }

    [AvaloniaTest]
    public async Task ArtistPageAnnouncesNewCompletionOnceAndPlaysTheAlbumWithoutRebuildingTheCard()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var old = Edition(1, "old", "Old Album", "old");
        var current = Edition(1, "current", "Current Album", "current");
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 130_000);
        CatalogFixture(rig, [old, current]);
        var artist = new DiscographyArtist("Radiohead", NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        var oldId = (await rig.Downloads.StartAsync(artist, null, [Prepare(old, Copy(old, "old-copy"))], false, true))!.Value;
        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(oldId)).State, Is.EqualTo(DownloadState.Imported));
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => view.Controls<CollectionMark>().Count == 1 && view.Controls<Skeleton>().All(s => s.Name != "DiscographyPresenceLoading"));
        Assert.That(view.Shell.Snackbars.Current, Is.Null);
        var card = view.Controls<Button>().Single(b => b.Name == "DiscographyRelease.current");
        var editionReads = rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == "/ws/2/release");

        var currentId = (await rig.Downloads.StartAsync(artist, null, [Prepare(current, Copy(current, "new-copy"))], false, true))!.Value;
        ShellHarness.Wait(TimeSpan.FromMilliseconds(450));
        Assert.That(view.HasText("в очереди"), Is.True);
        Assert.That(view.Controls<Button>().Single(b => b.Name == card.Name), Is.SameAs(card));
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == "/ws/2/release"), Is.EqualTo(editionReads));
        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(currentId)).State, Is.EqualTo(DownloadState.Imported));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(450));
        view.WaitFor(() => view.Shell.Snackbars.Current?.Text == "Альбом „Current Album“ скачан");
        var message = view.Shell.Snackbars.Current!;
        Assert.That(message.ActionLabel, Is.EqualTo("Играть"));
        view.Shell.Snackbars.Activate(message);
        view.WaitFor(() => view.Playback.Played.Count == 1);
        Assert.That(view.Playback.Played.Single().Target, Is.TypeOf<AlbumRef>());
        Assert.That(view.Playback.Played.Single().Title, Is.EqualTo(current.Title));
        Assert.That(view.Shell.Snackbars.Current, Is.Null);
    }

    [AvaloniaTest]
    public async Task AScrolledReleaseBeyondTheFirstTwelveAndANewChipLoadTheirCovers()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var coverChecks = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        rig.Metadata.Files.BeforeFileExists = path =>
        {
            if (Path.GetDirectoryName(path) == rig.Metadata.CoversFolder)
                coverChecks.Enqueue(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
        };
        var albums = Enumerable.Range(1, 16).Select(i => Edition(1, $"edition-{i}", $"Album {i:D2}", $"album-{i}")).ToList();
        var single = Edition(1, "single", "Single", "single") with { Types = ReleaseTypes.Single };
        CatalogFixture(rig, [.. albums, single]);
        var artist = new DiscographyArtist("Radiohead", NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        rig.Metadata.Network.Route(u => u.IsDefaultPort && u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))),
        });
        // A cold lookup can skip disk probes. Put one cover in the cache so the view must also
        // read cached artwork off the UI thread, alongside the cold covers it loads on scroll.
        Assert.That(await rig.Catalog.CoverAsync("album-1", default), Is.Not.Null);
        coverChecks.Clear();
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => view.Controls<Button>().Any(b => b.Name == "DiscographyRelease.album-16"));
        var section = view.Controls<DiscographySection>().Single();
        var scroll = section.FindAncestorOfType<ScrollViewer>()!;
        ShellHarness.Wait(TimeSpan.FromMilliseconds(500));
        view.WaitFor(() => Decoded("album-1"));
        Assert.That(CoverRequested("album-16"), Is.False);
        Assert.That(CoverRequested("single"), Is.False);

        scroll.Offset = new Vector(0, scroll.Extent.Height);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(550));
        view.WaitFor(() => CoverRequested("album-16") && Decoded("album-16"));
        Assert.That(Decoded("album-1"), Is.False);

        scroll.Offset = default;
        view.Shell.Click("DiscographyType.Album");
        view.Click("Синглы 1");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(550));
        view.WaitFor(() => CoverRequested("single") && Decoded("single"));
        Assert.That(coverChecks, Is.Not.Empty);
        Assert.That(coverChecks, Has.All.False);
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.IsCoverArt &&
            r.Uri.AbsolutePath.Contains("/album-1/", StringComparison.Ordinal)), Is.EqualTo(1), "the view uses the cached cover");

        bool CoverRequested(string id) => rig.Metadata.Network.Requests.Any(r => r.IsCoverArt &&
            r.Uri.AbsolutePath.Contains("/" + id + "/", StringComparison.Ordinal));

        bool Decoded(string id) => view.Controls<Button>().Single(b => b.Name == "DiscographyRelease." + id)
            .GetVisualDescendants().OfType<Artwork>().Any(a => a.Source is not null);
    }

    [AvaloniaTest]
    public async Task ChannelWithoutACreditGetsItsNameFromTheArtistPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("radiohead-artist-page.json"));
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.ChannelPlaylists();
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCradiohead", ""));
        view.WaitFor(() => view.HasText("Radiohead") && view.HasText("OK Computer"));
        Assert.That(view.HasText("UCradiohead"), Is.False);
        var model = (DiscographyViewModel)view.Shell.Shell.SelectedTab.Stack.Top.ViewModel;
        Assert.That(model.Artist.Name, Is.EqualTo("Radiohead"));
    }

    [AvaloniaTest]
    public async Task NetworkArtistPageShowsTheChannelCatalogAndUsesTheRegisteredRoute()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.ChannelPlaylists();
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new NetworkArtistRef("UCradiohead", "Radiohead"));
        view.WaitFor(() => view.HasText("Каталог по YouTube Music") && view.HasText("OK Computer") && view.HasText("Kid A"));
        var header = view.Controls<ContentControl>().Single(c => c.Name == "NetworkArtistHeader");
        Assert.That(header.GetVisualDescendants().OfType<Artwork>().Single().ShownFallback,
            Is.EqualTo(ArtworkPlaceholders.ForArtist("Radiohead", source: "YouTubeMusic", sourceId: "UCradiohead")));
        Assert.That(view.Controls<Button>().Count(b => b.Name?.StartsWith("DiscographyRelease.", StringComparison.Ordinal) == true), Is.EqualTo(2));
        Assert.That(rig.Runtime.Calls.Select(c => c.Operation), Has.All.EqualTo(PocketMusic.Core.Metadata.Outbound.OutboundOperation.ArtistCatalog));
    }

    [AvaloniaTest]
    public async Task RegisteredNetworkAlbumRemembersTracksAndQueuesTheConfirmedEdition()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("ok-computer-album-page.json"));
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"));
        view.WaitFor(() => view.HasButton("Скачать альбом") && view.Totals.Get("YouTubeMusic:MPREb_okcomputer")?.Count == 4);
        view.Click("Скачать альбом");
        view.WaitFor(() => view.Sheet?.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "DiscographyStart" && b.IsEnabled) == true);
        view.Shell.Click("DiscographyStart");
        view.WaitFor(() => view.Sheet is null);
        var jobs = await rig.Work.Store.GetAllAsync();
        Assert.That(jobs.Count(j => j.Kind == DownloadKind.Album), Is.EqualTo(1));
        Assert.That(jobs.Where(j => j.Kind == DownloadKind.Track).Select(j => j.Title),
            Is.EqualTo(new[] { "Airbag", "Paranoid Android", "Subterranean Homesick Alien", "Exit Music (For A Film)" }));
        Assert.That(jobs.Where(j => j.Kind == DownloadKind.Track).Select(j => j.Discography?.Position), Is.EqualTo(new int?[] { 1, 2, 3, 4 }));
    }

    [AvaloniaTest]
    public async Task AlbumRowTapsPlayOneLocalTrackOfflineAndKeepTheManualQueue()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(2);
        CatalogFixture(rig, [edition]);
        await rig.SeedAlbumAsync(edition, 1);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new DiscographyAlbumRef(new(edition.Artist), new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition.ArtistMbid));
        view.WaitFor(() => view.HasButton("Скачать недостающие треки (1)"));
        var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.1");
        row.BringIntoView();
        view.Shell.Pump();
        rig.Work.Network.IsConnected = false;
        view.Shell.StartAlbum();
        await view.Shell.Playback.PlayNext([6, 5]);
        // The confirmation may lift a list that ends above it: the row is tapped where it stands once the layout settled.
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        view.Shell.Pump();
        var before = rig.Metadata.Network.Requests.Count;
        var bounds = view.Shell.BoundsInWindow(row);
        foreach (var point in new[] { new Point(bounds.X + 12, bounds.Center.Y), new Point(bounds.X + 55, bounds.Center.Y),
            new Point(bounds.X + bounds.Width * 0.53, bounds.Bottom - 6) })
        {
            var calls = view.Shell.Playback.Calls.Count;
            view.Shell.Window.MouseDown(point, Avalonia.Input.MouseButton.Left);
            view.Shell.Window.MouseUp(point, Avalonia.Input.MouseButton.Left);
            view.Shell.Pump();
            Assert.That(view.Shell.Playback.Calls.Skip(calls), Does.Contain("PlayContext(album)"), $"Tap at {point} inside {bounds}");
            Assert.That(view.Shell.Playback.State.Queue.Current!.TrackId, Is.EqualTo(1));
            Assert.That(view.Shell.Playback.State.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(new[] { 6, 5 }));
        }
        await view.Shell.Playback.Next();
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(before));
        var overflow = row.GetVisualDescendants().OfType<Button>().Last();
        view.Shell.Click(overflow);
        view.WaitFor(() => view.HasText("Играть следующим"));
        Assert.That(view.HasText("В конец очереди"), Is.True);
        Assert.That(view.HasText("Скачать трек"), Is.False);
    }

    [AvaloniaTest]
    public async Task SoundCloudAlbumRowsExplainSubscriptionAndRegionAndOfferTheFreeStream()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var sc = await SoundCloudRig.CreateAsync();
        var release = SoundCloudDiscographyTests.AlbumWithTrackPolicies(sc);
        rig.UseSoundCloud(sc.NewCatalog());
        sc.Track("track-downloadable.json");
        sc.Web.Status(uri => uri.Host == "playback.media-streaming.soundcloud.cloud", HttpStatusCode.PartialContent);
        await using var view = new Screen(rig, sc);
        view.Shell.Navigator.Open(new DiscographyAlbumRef(new("After The Burial"), release, null));
        view.WaitFor(() => view.Controls<TrackRow>().Any(r => r.Name == "EditionTrack.3"));
        TrackRow Row(int position) => view.Controls<TrackRow>().Single(r => r.Name == $"EditionTrack.{position}");

        var requests = sc.Web.Requests.Count;
        foreach (var (position, reason) in new[] { (2, OnlineSearchTexts.SubscriptionOnly), (3, OnlineSearchTexts.RegionRestricted) })
        {
            var row = Row(position);
            Assert.That(row.Model.Status, Is.EqualTo(reason));
            view.Shell.Click(row.GetVisualDescendants().OfType<Button>().First());
            view.WaitFor(() => view.Sheet is not null);
            Assert.That(view.Sheet!.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == reason), Is.True);
            Assert.That(view.HasText("Скачать трек"), Is.False);
            Assert.That(view.HasText(OnlineSearchTexts.OpenInSoundCloud), Is.True);
            Assert.That(view.Shell.Playback.State.Preview, Is.Null);
            view.Shell.Shell.HandleBack();
        }
        Assert.That(sc.Web.Requests, Has.Count.EqualTo(requests));
        view.Shell.Click(Row(1).GetVisualDescendants().OfType<Button>().First());
        view.WaitFor(() => view.Shell.Playback.State.Preview is not null);
        Assert.That(view.Shell.Playback.State.Preview!.Ref, Is.EqualTo("SoundCloud:161335611"));
        Assert.That(sc.Web.Requests.Last().Uri.AbsoluteUri, Is.EqualTo(SoundCloudRig.Media("161335611", true)));
        await view.Shell.Playback.EndPreview();
        requests = sc.Web.Requests.Count;
        view.Shell.Click(Row(1).GetVisualDescendants().OfType<Button>().Last());
        view.WaitFor(() => view.HasText("Скачать трек"));
        Assert.That(view.HasText(OnlineSearchTexts.OriginalOnSite), Is.True);
        view.Shell.Click(view.Controls<Button>().Single(b => AutomationProperties.GetName(b) == "Скачать трек"));
        view.WaitFor(() => view.HasText("Трек добавлен в загрузки"));
        Assert.That((await rig.Work.Store.GetAllAsync()).Single().Source, Is.EqualTo("SoundCloud"));
        Assert.That(sc.Web.Requests, Has.Count.EqualTo(requests));
    }

    [AvaloniaTest]
    public async Task SoundCloudSetFromSearchOpensAsAnAlbumPageWhoseOnlySiteLinkIsItsButton()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var sc = await SoundCloudRig.CreateAsync();
        var release = SoundCloudDiscographyTests.AlbumWithTrackPolicies(sc);
        rig.UseSoundCloud(sc.NewCatalog());
        var links = new OnlineRowViewTests.RecordingLinks();
        await using var view = new Screen(rig, sc, links);

        view.Shell.Navigator.Open(new NetworkAlbumRef(release.Id[DiscographyCatalog.SoundCloudPrefix.Length..], "Evergreen", "After The Burial", "SoundCloud"));
        view.WaitFor(() => view.Controls<TrackRow>().Any(r => r.Name == "EditionTrack.3"));
        TrackRow Row(int position) => view.Controls<TrackRow>().Single(r => r.Name == $"EditionTrack.{position}");
        Assert.Multiple(() =>
        {
            Assert.That(Row(2).Model.Status, Is.EqualTo(OnlineSearchTexts.SubscriptionOnly));
            Assert.That(Row(3).Model.Status, Is.EqualTo(OnlineSearchTexts.RegionRestricted));
            Assert.That(links.Opened, Is.Empty);
        });
        view.Shell.Click(view.Controls<Button>().Single(b => b.Name == "OpenSoundCloud"));
        Assert.That(links.Opened.Single().Host, Does.EndWith("soundcloud.com"));
    }

    [AvaloniaTest]
    public async Task MissingPositionOfAMusicBrainzEditionOpensItsYouTubeMusicCopyFoundOnTap()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(1);
        edition = edition with { Tracks = [edition.Tracks[0] with { Title = "Creep", DurationMs = 239000 }] };
        CatalogFixture(rig, [edition]);
        rig.RecordingSearch();
        var links = new OnlineRowViewTests.RecordingLinks();
        await using var view = new Screen(rig, links: links);
        view.Shell.Navigator.Open(new DiscographyAlbumRef(new(edition.Artist), new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition.ArtistMbid));
        view.WaitFor(() => view.HasButton("Скачать альбом"));
        var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.1");

        view.Shell.Click(row.GetVisualDescendants().OfType<Button>().Last());
        view.WaitFor(() => view.HasText("Открыть в YouTube Music"));
        Assert.That(view.HasText("Скачать трек"), Is.True);
        view.Shell.Click(view.Controls<Button>().Single(b => AutomationProperties.GetName(b) == "Открыть в YouTube Music"));
        view.WaitFor(() => links.Opened.Count == 1);
        Assert.That(links.Opened[0].AbsoluteUri, Does.StartWith("https://music.youtube.com/watch?v="));
    }

    [AvaloniaTest]
    public async Task SourceRowMenuDownloadsOnePositionAndExplainsADisabledSource()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("ok-computer-album-page.json"));
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"));
        view.WaitFor(() => view.HasButton("Скачать альбом"));
        var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.4");
        Assert.That(row.Model.CanQueue, Is.False);
        void Menu() => view.Shell.Click(row.GetVisualDescendants().OfType<Button>().Last());
        var count = rig.Metadata.Network.Requests.Count;
        await rig.Work.Coordinator.SetYouTubeAsync(false);
        Menu();
        view.WaitFor(() => view.HasText(OnlineSearchTexts.SourceOff));
        Assert.That(view.HasText("Скачать трек"), Is.False);
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(count));
        Assert.That(await rig.Downloads.StartTrackAsync(Edition(1), 1), Is.Null);
        view.Shell.Shell.HandleBack();
        await rig.Work.Coordinator.SetYouTubeAsync(true);
        Menu();
        view.WaitFor(() => view.HasText("Скачать трек"));
        Assert.That(view.HasText("Открыть в YouTube Music"), Is.True);
        Assert.That(view.HasText("Играть следующим"), Is.False);
        view.Shell.Click(view.Controls<Button>().Single(b => AutomationProperties.GetName(b) == "Скачать трек"));
        view.WaitFor(() => view.HasText("Трек добавлен в загрузки"));
        var job = (await rig.Work.Store.GetAllAsync()).Single();
        Assert.That(job.Discography!.Position, Is.EqualTo(4));
        Assert.That(job.ParentId, Is.Null);
    }

    [AvaloniaTest]
    public async Task AlbumPositionWithoutAStreamOpensMenuAndAmbiguityOpensTheCopySheet()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(1);
        CatalogFixture(rig, [edition]);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new DiscographyAlbumRef(new(edition.Artist), new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition.ArtistMbid));
        view.WaitFor(() => view.HasButton("Скачать альбом"));
        var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.1");
        view.Shell.Click(row.GetVisualDescendants().OfType<Button>().First());
        view.WaitFor(() => view.HasText("Скачать трек"));
        view.Shell.Click(view.Controls<Button>().Single(b => AutomationProperties.GetName(b) == "Скачать трек"));
        view.WaitFor(() => view.HasText("Трек добавлен в загрузки"));
        var id = (await rig.Work.Store.GetAllAsync()).Single().Id;
        var options = new[] { new DownloadCandidate("YouTubeMusic:track", row.Model.Title, null, null, "YouTubeMusic", 130000,
            "https://music.youtube.com/watch?v=track") };
        await rig.Work.Store.ApplyAsync(id, DownloadTrigger.NeedsChoice, update: j => j with { CandidatesJson = DownloadCandidates.Write(options) });
        view.WaitFor(() =>
        {
            ShellHarness.Wait(TimeSpan.FromMilliseconds(35));
            return view.Controls<TextBlock>().Any(t => t.Name == "ChoiceSheetTitle");
        });
        view.Shell.Click(view.Controls<Button>().Single(b => b.Name == "NoneFitsButton"));
        view.WaitFor(() =>
        {
            ShellHarness.Wait(TimeSpan.FromMilliseconds(35));
            return view.HasText("Нет источника");
        });
        Assert.That((await rig.Work.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.NoMatchingCopy));
    }

    [AvaloniaTest]
    public async Task ALateCoverCannotReplaceTheChosenEditionCover()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var first = Edition(1, Guid.NewGuid().ToString());
        var next = Edition(2, Guid.NewGuid().ToString());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        rig.Metadata.Network.Route(uri => uri.Host == "coverartarchive.org", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains(first.Id, StringComparison.Ordinal))
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("The first cover did not resume.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))),
            };
        });
        var expected = await rig.Catalog.EditionCoverAsync(next, default);
        Assert.That(expected, Is.Not.Null);
        var model = new DiscographyAlbumModel(new(new(first.Artist), new(first.GroupId, first.Title, first.Types), first.ArtistMbid)
            { Prepared = first }, view.Pages);
        var initial = model.LoadAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await model.ChooseAsync(next);
        }
        finally
        {
            release.Set();
        }
        await initial;
        Assert.That(model.Edition, Is.EqualTo(next));
        Assert.That(model.Cover, Is.EqualTo(expected));
        Assert.That(await rig.Store.SelectedEditionAsync(first.GroupId), Is.EqualTo(next.Id));
    }

    [AvaloniaTest]
    public async Task ALongAlbumKeepsOnlyNearbyRowsAndRetainsThemAcrossLibraryRefreshes()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig, fontScale: 1.5);
        var edition = Edition(160);
        var target = new DiscographyAlbumRef(new(edition.Artist), new(edition.GroupId, edition.Title, edition.Types), edition.ArtistMbid)
            { Prepared = edition };
        var model = new DiscographyAlbumModel(target, view.Pages);
        var page = new DiscographyAlbumView(model, view.Pages);
        var window = new Window { Content = page, Width = 380, Height = 800 };
        window.Resources["Font.Scale"] = 1.5;
        window.Show();
        // The rows that left lately wait hidden.
        IEnumerable<TrackRow> Rows() => page.GetVisualDescendants().OfType<TrackRow>().Where(row => row.IsEffectivelyVisible);
        try
        {
            view.WaitFor(() => Rows().Any(r => r.Name == "EditionTrack.1"));
            var first = Rows().Single(r => r.Name == "EditionTrack.1");
            Assert.That(Rows().Count(), Is.LessThan(40));
            await model.RefreshAsync();
            view.Shell.Pump();
            Assert.That(Rows(), Does.Contain(first));

            var scroll = first.FindAncestorOfType<ScrollViewer>()!;
            scroll.Offset = new Vector(0, scroll.Extent.Height);
            view.WaitFor(() => Rows().Any(r => r.Name == "EditionTrack.160"));
            Assert.That(Rows().Count(), Is.LessThan(40));
            Assert.That(Rows(), Does.Not.Contain(first));

            // An untagged album asks the owner to compare the two lists before linking them.
            await rig.SeedAlbumAsync(edition, edition.Tracks.Count, tagged: false);
            scroll.Offset = default;
            view.WaitFor(() => model.Presence?.Review is not null);
            var titles = page.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible && text.Text?.StartsWith("Track ", StringComparison.Ordinal) == true);
            view.WaitFor(() => titles.Any(text => text.Text == "Track 1"));
            Assert.That(titles.Count(), Is.LessThan(80));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task OpenAlbumRowsFollowAlbumChildrenThroughProgressRetryCancellationAndPublication()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(2);
        CatalogFixture(rig, [edition]);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new DiscographyAlbumRef(new(edition.Artist), new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition.ArtistMbid));
        view.WaitFor(() => view.HasButton("Скачать альбом"));
        var album = (await rig.Downloads.StartAsync(new(edition.Artist), null, [Prepare(edition, Copy(edition, "copy"))], false, true))!.Value;
        var children = await rig.Work.ChildrenAsync(album);
        var id = children[0].Id;
        TrackRow Row() => view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.1");
        void WaitForMark(string mark) => view.WaitFor(() =>
        {
            ShellHarness.Wait(TimeSpan.FromMilliseconds(35));
            return Row().Model.Status == mark || Row().Model.Badges?.Contains(mark) == true;
        });
        void Action(string label)
        {
            view.Shell.Click(Row().GetVisualDescendants().OfType<Button>().Last());
            view.WaitFor(() => view.HasText(label));
            view.Shell.Click(view.Controls<Button>().Single(b => AutomationProperties.GetName(b) == label));
        }
        WaitForMark("В очереди");
        await rig.Work.Store.ApplyAsync(id, DownloadTrigger.WaitForNetwork, DownloadReason.WifiRequired);
        WaitForMark("Ждёт Wi-Fi");
        await rig.Work.Store.ApplyAsync(id, DownloadTrigger.NetworkBack);
        await rig.Work.Store.ApplyAsync(id, DownloadTrigger.Start);
        await rig.Work.Store.ApplyAsync(id, DownloadTrigger.Resolved, update: j => j with { BytesDone = 25, BytesTotal = 100 });
        WaitForMark("Скачивается · 25\u00a0%");
        await rig.Work.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Other);
        WaitForMark(PocketMusic.Texts.DownloadTexts.Reason(DownloadReason.Other));
        Action("Повторить");
        WaitForMark("В очереди");
        var partial = rig.Work.PartOf(id, children[0].SourceId!);
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllBytes(partial, [1, 2, 3]);
        Action("Отменить");
        WaitForMark("нет");
        view.WaitFor(() => !File.Exists(partial));
        Assert.That((await rig.Work.JobAsync(id)).State, Is.EqualTo(DownloadState.Cancelled));
        rig.Work.Verifier.Probe = _ => new(true, edition.Tracks[1].DurationMs);
        await rig.Work.RunAsync();
        view.WaitFor(() => AutomationProperties.GetName(view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.2"))
            ?.Contains("есть в коллекции", StringComparison.Ordinal) == true);
    }

    [AvaloniaTest]
    public async Task RegisteredNetworkAlbumRecognizesAnOwnedTrackFromTheCollection()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var fixture = DiscographyRig.SearchPage("ok-computer-album-page.json");
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), fixture);
        using var json = JsonDocument.Parse(fixture);
        var first = YouTubeAlbums.Parse(json.RootElement).Tracks[0];
        var local = Edition(1) with { Tracks = [new(1, 1, 1, first.Title!, first.DurationMs)] };
        await rig.SeedAlbumAsync(local, 1, tagged: false);
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"));
        view.WaitFor(() => view.HasButton("Скачать недостающие треки (3)"));
        var trackRow = view.Controls<TrackRow>().Single(g => g.Name == "EditionTrack.1");
        Assert.That(AutomationProperties.GetName(trackRow), Is.EqualTo("Airbag · есть в коллекции"));
        Assert.That(trackRow.Model.Number, Is.EqualTo(1));
        Assert.That(trackRow.Model.Duration, Is.GreaterThan(TimeSpan.Zero));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnAppleAlbumLinkAndTheAlbumItOpensJournalOnlyTheResolutionAndTheSearch(bool openedByTheLink)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(u => u.Host == "itunes.apple.com", File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Tests",
            "Sources", "Links", "Fixtures", "apple-album.json")));
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("ok-computer-album-page.json"));
        var boundary = new Core.Metadata.Outbound.OutboundBoundary(rig.Metadata.Journal, rig.Metadata.Services, () => true,
            rig.Work.Library.Log.For<Core.Metadata.Outbound.OutboundBoundary>());
        using var resolver = new Core.Sources.Links.MusicLinkResolver(
            new Core.Networking.OutboundHttpClientFactory(boundary).CreateClient(rig.Metadata.Network),
            Core.Metadata.MetadataUserAgent.ForBuild("0.5.0"), rig.Work.Library.Time, rig.Work.Library.Log.For<Core.Sources.Links.MusicLinkResolver>());
        var link = Core.Sources.Links.MusicLinks.Parse("https://music.apple.com/us/album/ok-computer/1097861387")!;
        var target = (await resolver.ResolveAsync(link, default)).Query!;
        var search = Core.Metadata.Outbound.OutboundIntent.Search(true, Core.Metadata.Outbound.SearchTrigger.MusicLink, target.SearchText)!;
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead")
        {
            SharedLink = link, LinkSearch = openedByTheLink ? search : null,
        });
        view.WaitFor(() => view.HasButton("Скачать альбом"));

        var journal = await rig.Metadata.Journal.ReadAsync();
        Assert.That(journal.Select(entry => (entry.Operation, entry.Provider)).Distinct(), Is.EquivalentTo(new[]
        {
            (Core.Metadata.Outbound.OutboundOperation.MusicLinkResolve, Core.Metadata.Outbound.OutboundProvider.AppleMusic),
            (openedByTheLink ? Core.Metadata.Outbound.OutboundOperation.SourceSearch : Core.Metadata.Outbound.OutboundOperation.ArtistCatalog,
                Core.Metadata.Outbound.OutboundProvider.YouTubeMusic),
        }));
        Assert.That(journal.All(entry => entry.Ok), Is.True);
    }

    [AvaloniaTest]
    public async Task NetworkAlbumKeepsAtLeastTwelveTitleCharactersAndPutsMetadataBelowAtDoubleScale()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        const string titleText = "Whenever You Need Somebody";
        var fixture = DiscographyRig.SearchPage("ok-computer-album-page.json").Replace("Airbag", titleText, StringComparison.Ordinal);
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), fixture);
        using var json = JsonDocument.Parse(fixture);
        var first = YouTubeAlbums.Parse(json.RootElement).Tracks[0];
        await rig.SeedAlbumAsync(Edition(1) with { Tracks = [new(1, 1, 1, first.Title!, first.DurationMs)] }, 1, tagged: false);
        await using var view = new Screen(rig, fontScale: 2);

        view.Shell.Navigator.Open(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"));
        view.WaitFor(() => view.Controls<TrackRow>().Any(row => row.Name == "EditionTrack.1"));
        var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.1");
        var title = ShellHarness.Find<TextBlock>(row, "AlbumTrackTitle")!;
        var duration = ShellHarness.Find<TextBlock>(row, "TrackDuration")!;
        var check = row.GetVisualDescendants().OfType<PmIcon>().Single(icon => icon.Text == Icons.DownloadDone);
        Assert.That(title.Text, Is.EqualTo(titleText));
        Assert.That(title.TextLayout.TextLines, Has.Count.EqualTo(2));
        Assert.That(title.TextLayout.TextLines.TakeWhile(line => !line.HasCollapsed).Sum(line => line.Length), Is.GreaterThanOrEqualTo(12));
        Assert.That(view.Shell.BoundsInWindow(title).Bottom, Is.LessThanOrEqualTo(view.Shell.BoundsInWindow(duration).Top + .5));
        Assert.That(view.Shell.BoundsInWindow(check).Right, Is.LessThanOrEqualTo(view.Shell.BoundsInWindow(duration).Left));
        Assert.That(view.Shell.BoundsInWindow(check).Top, Is.GreaterThanOrEqualTo(view.Shell.BoundsInWindow(title).Bottom - .5));
    }

    internal static async Task CheckNetworkAlbumContrast(ThemeVariant theme, Action<ShellHarness, Visual, string[]> check)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("ok-computer-album-page.json"));
        await using var view = new Screen(rig, theme: theme);
        view.Shell.Navigator.Open(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"));
        view.WaitFor(() => view.Controls<TrackRow>().Any(row => row.Name == "EditionTrack.1"));
        var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.1");
        check(view.Shell, row, ["нет", ShellHarness.Find<TextBlock>(row, "TrackDuration")!.Text!]);
    }

    [AvaloniaTest]
    public async Task UnavailableNetworkAlbumOffersRetryAndQueuesNothing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Offline = true;
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"));
        view.WaitFor(() => view.HasText("Не удалось загрузить издание") && view.HasButton("Повторить"));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task SelectingASectionSkipsAnAlbumCompletedSinceItWasShown()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(2);
        CatalogFixture(rig, [edition]);
        var artist = new DiscographyArtist(edition.Artist, NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);
        var model = view.Pages.Artist(artist);
        await model.AttachAsync();
        try
        {
            model.EnterSelection();
            var section = model.Shown;
            Assert.That(section.Single().Complete, Is.False);
            await rig.SeedAlbumAsync(edition, 2);
            await model.RefreshLocalAsync(hydrate: true);
            Assert.That(model.Rows.Single().Complete, Is.True);

            await model.SelectAllAsync(false, false, section);
            Assert.That(model.Selected, Is.Empty);
        }
        finally { model.Detach(); }
    }

    [AvaloniaTest]
    public async Task EstimatesContinuePastFailuresAndRememberHowEachAlbumWasSelected()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var bad = Edition(2, "bad", "Missing Edition", "bad");
        var review = Edition(2, "review", "Review Album", "review");
        var healthy = Edition(2, "healthy", "Healthy Album", "healthy");
        CatalogFixture(rig, [bad, review, healthy]);
        var artist = new DiscographyArtist("Radiohead", NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Metadata.Network.Route(u => u.AbsolutePath == "/ws/2/release" && u.Query.Contains("release-group=bad&", StringComparison.Ordinal), _ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The selected release did not resume.");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        await using var view = new Screen(rig);
        var model = view.Pages.Artist(artist);
        await model.AttachAsync();
        await rig.SeedAlbumAsync(review, 2, tagged: false);
        model.EnterSelection();

        var estimating = model.ToggleAsync(model.Rows.Single(r => r.Release.Id == bad.GroupId));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await model.SelectAllAsync(onlyAlbums: true, ignoreReviews: true);
        }
        finally
        {
            release.Set();
        }
        await estimating;
        try
        {
            Assert.That(model.Selected.Select(r => r.Release.Id), Is.EquivalentTo(new[] { bad.GroupId, healthy.GroupId }));
            Assert.That(model.Selected.Single(r => r.Release.Id == healthy.GroupId).Estimate, Is.Positive);
            Assert.That(model.Rows.Single(r => r.Release.Id == review.GroupId).Review, Is.True);
        }
        finally
        {
            model.Detach();
        }
    }

    [AvaloniaTest]
    public async Task ReattachingAnArtistResumesInterruptedPresenceHydration()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(2);
        CatalogFixture(rig, [edition]);
        var artist = new DiscographyArtist(edition.Artist, NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await rig.SeedAlbumAsync(edition, 2);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/release"), _ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The view did not release the request.");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        await using var view = new Screen(rig);
        var model = view.Pages.Artist(artist);
        var loading = model.AttachAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            model.Detach();
        }
        finally
        {
            release.Set();
        }
        await loading;
        Assert.That(model.Rows.Single().Presence, Is.Null);
        CatalogFixture(rig, [edition]);

        await model.AttachAsync();
        try { Assert.That(model.Rows.Single().Presence?.Complete, Is.True); }
        finally { model.Detach(); }
    }

    [AvaloniaTest]
    public async Task MissingTracksCardShowsSpaceShortfallThenRetriesTheExistingAlbumAndHidesActiveDownload()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition(2);
        var edition = original with { Tracks = [original.Tracks[0], original.Tracks[1] with { Title = "Creep", DurationMs = 239_000 }] };
        CatalogFixture(rig, [edition]);
        var artist = new DiscographyArtist(edition.Artist, NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await rig.SeedAlbumAsync(edition, 1);
        rig.RecordingSearch();
        var root = (await rig.Downloads.StartAsync(artist, null, [Prepare(edition, Copy(edition, "original"))], false, false))!.Value;
        var album = (await rig.Work.ChildrenAsync(root)).Single();
        var failed = (await rig.Work.ChildrenAsync(album.Id)).Single(j => j.Discography?.Position == 2);
        await rig.Work.Store.ApplyAsync(failed.Id, DownloadTrigger.Fail, DownloadReason.Unavailable);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => view.HasButton("Скачать недостающие треки"));

        rig.Work.Files.Free = _ => 1;
        view.Click("Скачать недостающие треки");
        view.WaitFor(() => view.Shell.Snackbars.Current?.Text.StartsWith("Не хватает ~", StringComparison.Ordinal) == true);
        Assert.That((await rig.Work.JobAsync(album.Id)).State, Is.EqualTo(DownloadState.Failed));

        rig.Work.Files.Free = _ => 2_000_000_000;
        view.Click("Скачать недостающие треки");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(450));
        view.WaitFor(() => view.HasText("в очереди"));
        Assert.That((await rig.Work.ChildrenAsync(root)).Single().Id, Is.EqualTo(album.Id));

        view.Shell.Click("DiscographyRelease." + edition.GroupId);
        view.WaitFor(() => view.HasText("Издание:") && view.HasText("в очереди"));
        Assert.That(view.Controls<Button>().Any(b => b.Name == "DownloadAlbum"), Is.False);
        Assert.That((await rig.Work.Store.GetAllAsync()).Count(j => j.Kind == DownloadKind.Album), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task WishlistBulkActionsFindOnlyOnRequestAndReportSpaceFailures()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var large = Edition(1) with { Tracks = [new(1, 1, 1, "Track 1", 50_000_000)] };
        var tiny = Edition(1, "kid", "Kid A", "kid");
        rig.ChannelPlaylists(Copy(large, "OLAK5uy_ok"), Copy(tiny, "OLAK5uy_kid"));
        foreach (var edition in new[] { large, tiny })
            await rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));
        await using var view = new Screen(rig);
        view.Shell.OpenDownloads();
        view.Shell.Click("SegmentWishlist");
        view.WaitFor(() => view.HasButton("Найти копии для всех"));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
        Assert.That(rig.Runtime.Calls, Is.Empty);

        view.Click("Найти копии для всех");
        view.WaitFor(() => view.DownloadModel.WishlistItems.All(i => i.SearchState == WishlistSearchState.Found)
            && !view.DownloadModel.IsFindingAll);
        var requests = (rig.Metadata.Network.Requests.Count, rig.Runtime.Calls.Count);
        Assert.That(requests.Item2, Is.Positive);

        rig.Work.Files.Free = _ => 600_000_000;
        view.Click("Скачать всё найденное");
        view.WaitFor(() => view.Shell.Snackbars.Current?.Text == "В очереди: 1 · не хватает места: 1");
        Assert.That((await rig.Work.Store.GetAllAsync()).Single(j => j.Kind == DownloadKind.Album).Title, Is.EqualTo(tiny.Title));
        Assert.That((rig.Metadata.Network.Requests.Count, rig.Runtime.Calls.Count), Is.EqualTo(requests));
    }

    [AvaloniaTest]
    public async Task ConfirmationCanWishForAnUnmatchedEditionWithoutStartingTheBatch()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var edition = Edition(1);
        var model = new DiscographyConfirmationModel(new(edition.Artist), null,
            [new(new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition, false, Prepare(edition))],
            rig.Catalog, rig.Downloads, false, NullLogger<DiscographyConfirmationModel>.Instance);
        var host = view.Shell.View.GetVisualDescendants().OfType<SheetHost>().First();
        host.Show(DiscographyConfirmation.Create(host, model, view.Shell.Navigator, () => { },
            e => rig.Wishlist.AddAsync(WishlistItem.ForEdition(e))));

        var cardName = edition.Title + ", " + OnlineSearchTexts.AddToWishlist;
        view.WaitFor(() => view.HasText("Нет источника") &&
            view.Controls<Button>().Any(button => AutomationProperties.GetName(button) == cardName));
        var button = view.Controls<Button>().Single(button => AutomationProperties.GetName(button) == cardName);
        var cardBounds = view.Shell.BoundsInWindow(view.Controls<TextBlock>().Single(t => t.Text == "Нет источника"));
        DesignControlTests.Tap(view.Shell.Window, new Point(cardBounds.Left + 2, cardBounds.Top + 2));
        Assert.That(await rig.Wishlist.ListAsync(), Is.Empty);
        var bounds = view.Shell.BoundsInWindow(button);
        DesignControlTests.Tap(view.Shell.Window, new Point(bounds.Right - 2, bounds.Top + 2));
        view.WaitFor(() => rig.Wishlist.ListAsync().GetAwaiter().GetResult().Count == 1);
        var items = await rig.Wishlist.ListAsync();
        Assert.That(items.Single().Edition?.Id, Is.EqualTo(edition.Id));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [AvaloniaTest]
    public async Task NetworkArtistKeepsTheYouTubeHeaderAndShowsThePageReleasesOnceAsCards()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var fixture = DiscographyRig.SearchPage("radiohead-artist-page.json");
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), fixture);
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.ChannelPlaylists();
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCradiohead", "Radiohead"));

        view.WaitFor(() => view.HasText("Каталог по YouTube Music") && ReleaseCards(view).Contains("DiscographyRelease.MPREb_E7NpKw54NIT") && !Completing(view));
        Assert.That(view.Controls<ContentControl>().Any(c => c.Name == "NetworkArtistHeader"), Is.True);
        Assert.That(view.Controls<DiscographySection>(), Has.Count.EqualTo(1));
        Assert.That(view.Controls<Artwork>().Any(a => a.CornerRadius.TopLeft == 60), Is.True);
        // The six releases of the page and the two of the channel are cards.
        Assert.That(ReleaseCards(view), Has.Count.EqualTo(8));
    }

    private static List<string> ReleaseCards(Screen view) => view.Controls<Button>()
        .Select(b => b.Name).OfType<string>().Where(n => n.StartsWith("DiscographyRelease.", StringComparison.Ordinal)).ToList();

    private static string ArtistPageJson(params (string Id, string Title, string Subtitle)[] releases) => JsonSerializer.Serialize(new
    {
        contents = releases.Select(r => new
        {
            musicTwoRowItemRenderer = new
            {
                title = new { runs = new[] { new { text = r.Title, navigationEndpoint = new { browseEndpoint = new { browseId = r.Id } } } } },
                subtitle = new { runs = new[] { new { text = r.Subtitle } } },
            },
        }),
    });

    [AvaloniaTest]
    public async Task MusicBrainz503ShowsTheYouTubeMusicCatalogWithALineAndRetry()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("radiohead-artist-page.json"));
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.ServiceUnavailable);
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCradiohead", "Radiohead"));

        view.WaitFor(() => view.HasText("MusicBrainz недоступен, показан каталог YouTube Music"));
        view.WaitFor(() => ReleaseCards(view).Count == 6);
        Assert.Multiple(() =>
        {
            Assert.That(view.HasButton("Повторить"), Is.True);
            Assert.That(view.HasText("Релизы не найдены"), Is.False);
            Assert.That(view.HasText("Нет сети"), Is.False);
            Assert.That(view.Controls<TextBlock>().Any(t => t.Text?.Contains('—') == true || t.Text?.Contains('→') == true), Is.False);
        });

        // MusicBrainz is back and does not know the artist: the line goes, the catalog stays.
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        view.Click("Повторить");
        view.WaitFor(() => view.HasText("Каталог по YouTube Music") && !view.HasText("MusicBrainz недоступен") && !Completing(view));
        Assert.That(ReleaseCards(view), Has.Count.EqualTo(6));
    }

    [AvaloniaTest]
    public async Task CatalogCardsDecodeTheirOwnThumbnailsAndReuseTheCache()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), """
            {"contents":[{"musicTwoRowItemRenderer":{
              "title":{"runs":[{"text":"Red Alert"}]},"browseId":"MPREb_red",
              "thumbnailRenderer":{"musicThumbnailRenderer":{"thumbnail":{"thumbnails":[
                {"url":"https://lh3.googleusercontent.com/red","width":512},
                {"url":"https://lh3.googleusercontent.com/tiny","width":64},
                {"url":"https://invalid.example/other","width":800}]}}}}}]}
            """);
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UCdessar","title":"Dessar"}]}"""]
            : ["""
                {"entries":[{"id":"OLAK5uyRed","title":"Red Alert","thumbnail":"https://lh3.googleusercontent.com/alias"},
                            {"id":"OLAK5uyBlue","title":"Blue","thumbnails":[{"url":"https://lh3.googleusercontent.com/blue"}]}]}
                """];
        rig.Metadata.Network.Route(u => u.Host == "lh3.googleusercontent.com", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))),
        });
        for (var visit = 0; visit < 2; visit++)
        {
            await using var view = new Screen(rig);
            view.Shell.Window.Height = 1200;
            view.Shell.Window.Width = 430;
            view.Shell.Navigator.Open(new NetworkArtistRef("UCdessar", "Dessar"));
            view.WaitFor(() => ReleaseCards(view).Count == 2);
            ShellHarness.RunUntil(() => view.Controls<MediaCard>().Count(c => c.Name?.StartsWith("DiscographyRelease.") == true &&
                c.GetVisualDescendants().OfType<Artwork>().Single().Source is not null) == 2);
            var card = view.Controls<MediaCard>().Single(c => c.Name == "DiscographyRelease.MPREb_red");
            var cover = view.Shell.BoundsInWindow(card.GetVisualDescendants().OfType<Artwork>().Single());
            var label = view.Shell.BoundsInWindow(card.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Red Alert"));
            var bounds = view.Shell.BoundsInWindow(card);
            Assert.Multiple(() =>
            {
                Assert.That(cover.Left, Is.EqualTo(bounds.Left).Within(1));
                Assert.That(cover.Right, Is.EqualTo(bounds.Right).Within(1));
                Assert.That(cover.Height, Is.EqualTo(cover.Width).Within(1));
                Assert.That(label.Left, Is.EqualTo(cover.Left + 10).Within(1), "the text keeps off the edge of the plate");
                Assert.That(rig.Metadata.Network.Requests.Where(r => r.Uri.Host == "lh3.googleusercontent.com").Select(r => r.Uri.AbsolutePath),
                    Is.EquivalentTo(new[] { "/red", "/blue" }));
            });
        }
    }

    [AvaloniaTest]
    public async Task AFlatChannelEntryWithoutArtworkLoadsTheFirstPlaylistThumbnailOnce()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        const string playlist = "OLAK5uy_ls-Jp267iVcWv1PI-C0Nlz-9r004aXwYQ";
        var playlistReads = 0;
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Metadata.Network.Route(FakeWeb.Path("/youtubei/v1/browse"), request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!body.Contains("VL" + playlist, StringComparison.Ordinal))
                return FakeWeb.JsonAnswer("{}");
            Interlocked.Increment(ref playlistReads);
            return FakeWeb.JsonAnswer(DiscographyRig.Read("yt-moon-music-browse.json"));
        });
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UCDPM_n1atn2ijUwHd0NNRQw","title":"Coldplay"}]}"""]
            : [DiscographyRig.Read("yt-coldplay-releases.json")];
        rig.Metadata.Network.Route(u => u.Host == "i.ytimg.com", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(CoverFixtures.Image(480, 360)),
        });

        for (var visit = 0; visit < 2; visit++)
        {
            await using var view = new Screen(rig);
            view.Shell.Navigator.Open(new NetworkArtistRef("UCDPM_n1atn2ijUwHd0NNRQw", "Coldplay"));
            view.WaitFor(() => view.Controls<MediaCard>().Any(c => c.Name == "DiscographyRelease." + playlist &&
                c.GetVisualDescendants().OfType<Artwork>().Single().Source is not null));
            Assert.That(playlistReads, Is.EqualTo(1));
            Assert.That(rig.Metadata.Network.Requests.Where(r => r.Uri.Host == "i.ytimg.com").Select(r => r.Uri.AbsoluteUri),
                Is.EqualTo(new[] { "https://i.ytimg.com/vi/caiHvJbLC-w/hqdefault.jpg" }));
        }
    }

    [TestCase("https://i.ytimg.com/vi/caiHvJbLC-w/hqdefault.jpg?sqp=x&rs=y", "https://i.ytimg.com/vi/caiHvJbLC-w/hqdefault.jpg")]
    [TestCase("https://lh3.googleusercontent.com/cover?sqp=x", null)]
    [TestCase("https://invalid.example/vi/caiHvJbLC-w/hqdefault.jpg?sqp=x", null)]
    [TestCase("http://i.ytimg.com/vi/caiHvJbLC-w/hqdefault.jpg?sqp=x", null)]
    public void OnlyYouTubeVideoThumbnailsDropQueryParameters(string address, string? expected)
    {
        using var entry = JsonDocument.Parse($$"""{"thumbnail":"{{address}}"}""");
        Assert.That(YouTubeArtistPage.ReleaseThumbnail(entry.RootElement), Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public async Task ArtistUnknownToMusicBrainzShowsTheSixReleasesOfYouTubeMusic()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("radiohead-artist-page.json"));
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCradiohead", "Radiohead"));

        view.WaitFor(() => ReleaseCards(view).Count == 6);
        Assert.That(view.HasText("Релизы не найдены"), Is.False);
        Assert.That(view.HasText("MusicBrainz недоступен"), Is.False);
    }

    [AvaloniaTest]
    public async Task EmptyCatalogsSayNoReleasesWithTheServiceThatDidNotAnswer()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), ArtistPageJson());
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.ServiceUnavailable);
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCdessar", "Dessar"));

        view.WaitFor(() => view.HasText("Релизы не найдены"));
        Assert.That(view.Controls<TextBlock>().Single(t => t.Name == "DiscographyEmptyReason").Text, Is.EqualTo("MusicBrainz недоступен"));
        Assert.That(view.HasButton("Повторить"), Is.True);
        Assert.That(ReleaseCards(view), Is.Empty);
    }

    [AvaloniaTest]
    public async Task MusicBrainzSwitchedOffSaysSoBesideTheCatalogAndEnablesIt()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("radiohead-artist-page.json"));
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        rig.Metadata.Services.SetEnabled(Core.Metadata.Outbound.OutboundProvider.MusicBrainz, false);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCradiohead", "Radiohead"));

        view.WaitFor(() => view.HasText("MusicBrainz выключен в настройках, показан каталог YouTube Music") && ReleaseCards(view).Count == 6);
        Assert.That(rig.Metadata.Network.Requests.Any(r => r.IsMusicBrainz), Is.False);
        view.Click("Включить");

        view.WaitFor(() => view.HasText("Каталог по YouTube Music") && !view.HasText("MusicBrainz выключен"));
        Assert.That(rig.Metadata.Services.IsEnabled(Core.Metadata.Outbound.OutboundProvider.MusicBrainz), Is.True);
        Assert.That(ReleaseCards(view), Has.Count.EqualTo(6));
    }

    [AvaloniaTest]
    public async Task MusicBrainzAndYouTubeMusicThatDoNotAnswerAreNamedOnTheEmptyPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/youtubei/v1/browse"), HttpStatusCode.InternalServerError);
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.ServiceUnavailable);
        rig.Runtime.Reply = _ => [];
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCdessar", "Dessar"));

        view.WaitFor(() => view.HasText("Релизы не найдены"));
        Assert.That(view.Controls<TextBlock>().Single(t => t.Name == "DiscographyEmptyReason").Text,
            Is.EqualTo("MusicBrainz и YouTube Music недоступны"));
        Assert.That(view.HasText("Нет сети"), Is.False);

        // Both answer again: «Повторить» reads the page anew and shows its releases.
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("radiohead-artist-page.json"));
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        view.Click("Повторить");
        view.WaitFor(() => ReleaseCards(view).Count == 6 && !view.HasText("Релизы не найдены"));
    }

    [AvaloniaTest]
    public async Task ADownloadMadeFromTheChannelPlaylistStaysOnTheCardOfThePageRelease()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), ArtistPageJson(("MPREb_red", "Red Alert", "2024")));
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UCdessar","title":"Dessar"}]}"""]
            : ["""{"entries":[{"id":"OLAK5uyRed","title":"Red Alert"}]}"""];
        // The album was queued from the channel catalog before the page gave the release.
        var edition = Edition(2, "OLAK5uyRed", "Red Alert", "OLAK5uyRed") with { Artist = "Dessar", Types = ReleaseTypes.None, ArtistMbid = null };
        await rig.Downloads.StartAsync(new("Dessar"), null, [Prepare(edition, Copy(edition, "copy"))], false, true);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCdessar", "Dessar"));

        Button Card() => view.Controls<Button>().Single(b => b.Name == "DiscographyRelease.MPREb_red");
        view.WaitFor(() => ReleaseCards(view).Count == 1 && AutomationProperties.GetName(Card())?.Contains("в очереди") == true);

        view.Click("Выбрать");
        view.Shell.Click(Card());
        Assert.That(AutomationProperties.GetName(Card()), Does.Not.Contain("Выбрано"));
    }

    private static bool Completing(Screen view) => view.Controls<TextBlock>().Any(t => t.Name == "DiscographyCompleting");

    [AvaloniaTest]
    public async Task ReleasesOfThePageAreCardsWhileMusicBrainzIsAskedAndKeepTheirPlaceWhenItAnswers()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var releases = Enumerable.Range(1, 12).Select(i => ($"MPREb_{i:00}", $"Album {i:00}", (2000 + i).ToString())).ToArray();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), ArtistPageJson(releases));
        using var answer = new ManualResetEventSlim();
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/release-group"), _ =>
        {
            answer.Wait(TimeSpan.FromSeconds(60));
            // MusicBrainz knows most of the albums of the page and eight newer ones; it does not know two of them.
            var groups = releases.Skip(2).Select((r, i) => $$"""{"id":"mb-{{i + 3:00}}","title":"{{r.Item2}}","primary-type":"Album","first-release-date":"{{r.Item3}}-05-01"}""")
                .Concat(Enumerable.Range(1, 8).Select(i => $$"""{"id":"new-{{i}}","title":"New {{i}}","primary-type":"Album","first-release-date":"2030"}"""));
            return FakeWeb.JsonAnswer($$"""{"release-group-count":18,"release-groups":[{{string.Join(',', groups)}}]}""");
        });
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        var artist = new DiscographyArtist("Dessar", NetworkId: "UCdessar");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);
        Button card;
        double top;
        try
        {
            view.Shell.Navigator.Open(new NetworkArtistRef("UCdessar", "Dessar"));
            view.WaitFor(() => ReleaseCards(view).Count == 12 && Completing(view));
            Assert.That(view.Controls<Skeleton>(), Is.Empty);
            Assert.That(ReleaseCards(view)[0], Is.EqualTo("DiscographyRelease.MPREb_12"), "the newest release is first");

            view.Click("Выбрать");
            card = view.Controls<Button>().Single(b => b.Name == "DiscographyRelease.MPREb_07");
            card.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Scroll().Offset = new Vector(0, 500);
            view.Shell.Pump();
            Assert.That(AutomationProperties.GetName(card), Does.Contain("Выбрано"));
            card = view.Controls<Button>().Where(b => b.Name?.StartsWith("DiscographyRelease.", StringComparison.Ordinal) == true)
                .OrderBy(b => TopOf(b) < 0).ThenBy(TopOf).First();
            top = TopOf(card);
        }
        finally
        {
            answer.Set();
        }

        view.WaitFor(() => ReleaseCards(view).Count == 20 && !Completing(view));
        view.Shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(ReleaseCards(view), Is.SupersetOf(new[] { "DiscographyRelease.MPREb_01", "DiscographyRelease.MPREb_02", "DiscographyRelease.new-8" }),
                "the albums MusicBrainz does not know stay");
            Assert.That(view.Controls<Button>(), Does.Contain(card), "the card stays, so its cover does not blink");
            Assert.That(TopOf(card), Is.EqualTo(top).Within(1), "the releases do not move under the finger");
            Assert.That(AutomationProperties.GetName(view.Controls<Button>().Single(b => b.Name == "DiscographyRelease.MPREb_07")), Does.Contain("Выбрано"));
            Assert.That(view.HasText("Выбрано 1 ·"), Is.True);
        });

        view.Click("Готово");
        view.Controls<Button>().Single(b => b.Name == "DiscographyRelease.MPREb_07").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        view.WaitFor(() => rig.Metadata.Network.Requests.Any(r => r.Uri.AbsolutePath == "/ws/2/release" && r.Uri.Query.Contains("release-group=mb-07", StringComparison.Ordinal)));

        ScrollViewer Scroll() => view.Controls<DiscographySection>().Single().FindAncestorOfType<ScrollViewer>()!;
        double TopOf(Control control) => control.TranslatePoint(default, Scroll())!.Value.Y;
    }

    [AvaloniaTest]
    public async Task TheGridStaysInItsPlaceWhenMusicBrainzAnswersOrFails([Values] bool answers)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), ArtistPageJson(("MPREb_1", "Red Alert", "2022"), ("MPREb_2", "Biser", "2009"), ("MPREb_3", "Очень длинное название альбома для проверки", "2015"), ("MPREb_4", "Сингл", "Single")));
        using var answer = new ManualResetEventSlim();
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/release-group"), _ =>
        {
            answer.Wait(TimeSpan.FromSeconds(60));
            return !answers ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : FakeWeb.JsonAnswer("""{"release-group-count":2,"release-groups":[{"id":"mb-1","title":"Red Alert","primary-type":"Album","first-release-date":"2022"},{"id":"mb-2","title":"Новый альбом","primary-type":"Album","first-release-date":"2024"}]}""");
        });
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal) ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        var artist = new DiscographyArtist("Dessar", NetworkId: "UCdessar");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCdessar", "Dessar"));
        view.WaitFor(() => Completing(view));
        var before = GridTop();
        Assert.That(view.HasButton("Скачать все недостающие альбомы"), Is.False, "it is pale until MusicBrainz answers");
        answer.Set();
        view.WaitFor(() => ReleaseCards(view).Count == 4 && !Completing(view) && view.HasButton("Скачать все недостающие альбомы") == answers);
        view.Shell.Pump();

        // Without MusicBrainz the button for its albums goes; nothing else above the releases changes its height.
        Assert.That(GridTop(), answers ? Is.EqualTo(before).Within(1) : Is.EqualTo(before).Within(56).And.LessThanOrEqualTo(before));

        double GridTop() => view.Controls<AdaptiveGridPanel>().Single(g => g.Name == "DiscographyReleases").TranslatePoint(default, view.Shell.Window)!.Value.Y;
    }

    [AvaloniaTest]
    public async Task TheReleasesOfThePageStayUntilTheOwnerChoosesTheArtist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), ArtistPageJson(("MPREb_other", "Unplugged", "1994")));
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        // MusicBrainz takes its time, so the page shows its own release before the choice.
        var artists = DiscographyRig.Read("artist-nirvana.json");
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/artist"), _ =>
        {
            Thread.Sleep(600);
            return FakeWeb.JsonAnswer(artists);
        });
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCnirvana", "Nirvana"));

        view.WaitFor(() => view.Sheet?.Name == "DiscographyArtistChoice");
        view.Shell.Shell.HandleBack();
        view.WaitFor(() => view.Sheet is null);
        Assert.That(ReleaseCards(view), Is.EqualTo(new[] { "DiscographyRelease.MPREb_other" }));
        view.Click("Выбрать исполнителя");
        view.WaitFor(() => view.Sheet?.Name == "DiscographyArtistChoice");
        view.Shell.Click(view.Sheet!.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b)?.Contains("США", StringComparison.Ordinal) == true));
        view.WaitFor(() => ReleaseCards(view).Count == 3);
    }

    [AvaloniaTest]
    public async Task ARetryLeftForAReleaseStartsAgainOnReturn()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), ArtistPageJson(("MPREb_red", "Red Alert", "2024")));
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.ServiceUnavailable);
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCdessar", "Dessar"));
        view.WaitFor(() => view.HasText("MusicBrainz недоступен") && ReleaseCards(view).Count == 1);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var answer = new ManualResetEventSlim();
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/artist"), _ =>
        {
            entered.TrySetResult();
            answer.Wait(TimeSpan.FromSeconds(15));
            return FakeWeb.JsonAnswer("""{"artists":[]}""");
        });
        try
        {
            view.Click("Повторить");
            view.WaitFor(() => entered.Task.IsCompleted && Completing(view));
            // The owner opens a release while the retry waits: the artist page leaves the tree when the transition ends.
            var section = view.Controls<DiscographySection>().Single();
            view.Shell.Click(view.Controls<Button>().Single(b => b.Name == "DiscographyRelease.MPREb_red"));
            view.WaitFor(() =>
            {
                ShellHarness.Wait(TimeSpan.FromMilliseconds(35));
                return !section.IsAttachedToVisualTree();
            });
        }
        finally
        {
            answer.Set();
        }
        view.Shell.Shell.HandleBack();

        view.WaitFor(() => view.HasText("Каталог по YouTube Music") && !Completing(view));
        Assert.That(view.HasText("MusicBrainz недоступен"), Is.False);
        Assert.That(ReleaseCards(view), Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ReleasesMusicBrainzDoesNotKnowStandInTheirCategoryWithTheirSource()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"),
            ArtistPageJson(("MPREb_bleach", "Bleach", "1989"), ("MPREb_sliver", "Sliver", "Single")));
        rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release-group",
            """{"release-group-count":2,"release-groups":[{"id":"one","title":"Bleach","primary-type":"Album"},{"id":"two","title":"Nevermind","primary-type":"Album"}]}""");
        var artist = new DiscographyArtist("Nirvana", NetworkId: "UCnirvana");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCnirvana", "Nirvana"));

        view.WaitFor(() => ReleaseCards(view).Count == 2 && view.HasButton("Синглы 1"));
        Assert.That(view.HasText("YouTube Music"), Is.False);
        view.Click("Синглы 1");
        view.WaitFor(() => ReleaseCards(view).Contains("DiscographyRelease.MPREb_sliver"));
        Assert.That(ReleaseCards(view), Has.Count.EqualTo(3));
        Assert.That(view.Controls<TextBlock>().Where(t => t.Name == "DiscographySources").Select(t => t.Text), Is.EqualTo(new[] { "YouTube Music" }));
    }

    [AvaloniaTest]
    public async Task ARecordingOwnedThroughAnotherReleaseMarksItsSingleAndKeepsItOutOfTheSelection()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var release = Edition(1, "raindrops", "Raindrops", "raindrops");
        var single = release with { Id = "single", GroupId = "single", Title = "Waiting on You", Types = ReleaseTypes.Single,
            Tracks = [release.Tracks[0] with { Title = "Waiting on You" }] };
        release = release with { Tracks = single.Tracks };
        var other = Edition(1, "other", "Other single", "other") with { Types = ReleaseTypes.Single };
        CatalogFixture(rig, [single, other]);
        var artist = new DiscographyArtist(release.Artist, NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana, Types: ReleaseTypes.Single));
        await rig.SeedAlbumAsync(release, 1);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => view.Controls<CollectionMark>().Count == 1 && view.HasText("MP3 320"));

        view.Click("Выбрать");
        view.Click("Выбрать недостающее");
        view.WaitFor(() => view.HasText("Выбрано 1 · ~"));
        var owned = view.Controls<Button>().Single(b => b.Name == "DiscographyRelease.single");
        var format = owned.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "MP3 320");
        Assert.Multiple(() =>
        {
            Assert.That(AutomationProperties.GetName(owned), Does.Contain("есть в коллекции").And.Not.Contain("Выбрано"));
            Assert.That(owned.GetVisualDescendants().OfType<PmIcon>().Count(icon => icon.Text == Icons.DownloadDone && icon.IsEffectivelyVisible), Is.EqualTo(1));
            Assert.That(owned.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("есть", StringComparison.Ordinal) == true), Is.False);
            Assert.That(format.Foreground, Is.EqualTo(format.FindResource(format.ActualThemeVariant, "Text.Secondary")));
        });
        Assert.That(view.Controls<Border>().Single(c => c.Name == "DiscographySelectionBar").GetVisualDescendants()
            .OfType<Button>().Any(b => b.Name == "DiscographyConfirmSelection"), Is.True);
    }

    [AvaloniaTest]
    public async Task AnotherArtistOverridesTheArtistChosenInSearch()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        var artist = new DiscographyArtist("Nirvana", NetworkId: "UCnirvana");
        var model = new DiscographyViewModel(artist, rig.Store, rig.Catalog, rig.Downloads, rig.Work.Store,
            NullLogger<DiscographyViewModel>.Instance, presetMbid: CatalogTests.Nirvana);
        await model.LoadAsync();
        Assert.That(model.Catalog?.ArtistMbid, Is.EqualTo(CatalogTests.Nirvana));
        await model.LoadAsync(chooseAgain: true);
        await model.ChooseArtistAsync(model.Catalog!.Choices.Single(c => c.Artist.Id == CatalogTests.BritishNirvana));

        Assert.That(model.Catalog?.ArtistMbid, Is.EqualTo(CatalogTests.BritishNirvana));
        Assert.That((await rig.Store.OptionsAsync(artist)).ArtistMbid, Is.EqualTo(CatalogTests.BritishNirvana));
    }

    [AvaloniaTest]
    public async Task ArtistChoiceSheetShowsBothNamesAndTheirDisambiguation()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        await using var view = new Screen(rig);

        Assert.That(view.Shell.Navigator.Open(new NetworkArtistRef("UCnirvana", "Nirvana")), Is.True);
        view.WaitFor(() => view.Sheet?.Name == "DiscographyArtistChoice");
        Assert.Multiple(() =>
        {
            Assert.That(view.HasText("группа · США · 1987–1994"), Is.True);
            Assert.That(view.HasText("группа · Великобритания · 1965–1971"), Is.True);
            Assert.That(view.Sheet!.GetVisualDescendants().OfType<Artwork>(), Has.Exactly(4).Items);
        });
        view.Shell.Click(view.Sheet!.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b)?.Contains("США", StringComparison.Ordinal) == true));
        view.WaitFor(() => view.HasButton("Скачать все недостающие альбомы"));
        Assert.That(view.Sheet, Is.Null);
    }

    [AvaloniaTest]
    public async Task LoadingAndOfflineCatalogHaveDistinctStates()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/artist"), _ =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The view did not release the request.");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        await using var view = new Screen(rig);

        try
        {
            view.Shell.Navigator.Open(new NetworkArtistRef("UCunknown", "Unknown"));
            view.WaitFor(() => entered.Task.IsCompleted && view.Controls<Skeleton>().Any(s => s.Name == "DiscographyLoading"));
            // The phone loses the network while MusicBrainz is asked: no catalog answers, and the page says why.
            rig.Work.Network.IsConnected = false;
        }
        finally
        {
            release.Set();
        }
        view.WaitFor(() => view.HasText("Нет сети") && view.HasButton("Повторить"));
        Assert.That(view.Controls<Skeleton>().Any(s => s.Name == "DiscographyLoading"), Is.False);
    }

    [AvaloniaTest]
    public async Task SelectionSkipsFiveCompleteAndOneReviewAndBackNeverCreatesDownloads()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var albums = Enumerable.Range(1, 14).Select(i => Edition(3, $"edition-{i}", $"Album {i:D2}", $"group-{i}")).ToList();
        CatalogFixture(rig, albums);
        var target = new DiscographyArtist("Radiohead", NetworkId: "UCradiohead");
        await rig.Store.SaveOptionsAsync(target, new(CatalogTests.Nirvana));
        foreach (var album in albums.Take(5))
            await rig.SeedAlbumAsync(album, 3);
        await rig.SeedAlbumAsync(albums[5], 2);
        await rig.SeedAlbumAsync(albums[6], 2, tagged: false);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef(target.NetworkId!, target.Name));

        view.WaitFor(() => view.HasText("Проверьте издание") && view.HasText("2 из 3"));
        Assert.That(view.HasText("MP3 320"), Is.True);
        // The action appears when the presence of every album is read, a moment after the marks.
        view.WaitFor(() => view.HasButton("Скачать все недостающие альбомы"));
        view.Click("Скачать все недостающие альбомы");
        view.WaitFor(() => view.HasText("Выбрано 8 · ~"));
        Assert.Multiple(() =>
        {
            Assert.That(view.HasText("Только недостающие треки"), Is.True);
            Assert.That(view.HasText("свободно"), Is.True);
        });
        view.Shell.Click("DiscographyRelease.group-1");
        Assert.That(view.Shell.Snackbars.Current?.Text, Is.EqualTo("Уже в коллекции"));

        view.Shell.Shell.HandleBack();
        view.WaitFor(() => view.HasButton("Скачать все недостающие альбомы"));
        Assert.That(view.Controls<StackPanel>().Any(p => p.Name == "DiscographySelectionBar"), Is.False);
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task CompleteArtistStillHasTheSelectAction()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var album = Edition(3);
        CatalogFixture(rig, [album]);
        await rig.Store.SaveOptionsAsync(new("Radiohead", NetworkId: "UCradiohead"), new(CatalogTests.Nirvana));
        await rig.SeedAlbumAsync(album, 3);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new NetworkArtistRef("UCradiohead", "Radiohead"));

        view.WaitFor(() => view.HasText("MP3 320"));
        Assert.That(view.HasButton("Скачать все недостающие альбомы"), Is.False);
        Assert.That(view.HasButton("Выбрать"), Is.True);
    }

    [AvaloniaTest]
    public async Task ConfirmationRestoresTheSelectionAfterTheCandidatePickerAndShowsShortfall()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var edition = Edition(3);
        var prepared = Prepare(edition,
            Copy(edition, "first", officiality: 1), Copy(edition, "second", officiality: 0.8, format: new("mp3", 320)));
        var info = new CatalogRelease(edition.GroupId, edition.Title, ReleaseTypes.Album);
        var confirm = new DiscographyConfirmationModel(new(edition.Artist), CatalogTests.Nirvana, [new(info, edition, false, prepared)],
            rig.Catalog, rig.Downloads, false, NullLogger<DiscographyConfirmationModel>.Instance);
        var host = view.Shell.View.GetVisualDescendants().OfType<SheetHost>().First();
        host.Show(DiscographyConfirmation.Create(host, confirm, view.Shell.Navigator, () => { }));
        var cardName = edition.Title + ", YouTube Music · Opus 160 · 3/3";
        view.WaitFor(() => view.Controls<MediaCard>().Any(card => AutomationProperties.GetName(card) == cardName));
        Assert.That(view.Controls<SettingsRow>().Single(t => t.Name == "DiscographyWifiOnly").IsOn, Is.True);

        var card = view.Controls<MediaCard>().Single(card => AutomationProperties.GetName(card) == cardName);
        var bounds = view.Shell.BoundsInWindow(card);
        DesignControlTests.Tap(view.Shell.Window, new Point(bounds.Right - 2, bounds.Bottom - 2));
        view.WaitFor(() => view.HasText("Длительности совпали · 3/3"));
        var chooser = view.Sheet!;
        var option = chooser.GetVisualDescendants().OfType<Button>().Single(b => b.Content is StackPanel p &&
            p.Children.OfType<TextBlock>().Any(t => t.Text?.Contains("mp3 320", StringComparison.OrdinalIgnoreCase) == true));
        rig.Work.Files.Free = _ => prepared.Estimate;
        view.Shell.Click(option);
        view.WaitFor(() => view.HasText(DiscographyText.Shortage(prepared.Estimate)));
        Assert.Multiple(() =>
        {
            Assert.That(view.Sheet?.Name, Is.EqualTo("DiscographyConfirmation"));
            Assert.That(confirm.Rows[0].Prepared?.Selected, Is.EqualTo(1));
            Assert.That(view.Sheet!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DiscographyStart").IsEnabled, Is.False);
            Assert.That(view.HasButton("Освободить место"), Is.True);
            Assert.That(view.HasButton("Изменить выбор"), Is.True);
        });
        view.Click("Изменить выбор");
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task ConfirmationShowsExactSelectionShortfallAndSkipsUnavailableEditions()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var original = Edition(1);
        var large = original with { Tracks = [original.Tracks[0] with { DurationMs = 250_000_000 }] };
        var prepared = Prepare(large, Copy(large, "large"));
        var model = new DiscographyConfirmationModel(new(large.Artist), CatalogTests.Nirvana,
            [new(new(large.GroupId, large.Title, ReleaseTypes.Album), large, false, prepared),
             new(new("absent", "Unavailable", ReleaseTypes.Album), null, false)],
            rig.Catalog, rig.Downloads, false, NullLogger<DiscographyConfirmationModel>.Instance);
        var host = view.Shell.View.GetVisualDescendants().OfType<SheetHost>().First();
        rig.Work.Files.Free = _ => 3_800_000_000L;
        host.Show(DiscographyConfirmation.Create(host, model, view.Shell.Navigator, () => { }));
        view.WaitFor(() => view.HasText("Не хватает ~1,2 ГБ") && view.HasText("Будет пропущено · издание недоступно"));
        Assert.That(model.CanStart, Is.False);

        rig.Work.Files.Free = _ => 6_000_000_000L;
        Assert.That(model.CanStart, Is.True);
        Assert.That(await model.StartAsync(), Is.True);
        Assert.That((await rig.Work.Store.GetAllAsync()).Count(j => j.Kind == DownloadKind.Album), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task StartingTheConfirmationCreatesTheJobOnceWithTheSelectedWiFiRule()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var edition = Edition(3);
        var prepared = Prepare(edition, Copy(edition, "first"));
        var model = new DiscographyConfirmationModel(new(edition.Artist), CatalogTests.Nirvana,
            [new(new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition, false, prepared)],
            rig.Catalog, rig.Downloads, false, NullLogger<DiscographyConfirmationModel>.Instance);
        var host = view.Shell.View.GetVisualDescendants().OfType<SheetHost>().First();
        host.Show(DiscographyConfirmation.Create(host, model, view.Shell.Navigator, () => { }));
        view.WaitFor(() => view.Controls<Button>().Any(b => b.Name == "DiscographyStart"));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);

        view.Shell.Click("DiscographyWifiOnlySwitch");
        view.Shell.Click("DiscographyStart");
        view.WaitFor(() => view.Sheet is null);

        var tree = await rig.Work.Store.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tree, Has.Count.EqualTo(5));
            Assert.That(tree[0].Kind, Is.EqualTo(DownloadKind.Discography));
            Assert.That(tree.All(j => !j.WifiOnly), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task HiddenTracksOfANetworkAlbumNeitherPlayNorQueueNorDownload()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(3);
        CatalogFixture(rig, [edition]);
        await rig.SeedAlbumAsync(edition, 2);
        await rig.Work.Library.Commands.HideTracksAsync([1, 2]);
        // The second one lost its file: a library restored without its audio.
        await rig.Work.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=(SELECT file_id FROM track_file WHERE track_id=2)"));
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(new DiscographyAlbumRef(new(edition.Artist), new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition.ArtistMbid));
        view.WaitFor(() => view.HasButton("Скачать недостающие треки (1)"));

        foreach (var position in new[] { 1, 2 })
        {
            var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack." + position);
            Assert.That((row.Model.Subtitle, row.Opacity), Is.EqualTo(("Скрыт", .5)));
            Assert.That(AutomationProperties.GetName(row), Does.EndWith(" · Скрыт"));
            row.BringIntoView();
            view.Shell.Pump();
            view.Shell.Click(row.GetVisualDescendants().OfType<ItemSurface>().Single());
            view.WaitFor(() => view.Sheet is not null && view.HasText("Скрыт"));
            Assert.That(view.HasText("Играть следующим") || view.HasText("В конец очереди") || view.HasText("Скачать трек"), Is.False);
            view.Shell.Shell.HandleBack();
            view.WaitFor(() => view.Sheet is null);
        }

        Assert.That(view.Shell.Playback.Calls, Is.Empty);
        Assert.That(RowActions.Of(AutomationProperties.GetAutomationId(view.Controls<TrackRow>().First().GetVisualDescendants().OfType<ItemSurface>().Single())), Is.Empty);
    }

    [AvaloniaTest]
    public async Task AlbumPageShowsTheEditionAndMarksEveryTrackAndOpensConfirmation()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition();
        CatalogFixture(rig, [edition]);
        await rig.SeedAlbumAsync(edition, 9);
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new DiscographyAlbumRef(new(edition.Artist), new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition.ArtistMbid));
        view.WaitFor(() => view.HasButton("Скачать недостающие треки (3)"));

        // Move the cover out of the way so the window includes the last track as well as the first.
        var scroll = view.Controls<TrackRow>().Single(row => row.Name == "EditionTrack.1").FindAncestorOfType<ScrollViewer>()!;
        scroll.Offset = new Vector(0, 220);
        view.WaitFor(() => view.Controls<TrackRow>().Any(row => row.Name == "EditionTrack.12"));
        var rows = view.Controls<TrackRow>().Where(row => row.Name?.StartsWith("EditionTrack.", StringComparison.Ordinal) == true).ToArray();
        var downloaded = rows.Single(row => row.Name == "EditionTrack.1");
        var missing = rows.Single(row => row.Name == "EditionTrack.10");
        var icon = downloaded.GetVisualDescendants().OfType<PmIcon>().Single(i => i.Text == Icons.DownloadDone);
        var bounds = view.Shell.BoundsInWindow(icon);
        Rect Duration(TrackRow row) => view.Shell.BoundsInWindow(row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TrackDuration"));
        Assert.Multiple(() =>
        {
            Assert.That(view.HasText("Издание: 1997 · 12 треков"), Is.True);
            Assert.That(rows, Has.Length.EqualTo(12));
            Assert.That(rows.Count(row => AutomationProperties.GetName(row)?.EndsWith(" · есть в коллекции", StringComparison.Ordinal) == true), Is.EqualTo(9));
            Assert.That(rows.SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()).Any(t => t.Text == "есть"), Is.False);
            Assert.That(rows.SelectMany(row => row.GetVisualDescendants().OfType<PmIcon>()).Count(i => i.Text == Icons.DownloadDone && i.IsEffectivelyVisible), Is.EqualTo(9));
            Assert.That(AutomationProperties.GetName(downloaded.GetVisualDescendants().OfType<ItemSurface>().Single()), Does.Contain("есть в коллекции"));
            Assert.That(AutomationProperties.GetName(missing.GetVisualDescendants().OfType<ItemSurface>().Single()), Does.Not.Contain("есть в коллекции"));
            Assert.That(icon.FontSize, Is.EqualTo(20));
            Assert.That(bounds.Center.Y, Is.EqualTo(Duration(downloaded).Center.Y).Within(2));
            Assert.That(bounds.Right, Is.LessThanOrEqualTo(Duration(downloaded).Left));
            Assert.That(Duration(downloaded).Right, Is.EqualTo(Duration(missing).Right).Within(2));
            // «нет» stands in the middle of the row, level with the time.
            Assert.That(view.Shell.BoundsInWindow(missing.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "нет")).Center.Y,
                Is.EqualTo(Duration(missing).Center.Y).Within(2));
        });
        view.Click("Скачать недостающие треки (3)");
        view.WaitFor(() => view.Sheet?.Name == "DiscographyConfirmation");
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task DownloadsShowsTheResultInPlaceAndCancelAsksForAlbumCount()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(3);
        var id = (await rig.Downloads.StartAsync(new(edition.Artist), null, [Prepare(edition, Copy(edition, "candidate"))], false, false))!.Value;
        await using var view = new Screen(rig);
        view.Shell.OpenDownloads();
        await view.DownloadModel.RefreshAsync();
        view.WaitFor(() => view.Controls<Button>().Any(b => ShellHarness.IsNamed(b, "DownloadAction.Cancel." + id)));
        view.Shell.Click("DownloadAction.Cancel." + id);
        view.WaitFor(() => view.HasText("Отменить загрузку дискографии?"));
        Assert.That(view.HasText("Не скачано 1 альбом"), Is.True);
        view.Shell.Shell.HandleBack();

        await rig.Work.Coordinator.CancelAsync(id);
        var result = Edition(3, "missing");
        await rig.Downloads.StartAsync(new(result.Artist), null, [Prepare(result)], false, false);
        await view.DownloadModel.RefreshAsync();
        view.WaitFor(() => view.HasText("Скачано 0 из 1 · 1 не найден"));
        Assert.That(view.Sheet, Is.Null);
    }

    [TestCase(21, "найдена 21 копия")]
    [TestCase(22, "найдено 22 копии")]
    [TestCase(25, "найдено 25 копий")]
    public void WishlistUsesRussianPluralForms(int count, string expected)
    {
        var item = WishlistItem.ForEdition(Edition()) with { SearchState = WishlistSearchState.Found, CopyCount = count };
        Assert.That(DownloadsView.WishlistStatus(item, false, DateTimeOffset.UtcNow), Is.EqualTo(expected));
    }

    [Test]
    public void CandidateLabelUsesTheCopySource()
    {
        var edition = Edition(1);
        var copy = Copy(edition, "variant") with { Source = "Archive" };
        var candidate = DiscographyMatching.Rank(edition, [copy]).Single();
        Assert.That(DiscographyText.Source(candidate), Is.EqualTo("Archive · Opus 160 · 1/1"));
    }

    [AvaloniaTest]
    public async Task WishlistDisplaysSearchStatusAndSupportsUndoAndTheEmptyAction()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(Edition(2)));
        var item = (await rig.Wishlist.ListAsync()).Single();
        await rig.Wishlist.SaveSearchAsync(item.Id, WishlistSearchState.Found, 2);
        await using var view = new Screen(rig);

        view.Shell.OpenDownloads();
        view.Shell.Click("SegmentWishlist");
        view.WaitFor(() => view.HasText("найдено 2 копии") && view.HasButton("Скачать всё найденное"));
        Assert.That(view.HasText("из дискографии"), Is.True);
        view.Shell.Click("WishedMenu." + item.Id);
        view.WaitFor(() => view.Sheet is not null);
        var remove = view.Sheet!.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == OnlineSearchTexts.WishlistRemove);
        if (remove.Command is { } command)
            command.Execute(remove.CommandParameter);
        else
            view.Shell.Click(remove);

        view.WaitFor(() => view.HasText("Пока пусто") && view.HasButton("Найти музыку"));
        var undo = view.Shell.Snackbars.Current!;
        Assert.That(undo.Text, Is.EqualTo("Убрано"));
        view.Shell.Snackbars.Activate(undo);
        view.WaitFor(() => view.HasText("найдено 2 копии"));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [AvaloniaTest]
    public async Task CompletingAnAlbumOfUnknownEditionAsksForTheEdition_AndAKnownEditionOpensAtOnce()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition(3, id: "original");
        var deluxe = Edition(5, id: "deluxe", title: "OK Computer (Deluxe)") with { Date = "2009-03-24" };
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"), JsonSerializer.Serialize(new
        {
            release_group_count = 1,
            release_groups = new[] { new { id = original.GroupId, title = original.Title, primary_type = "Album", first_release_date = original.Date } },
        }).Replace('_', '-'));
        rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release", JsonSerializer.Serialize(new
        {
            releases = new[] { original, deluxe }.Select(e => new { id = e.Id, title = e.Title, date = e.Date, status = "Official", media = new[] { new
            {
                tracks = e.Tracks.Select(t => new { position = t.Number, title = t.Title, length = t.DurationMs, recording = new { id = t.RecordingMbid } }),
            } } }),
        }));
        await rig.SeedAlbumAsync(original, 2);
        DiscographyAlbumRef Completing(string? releaseMbid) =>
            new(new(original.Artist), new(original.GroupId, original.Title, ReleaseTypes.Album), original.ArtistMbid)
            {
                Completion = new PocketMusic.Core.Library.Health.AlbumCompletionTarget(1, original.Title, original.Artist, 1, original.ArtistMbid,
                    original.GroupId, releaseMbid, "local_scan", "mp3"),
            };

        await using (var view = new Screen(rig))
        {
            view.Shell.Navigator.Open(Completing(null));
            view.WaitFor(() => view.HasText("Выберите издание"));
            Assert.That(view.HasText("OK Computer (Deluxe) · 2009-03-24"), Is.True, "every edition is offered");
        }

        await using (var view = new Screen(rig))
        {
            view.Shell.Navigator.Open(Completing("deluxe"));
            view.WaitFor(() => view.Controls<TrackRow>().Any(r => r.Name == "EditionTrack.5"));
            Assert.That(view.HasText("Выберите издание"), Is.False, "the edition of the library's album opens without the question");
        }
    }

    [AvaloniaTest]
    public async Task CompletingAnAlbumOfUnknownEditionHoldsTheTracksUntilTheOwnerChoosesEvenTheOnlyEdition()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition(3, id: "original");
        RouteEditions(rig, original);
        await rig.SeedAlbumAsync(original, 2);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(Completing(original, null));

        // The only edition MusicBrainz lists may still not be the album's: it is asked, and nothing counts before the answer.
        view.WaitFor(() => view.HasText("Выберите издание"));
        Assert.That(view.Controls<TrackRow>().Any(r => r.Name?.StartsWith("EditionTrack.", StringComparison.Ordinal) == true), Is.False);
        view.Click("Назад");
        view.WaitFor(() => view.HasText("Какое издание у вашего альбома?"));
        Assert.Multiple(() =>
        {
            Assert.That(view.Controls<TrackRow>().Any(r => r.Name?.StartsWith("EditionTrack.", StringComparison.Ordinal) == true), Is.False,
                "dismissing the question leaves no tracklist to act on");
            Assert.That(view.Controls<Button>().Any(b => b.Name == "DownloadAlbum"), Is.False);
        });

        Press(view, "Выбрать издание");
        view.WaitFor(() => view.HasText("Выберите издание"));
        view.Shell.Click(view.Sheet!.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text?.StartsWith(original.Title + " · ", StringComparison.Ordinal) == true)));
        view.WaitFor(() => view.Controls<TrackRow>().Any(r => r.Name == "EditionTrack.3"));
        var missing = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.3");
        Assert.Multiple(() =>
        {
            Assert.That(missing.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "TrackRowInlineAction" && b.IsEffectivelyVisible
                && AutomationProperties.GetName(b) == "Скачать, " + original.Tracks[2].Title), Is.True, "the missing track has «Скачать» on its row");
            Assert.That(view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.1").GetVisualDescendants().OfType<Button>()
                .Any(b => b.Name == "TrackRowInlineAction" && b.IsEffectivelyVisible), Is.False, "a track of the library has none");
        });
    }

    [AvaloniaTest]
    public void TheAlbumRowKeepsTheTimeAndTheMenuOnTheLineOfItsTitle([Values] bool owned)
    {
        var row = new TrackRow(showCollectionMark: true)
        {
            Model = new TrackRowModel("Title", "", "", TimeSpan.FromSeconds(191)) { Variant = RowVariant.Album, Number = 1, Badges = ["missing"] },
        };
        row.SetOwned(owned);
        var window = DesignTestApp.Show(row, width: 400);
        try
        {
            double Middle(Control control) => control.TranslatePoint(new Point(0, control.Bounds.Height / 2), row)!.Value.Y;
            var title = Middle(ShellHarness.Find<TextBlock>(row, "AlbumTrackTitle")!);
            var badge = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "missing");
            var menu = row.GetVisualDescendants().OfType<Button>().Last(b => b.IsVisible);
            Assert.Multiple(() =>
            {
                Assert.That(title, Is.EqualTo(row.Bounds.Height / 2).Within(1));
                Assert.That(Middle(badge), Is.EqualTo(title).Within(1.5), "the state");
                Assert.That(Middle(ShellHarness.Find<TextBlock>(row, "TrackDuration")!), Is.EqualTo(title).Within(1.5), "the time");
                Assert.That(Middle(menu), Is.EqualTo(title).Within(1.5), "the menu");
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task CompletionRowKeepsItsTitleAndMetadataClearOfTheDownloadButtonAtDoubleScale()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition(3, id: "original");
        original = original with { Tracks = [original.Tracks[0], original.Tracks[1], original.Tracks[2] with { Title = "Whenever You Need Somebody" }] };
        RouteEditions(rig, original);
        await rig.SeedAlbumAsync(original, 2);
        await using var view = new Screen(rig, fontScale: 2);
        view.Shell.Navigator.Open(Completing(original, original.Id));
        view.WaitFor(() => view.Controls<Button>().Any(b => b.Name == "TrackRowInlineAction"));
        var row = view.Controls<TrackRow>().Single(r => r.Name == "EditionTrack.3");
        var title = ShellHarness.Find<TextBlock>(row, "AlbumTrackTitle")!;
        var metadata = ShellHarness.Find<StackPanel>(row, "AlbumTrackMetadata")!;
        var download = ShellHarness.Find<Button>(row, "TrackRowInlineAction")!;

        var button = view.Shell.BoundsInWindow(download);
        Assert.That(title.TextLayout.TextLines, Has.Count.EqualTo(2));
        Assert.That(metadata.IsVisible, Is.True);
        Assert.That(view.Shell.BoundsInWindow(title).Right, Is.LessThanOrEqualTo(button.Left));
        Assert.That(view.Shell.BoundsInWindow(metadata).Right, Is.LessThanOrEqualTo(button.Left));

        row.SetInlineAction(null, null);
        view.Shell.Pump();
        row.SetInlineAction("Скачать", () => { }, Icons.Download);
        view.Shell.Pump();
        var shownAgain = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TrackRowInlineAction" && b.IsVisible);
        Assert.That(view.Shell.BoundsInWindow(title).Right, Is.LessThanOrEqualTo(view.Shell.BoundsInWindow(shownAgain).Left));
    }

    [AvaloniaTest]
    public async Task CompletingWhileMusicBrainzDoesNotAnswerSaysSoAndRetries()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition(3, id: "original");
        rig.Metadata.Network.Status(u => u.AbsolutePath == "/ws/2/release", HttpStatusCode.ServiceUnavailable);
        await rig.SeedAlbumAsync(original, 2);
        await using var view = new Screen(rig);
        view.Shell.Navigator.Open(Completing(original, original.Id));

        view.WaitFor(() => view.HasText("MusicBrainz недоступен"));
        Assert.That(view.HasButton("Повторить"), Is.True);

        RouteEditions(rig, original);
        Press(view, "Повторить");
        view.WaitFor(() => view.Controls<TrackRow>().Any(r => r.Name == "EditionTrack.3"));
        Assert.That(view.HasText("MusicBrainz недоступен"), Is.False);
    }

    // A button of a notice runs its command; a raised click does not reach it.
    private static void Press(Screen view, string label)
    {
        var button = view.Controls<Button>().Single(b => AutomationProperties.GetName(b) == label && b.IsEffectivelyVisible);
        button.Command!.Execute(button.CommandParameter);
        view.Shell.Pump();
    }

    private static DiscographyAlbumRef Completing(DiscographyEdition edition, string? releaseMbid) =>
        new(new(edition.Artist), new(edition.GroupId, edition.Title, ReleaseTypes.Album), edition.ArtistMbid)
        {
            Completion = new PocketMusic.Core.Library.Health.AlbumCompletionTarget(1, edition.Title, edition.Artist, 1, edition.ArtistMbid,
                edition.GroupId, releaseMbid, "local_scan", "mp3"),
        };

    private static void RouteEditions(DiscographyRig rig, params DiscographyEdition[] editions) =>
        rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release", JsonSerializer.Serialize(new
        {
            releases = editions.Select(e => new { id = e.Id, title = e.Title, date = e.Date, status = "Official", media = new[] { new
            {
                tracks = e.Tracks.Select(t => new { position = t.Number, title = t.Title, length = t.DurationMs, recording = new { id = t.RecordingMbid } }),
            } } }),
        }));
}
