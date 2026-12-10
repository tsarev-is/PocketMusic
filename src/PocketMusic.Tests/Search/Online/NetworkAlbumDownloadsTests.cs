using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// The album of the network is downloaded track by track as known targets: a live copy never stands in for an original.
/// </summary>
public sealed class NetworkAlbumDownloadsTests
{
    private static string Page(string name) => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "YouTubeMusic", name));

    private static async Task<(AlbumDownloadResult Result, IReadOnlyList<DownloadJob> Jobs)> RunAsync(Func<string, string> album)
    {
        await using var library = await TempLibrary.CreateAsync();
        await using var harness = await DownloadHarness.CreateAsync();
        var boundary = new OutboundBoundary(new OutboundJournal(library.Writer, library.Time), new ExternalServices(new MemorySettings()), () => true,
            NullLogger<OutboundBoundary>.Instance);
        using var web = new FakeWeb(library.Time);
        web.Route(u => u.AbsolutePath == "/youtubei/v1/browse", _ => FakeWeb.JsonAnswer(album(Page("ok-computer-album-page.json"))));
        web.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(body.Contains("EgWKAQIIAWoM", StringComparison.Ordinal) ? Page("radiohead-songs.json") : Page("live-videos.json"));
        });
        var client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(library.Writer, library.Time), _ => web);
        var directories = new AppDirectories(Path.Combine(library.Root, "app-files"), Path.Combine(library.Root, "app-nobackup"));
        var search = new YouTubeMusicSearch(client, new YtDlpSearchFallback(new ScriptedRuntime(), directories, NullLogger<YtDlpSearchFallback>.Instance),
            new ExternalServices(new MemorySettings()), NullLogger<YouTubeMusicSearch>.Instance);
        var downloads = new NetworkAlbumDownloads(new YouTubeAlbums(client, NullLogger<YouTubeAlbums>.Instance), search, harness.Coordinator);

        var result = await downloads.DownloadAsync("MPREb_okcomputer", "OK Computer", "Radiohead");
        return (result, await harness.Store.GetAllAsync());
    }

    [Test]
    public async Task EveryTrackOfTheEditionIsAChildInTheOrderOfTheRelease()
    {
        var (result, jobs) = await RunAsync(page => page);

        var tracks = jobs.Where(j => j.Kind == DownloadKind.Track).OrderBy(j => j.ItemIndex).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new AlbumDownloadResult(4, 0, false)));
            Assert.That(tracks.Select(t => t.ItemIndex), Is.EqualTo(new int?[] { 1, 2, 3, 4 }));
            Assert.That(tracks.Select(t => t.Title), Is.EqualTo(new[] { "Airbag", "Paranoid Android", "Subterranean Homesick Alien", "Exit Music (For A Film)" }));
            Assert.That(jobs.Single(j => j.Kind == DownloadKind.Album).Url, Is.EqualTo("https://music.youtube.com/browse/MPREb_okcomputer"));
        });
    }

    [Test]
    public async Task ATrackWithoutARecordingOfItsOwnIsNeverQueuedAsAPlainDownloadOfALiveCopy()
    {
        // The second track has no recording on the page, and the search only knows live copies and videos of it.
        var (_, jobs) = await RunAsync(page => page.Replace("fHiGbolFFGw", "").Replace("Paranoid Android", "Karma Police"));

        var karma = jobs.Single(j => j.Kind == DownloadKind.Track && j.Title == "Karma Police");
        Assert.Multiple(() =>
        {
            Assert.That(karma.Url, Is.Null, "no copy was taken for the owner");
            Assert.That(DownloadCandidates.Read(karma.CandidatesJson), Is.Not.Empty, "the copies wait for the choice of the owner");
        });
    }

    [Test]
    public async Task AnAlbumThatCannotBeReadQueuesNothing()
    {
        await using var library = await TempLibrary.CreateAsync();
        await using var harness = await DownloadHarness.CreateAsync();
        var boundary = new OutboundBoundary(new OutboundJournal(library.Writer, library.Time), new ExternalServices(new MemorySettings()), () => true,
            NullLogger<OutboundBoundary>.Instance);
        using var web = new FakeWeb(library.Time) { Offline = true };
        var client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(library.Writer, library.Time), _ => web);
        var directories = new AppDirectories(Path.Combine(library.Root, "app-files"), Path.Combine(library.Root, "app-nobackup"));
        var search = new YouTubeMusicSearch(client, new YtDlpSearchFallback(new ScriptedRuntime(), directories, NullLogger<YtDlpSearchFallback>.Instance),
            new ExternalServices(new MemorySettings()), NullLogger<YouTubeMusicSearch>.Instance);

        var result = await new NetworkAlbumDownloads(new YouTubeAlbums(client, NullLogger<YouTubeAlbums>.Instance), search, harness.Coordinator)
            .DownloadAsync("MPREb_okcomputer", "OK Computer", "Radiohead");

        Assert.That(result, Is.EqualTo(new AlbumDownloadResult(0, 0, true)));
        Assert.That(await harness.Store.GetAllAsync(), Is.Empty);
    }
}
