using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The pages of an artist and of an album of the network, over the real client with the captured pages.
/// </summary>
public sealed class NetworkPageViewTests
{
    private sealed class Scene : IAsyncDisposable
    {
        public required TempLibrary Library { get; init; }

        public required FakeWeb Web { get; init; }

        public required YouTubeMusicClient Client { get; init; }

        public required Window Window { get; init; }

        public Tests.Acquisition.DownloadHarness? Harness { get; set; }

        public async Task<NetworkAlbumDownloads> DownloadsAsync(YouTubeAlbums albums)
        {
            Harness = await Tests.Acquisition.DownloadHarness.CreateAsync();
            var directories = new AppDirectories(Path.Combine(Library.Root, "app-files"), Path.Combine(Library.Root, "app-nobackup"));
            var services = new ExternalServices(new MemorySettings());
            var search = new YouTubeMusicSearch(Client, new YtDlpSearchFallback(new Tests.Sources.ScriptedRuntime(), directories, NullLogger<YtDlpSearchFallback>.Instance), services,
                NullLogger<YouTubeMusicSearch>.Instance);
            return new NetworkAlbumDownloads(albums, search, Harness.Coordinator);
        }

        public static async Task<Scene> CreateAsync(bool online = true)
        {
            var library = await TempLibrary.CreateAsync();
            var services = new ExternalServices(new MemorySettings());
            var boundary = new OutboundBoundary(new OutboundJournal(library.Writer, library.Time), services, () => true, NullLogger<OutboundBoundary>.Instance);
            var web = new FakeWeb(library.Time) { Offline = !online };
            web.Route(u => u.AbsolutePath == "/youtubei/v1/browse", request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return FakeWeb.JsonAnswer(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "YouTubeMusic",
                    body.Contains("MPREb_", StringComparison.Ordinal) ? "ok-computer-album-page.json" : "radiohead-artist-page.json")));
            });
            var client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(library.Writer, library.Time), _ => web);
            return new Scene { Library = library, Web = web, Client = client, Window = new Window { Width = 400, Height = 800 } };
        }

        public void Show(Control view)
        {
            Window.Content = view;
            Window.Show();
            ShellHarnessPump();
        }

        public void ShellHarnessPump() => Tests.Shell.ShellHarness.PumpUntil(() => true);

        public T? Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name && c.IsEffectivelyVisible);

        public bool HasText(string text) => Window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            Web.Dispose();
            if (Harness is not null)
                await Harness.DisposeAsync();
            await Library.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task ArtistPage_ShowsTheDiscographyWithTheReleases()
    {
        await using var scene = await Scene.CreateAsync();
        var model = new NetworkArtistModel(new NetworkArtistRef("UCradiohead", "Radiohead"), new YouTubeArtistPage(scene.Client, NullLogger<YouTubeArtistPage>.Instance));

        scene.Show(new NetworkArtistView(model, null, null));
        Tests.Shell.ShellHarness.PumpUntil(() => model.Load == NetworkLoad.Ready);
        Tests.Shell.ShellHarness.PumpUntil(() => scene.HasText(OnlineSearchTexts.Discography));

        Assert.That(model.Releases, Is.Not.Empty);
        Assert.That(scene.HasText(OnlineSearchTexts.Discography), Is.True);
        Assert.That(scene.Window.GetVisualDescendants().OfType<Button>().Count(b => b.Name?.StartsWith("Release.MPREb_", StringComparison.Ordinal) == true), Is.EqualTo(model.Releases.Count));
        Assert.That(scene.Web.Requests.Select(r => r.Uri.AbsolutePath).Distinct(), Is.EqualTo(new[] { "/youtubei/v1/browse" }));
        Assert.That(scene.Library.Count("SELECT count(*) FROM outbound_log"), Is.GreaterThan(0), "the page request went through the journal");
    }

    [AvaloniaTest]
    public async Task ArtistPage_WhenTheNetworkIsDownOffersARetry()
    {
        await using var scene = await Scene.CreateAsync(online: false);
        var model = new NetworkArtistModel(new NetworkArtistRef("UCradiohead", "Radiohead"), new YouTubeArtistPage(scene.Client, NullLogger<YouTubeArtistPage>.Instance));

        scene.Show(new NetworkArtistView(model, null, null));
        Tests.Shell.ShellHarness.PumpUntil(() => model.Load == NetworkLoad.Failed);
        Tests.Shell.ShellHarness.PumpUntil(() => scene.Find<Control>("NetworkArtistFailed") is not null);

        Assert.That(scene.HasText(OnlineSearchTexts.Unreachable), Is.True);
        Assert.That(scene.Window.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.Content as string == OnlineSearchTexts.Retry), Is.True);
    }

    [AvaloniaTest]
    public async Task AlbumPage_MarksWhichTracksTheCollectionHasAndDownloadsTheWholeAlbum()
    {
        await using var scene = await Scene.CreateAsync();
        var path = scene.Library.Lib("Radiohead", "OK Computer", "01 Airbag.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var airbag = (await YouTubeAlbumsFixture(scene)).Tracks[0];
        await scene.Library.IndexAsync(path, new TagSnapshot { Title = "Airbag", Artists = ["Radiohead"], AlbumArtist = "Radiohead", Album = "OK Computer", TrackNumber = 1, DurationMs = airbag.DurationMs });
        var totals = new AlbumTotals();
        var albums = new YouTubeAlbums(scene.Client, NullLogger<YouTubeAlbums>.Instance);
        var model = new NetworkAlbumModel(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"), albums,
            new CollectionMatcher(scene.Library.Database, totals), totals, await scene.DownloadsAsync(albums), NullLogger<NetworkAlbumModel>.Instance);

        scene.Show(new NetworkAlbumView(model, null));
        Tests.Shell.ShellHarness.PumpUntil(() => model.Load == NetworkLoad.Ready);
        Tests.Shell.ShellHarness.PumpUntil(() => scene.Find<Button>("DownloadAlbum") is not null);

        Assert.That(model.Tracks, Has.Count.EqualTo(4));
        Assert.That(model.Tracks[0].Owned.State, Is.EqualTo(OwnedState.Yes));
        Assert.That(model.Tracks.Skip(1).Select(t => t.Owned.State), Has.All.EqualTo(OwnedState.No));
        Assert.That(scene.Window.GetVisualDescendants().OfType<Control>().Select(c => AutomationProperties.GetName(c)).Where(n => n is not null),
            Does.Contain("Airbag, " + OnlineSearchTexts.Owned));
        Assert.That(scene.Window.GetVisualDescendants().OfType<Control>().Select(c => AutomationProperties.GetName(c)).Count(n => n is not null && n.EndsWith(", " + OnlineSearchTexts.Missing, StringComparison.Ordinal)), Is.EqualTo(3));

        var download = scene.Find<Button>("DownloadAlbum")!;
        download.Command?.Execute(download.CommandParameter);
        download.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        IReadOnlyList<DownloadJob> jobs = [];
        for (var attempt = 0; attempt < 100 && jobs.Count < 5; attempt++)
        {
            Tests.Shell.ShellHarness.PumpUntil(() => true);
            jobs = await scene.Harness!.Store.GetAllAsync();
            await Task.Delay(20);
        }

        Assert.That(jobs.Where(j => j.Kind == DownloadKind.Album).Select(j => j.Url), Is.EqualTo(new[] { "https://music.youtube.com/browse/MPREb_okcomputer" }));
        Assert.That(jobs.Count(j => j.Kind == DownloadKind.Track), Is.EqualTo(4), "every track of the edition is its own child, matched as a known target");
    }

    [AvaloniaTest]
    public async Task AlbumPage_RemembersTheSizeOfTheReleaseForTheMarkNOfM()
    {
        await using var scene = await Scene.CreateAsync();
        var totals = new AlbumTotals();
        var model = new NetworkAlbumModel(new NetworkAlbumRef("MPREb_okcomputer", "OK Computer", "Radiohead"), new YouTubeAlbums(scene.Client, NullLogger<YouTubeAlbums>.Instance),
            new CollectionMatcher(scene.Library.Database, totals), totals, await scene.DownloadsAsync(new YouTubeAlbums(scene.Client, NullLogger<YouTubeAlbums>.Instance)), NullLogger<NetworkAlbumModel>.Instance);

        await model.LoadAsync();

        Assert.That(totals.Get("YouTubeMusic:MPREb_okcomputer")?.Count, Is.EqualTo(4));
    }

    private static async Task<AlbumEdition> YouTubeAlbumsFixture(Scene scene) =>
        (await new YouTubeAlbums(scene.Client, NullLogger<YouTubeAlbums>.Instance).OpenAsync("MPREb_okcomputer", CancellationToken.None))!;
}
