using System.Text.Json;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The pages of an artist and of an album, and the stream address of a preview, on captured or authored answers.
/// </summary>
public sealed class NetworkPagesParserTests
{
    [Test]
    public void AlbumPage_GivesTheTitlesAndTheDurationsOfTheTracks()
    {
        using var document = InnerTubeSearchParserTests.Fixture("ok-computer-album-page.json");

        var edition = YouTubeAlbums.Parse(document.RootElement);

        Assert.That(edition.Title, Is.EqualTo("OK Computer"));
        Assert.That(edition.Tracks, Has.Count.EqualTo(4));
        Assert.That(edition.Tracks[0].Title, Is.EqualTo("Airbag"));
        Assert.That(edition.Tracks[0].VideoId, Is.EqualTo("jNY_wLukVW0"));
        Assert.That(edition.Tracks.Select(t => t.Title), Has.None.Null.Or.Empty);
        Assert.That(edition.Tracks.Select(t => t.DurationMs), Has.All.GreaterThan(60_000));
    }

    [Test]
    public void AlbumPage_WhoseNamesLookLikeNumbersKeepsItsYearAndItsDurations()
    {
        using var document = JsonDocument.Parse("""
            {"musicResponsiveHeaderRenderer":{"title":{"runs":[{"text":"1989"}]},
              "subtitle":{"runs":[{"text":"Album"},{"text":" • "},{"text":"2014"}]}},
             "musicShelfRenderer":{"contents":[
              {"musicResponsiveListItemRenderer":{
                "flexColumns":[{"text":{"runs":[{"text":"4:44","navigationEndpoint":{"videoId":"jNY_wLukVW0"}}]}}],
                "fixedColumns":[{"text":{"runs":[{"text":"3:58"}]}}]}},
              {"musicResponsiveListItemRenderer":{
                "flexColumns":[{"text":{"runs":[{"text":"Removed"}]}}],
                "fixedColumns":[{"text":{"runs":[{"text":"2:01"}]}}]}}]}}
            """);

        var edition = YouTubeAlbums.Parse(document.RootElement);

        Assert.That((edition.Title, edition.Year), Is.EqualTo(("1989", (int?)2014)));
        Assert.That(edition.Tracks, Is.EqualTo(new[] { new EditionTrack("jNY_wLukVW0", 238_000, "4:44"), new EditionTrack(null, 121_000, "Removed") }),
            "the second track cannot be played: it has no video");
    }

    [TestCase("", null)]
    [TestCase(""",{"text":{"runs":[{"text":"3:58"}]}}""", 238_000)]
    public void AlbumPage_NeverReadsTheLengthFromTheTitle(string second, long? expected)
    {
        using var document = JsonDocument.Parse("""
            {"musicResponsiveHeaderRenderer":{"title":{"runs":[{"text":"4:44"}]}},
             "musicShelfRenderer":{"contents":[
              {"musicResponsiveListItemRenderer":{"flexColumns":[{"text":{"runs":[{"text":"4:44"}]}}SECOND]}}]}}
            """.Replace("SECOND", second));

        Assert.That(YouTubeAlbums.Parse(document.RootElement).Tracks, Is.EqualTo(new[] { new EditionTrack(null, expected, "4:44") }));
    }

    [Test]
    public void StreamAnswer_IsAnHttpsAddressWithoutCookies()
    {
        var copy = ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", "9RfVp-GhKfs", "Creep", ["Radiohead"], "Pablo Honey", 239_000, 1.0));
        const string line = "{\"url\":\"https://rr1.googlevideo.com/videoplayback?x=1\",\"http_headers\":{\"User-Agent\":\"Mozilla\",\"Cookie\":\"secret=1\",\"Accept-Language\":\"en\"}}";

        var item = YouTubeStreamResolver.Parse(line, copy)!;

        Assert.That(item.Ref, Is.EqualTo("YouTubeMusic:9RfVp-GhKfs"));
        Assert.That(item.StreamUrl, Does.StartWith("https://"));
        Assert.That(item.Headers.Keys, Is.EquivalentTo(new[] { "User-Agent", "Accept-Language" }));
        Assert.That(item.Title, Is.EqualTo("Creep"));
        Assert.That(item.Artist, Is.EqualTo("Radiohead"));
        Assert.That(item.DurationMs, Is.EqualTo(239_000));
    }

    [TestCase("{\"url\":\"http://plain.example/a\"}")]
    [TestCase("{\"url\":\"https://evil.example/videoplayback\"}")]
    [TestCase("{\"url\":\"https://googlevideo.com.evil.example/videoplayback\"}")]
    [TestCase("{\"url\":\"https://user:pw@rr1.googlevideo.com/videoplayback\"}")]
    [TestCase("{\"url\":\"\"}")]
    [TestCase("{\"title\":\"no address\"}")]
    public void StreamAnswer_WithoutAnHttpsAddressIsRefused(string line)
    {
        var copy = ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", "9RfVp-GhKfs", "Creep", ["Radiohead"], null, null, 1.0));

        Assert.That(YouTubeStreamResolver.Parse(line, copy), Is.Null);
    }

    [Test]
    public void StreamArguments_AskForTheAudioOnlyAndNeverDownload()
    {
        var args = YouTubeStreamResolver.Arguments("https://music.youtube.com/watch?v=9RfVp-GhKfs");

        Assert.That(args, Does.Contain("--no-playlist"));
        Assert.That(args, Does.Not.Contain("--download"));
        Assert.That(args[args.ToList().IndexOf("-f") + 1], Is.EqualTo(YouTubeStreamResolver.FormatSelector));
        Assert.That(args[^2], Is.EqualTo("--"));
    }

    [Test]
    public void YtDlpListing_KeepsEntriesThatAreVideoIdsOnce()
    {
        var results = YtDlpSearchFallback.Parse("{\"entries\":[{\"id\":\"9RfVp-GhKfs\",\"title\":\"  Creep \"},{\"id\":\"9RfVp-GhKfs\",\"title\":\"Creep again\"},{\"title\":\"no id\"}]}");

        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].Title, Is.EqualTo("Creep"));
        Assert.That(results[0].DurationMs, Is.Null);
    }
}
