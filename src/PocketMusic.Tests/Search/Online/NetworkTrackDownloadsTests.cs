using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// A track of the network search is downloaded as the release audio of the album with the tags the app matched, not as the video that was shown.
/// Captured pages of «Hold Me in Your Arms» by Rick Astley.
/// </summary>
public sealed class NetworkTrackDownloadsTests
{
    private static string Page(string name) => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "YouTubeMusic", name));

    private static NormalizedCopy Shown(string file, int index = 0)
    {
        using var document = InnerTubeSearchParserTests.Fixture(file);
        return ResultNormalizer.Normalize(InnerTubeSearchParser.Parse(document.RootElement).Where(r => r.Kind == RawKind.Track).ElementAt(index));
    }

    private static async Task<(long Id, DownloadJob Job, List<string> Searches)> RunAsync(NormalizedCopy shown, bool songsKnown = true,
        long? exposure = null, Action<DownloadHarness>? check = null)
    {
        await using var library = await TempLibrary.CreateAsync();
        await using var harness = await DownloadHarness.CreateAsync();
        var boundary = new OutboundBoundary(new OutboundJournal(library.Writer, library.Time), new ExternalServices(new MemorySettings()), () => true,
            NullLogger<OutboundBoundary>.Instance);
        using var web = new FakeWeb(library.Time);
        var searches = new List<string>();
        web.Route(u => u.AbsolutePath == "/youtubei/v1/browse", _ => FakeWeb.JsonAnswer(Page("hold-album-page.json")));
        web.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            var songs = body.Contains("EgWKAQIIAWoM", StringComparison.Ordinal);
            searches.Add(songs ? "songs" : "videos");
            return FakeWeb.JsonAnswer(songs ? songsKnown ? Page("hold-songs.json") : "{}" : Page("hold-videos.json"));
        });
        var client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(library.Writer, library.Time), _ => web);
        var directories = new AppDirectories(Path.Combine(library.Root, "app-files"), Path.Combine(library.Root, "app-nobackup"));
        var search = new YouTubeMusicSearch(client, new YtDlpSearchFallback(new ScriptedRuntime(), directories, NullLogger<YtDlpSearchFallback>.Instance),
            new ExternalServices(new MemorySettings()), NullLogger<YouTubeMusicSearch>.Instance);
        var downloads = new NetworkTrackDownloads(search, new YouTubeAlbums(client, NullLogger<YouTubeAlbums>.Instance), harness.Coordinator,
            NullLogger<NetworkTrackDownloads>.Instance);

        var id = await downloads.DownloadAsync(shown, exposureId: exposure);
        check?.Invoke(harness);
        return (id, (await harness.Store.GetAsync(id))!, searches);
    }

    [Test]
    public async Task TheOfficialVideoIsReplacedByTheAlbumAudioWithTheTagsOfTheAlbum()
    {
        var video = Shown("hold-videos.json");
        Assert.That(video.Raw.Officiality, Is.LessThan(1.0), "the card shows the official video");

        var (_, job, searches) = await RunAsync(video);

        Assert.Multiple(() =>
        {
            Assert.That(searches, Is.Not.Empty, "the release audio was looked for");
            Assert.That(job.SourceId, Is.EqualTo("a4DkPD97AB4"), "the song of the album, not the video");
            Assert.That(job.Title, Is.EqualTo("Hold Me in Your Arms"));
            Assert.That(job.Artist, Is.EqualTo("Rick Astley"));
            Assert.That(job.Album, Is.EqualTo("Hold Me in Your Arms"));
            Assert.That(job.Link, Is.Not.Null);
            Assert.That(job.Link!.Year, Is.EqualTo(1988));
            Assert.That(job.Link.TrackNumber, Is.GreaterThan(0));
            Assert.That(job.Link.Matched, Is.True, "the title of the video never replaces the title that was matched");
        });
    }

    [Test]
    public async Task TheTitleOfTheJobNeverCarriesTheNoiseOfTheVideo()
    {
        var (_, job, _) = await RunAsync(Shown("hold-videos.json"), songsKnown: false);

        Assert.Multiple(() =>
        {
            Assert.That(job.Title, Does.Not.Contain("Official").And.Not.Contain("4K").And.Not.Contain("Remaster").And.Not.Contain("("));
            Assert.That(job.Link!.Matched, Is.True);
        });
    }

    [Test]
    public async Task ARecommendedCopyTakesItsExposureAndItsCountIntoTheJob()
    {
        var song = Shown("hold-songs.json");
        song = song with { Raw = song.Raw with { Popularity = 1234 } };

        await RunAsync(song, exposure: 7, check: h => Assert.That(
            h.Library.Read(c => c.Query("SELECT exposure_id, source_count FROM download_job", r => (r.GetInt64(0), r.GetInt64(1)))), Is.EqualTo(new[] { (7L, 1234L) })));
        await RunAsync(song, check: h => Assert.That(h.Library.Count("SELECT count(exposure_id) FROM download_job"), Is.Zero, "a track of the search is no recommendation"));
    }

    [Test]
    public async Task TheAlbumAudioThatWasShownIsDownloadedWithoutLookingForAnother()
    {
        var song = Shown("hold-songs.json");

        var (_, job, searches) = await RunAsync(song);

        Assert.Multiple(() =>
        {
            Assert.That(searches, Is.Empty, "the card already is the release audio");
            Assert.That(job.SourceId, Is.EqualTo(song.Raw.Id));
            Assert.That(job.Album, Is.EqualTo("Hold Me in Your Arms"));
            Assert.That(job.Link!.Year, Is.EqualTo(1988));
        });
    }
}
