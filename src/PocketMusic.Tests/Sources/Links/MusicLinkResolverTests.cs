using System.Net;
using System.Text;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources.Links;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Sources.Links;

public sealed class MusicLinkResolverTests
{
    private TempLibrary _library = null!;
    private OutboundJournal _journal = null!;
    private MusicLinkResolver _resolver = null!;
    private Responses _transport = null!;

    private sealed class Responses : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public Queue<string> Files { get; } = [];
        public HttpStatusCode? PageStatus { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Uri? Redirect { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.Headers.Select(h => h.Key), Is.EqualTo(new[] { "User-Agent" }));
            Assert.That(request.Headers.UserAgent.ToString(), Is.EqualTo("PocketMusic/0.5.0"));
            Assert.That(request.Content, Is.Null);
            Calls.Add(request.RequestUri!.AbsoluteUri);
            if (Redirect is { } location)
            {
                Redirect = null;
                return new(HttpStatusCode.Found) { Headers = { Location = location } };
            }
            if (Hold is { } gate && Files.Count == 0)
            {
                gate.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            var body = Files.Count == 0 ? "" : File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Tests",
                "Sources", "Links", "Fixtures", Files.Dequeue()));
            return new(Calls.Count > 1 ? PageStatus ?? Status : Status) { Content = new StringContent(body) };
        }
    }

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _journal = new(_library.Writer, _library.Time);
        var boundary = new OutboundBoundary(_journal, new ExternalServices(new MemorySettings(), _library.Writer),
            () => true, _library.Log.For<OutboundBoundary>());
        _transport = new();
        _resolver = new(new OutboundHttpClientFactory(boundary).CreateClient(_transport), MetadataUserAgent.ForBuild("0.5.0"),
            _library.Time, _library.Log.For<MusicLinkResolver>());
    }

    [TearDown]
    public async Task TearDown()
    {
        _resolver.Dispose();
        await _library.DisposeAsync();
    }

    private Task<LinkResolution> Read(string url, params string[] files)
    {
        foreach (var file in files)
            _transport.Files.Enqueue(file);
        return _resolver.ResolveAsync(MusicLinks.Parse(url)!, default);
    }

    [TestCase("open.spotify.com/track/6dGnYIeXmHdcikdzNNDMm2", "spotify-track", "The Beatles Here Comes The Sun", 186000, null)]
    [TestCase("open.spotify.com/track/2fuCquhmrzHpu5xcA1ci9x", "spotify-joint", "Queen, David Bowie Under Pressure", 248000, null)]
    [TestCase("open.spotify.com/album/0ETFjACtuP2ADo6LFhL6HN", "spotify-album", "The Beatles Abbey Road", null, 17)]
    [TestCase("open.spotify.com/artist/3WrFJ7ztbogyGnTHbHJFl2", "spotify-artist", "The Beatles", null, null)]
    [TestCase("deezer.com/track/3135556?utm_medium=x", "deezer-track", "Daft Punk Harder, Better, Faster, Stronger", 226000, null)]
    [TestCase("deezer.com/album/302127", "deezer-album", "Daft Punk Discovery", 3662000, 14)]
    [TestCase("deezer.com/artist/27", "deezer-artist", "Daft Punk", null, null)]
    [TestCase("music.apple.com/us/album/lovely/1369379667?i=1369380479", "apple-track", "Billie Eilish & Khalid lovely", 200187, 1)]
    [TestCase("music.apple.com/us/album/lovely/1369379667", "apple-single", "Billie Eilish & Khalid lovely", null, 1)]
    [TestCase("music.apple.com/us/album/ok/1097861387", "apple-album", "Radiohead OK Computer", null, 12)]
    [TestCase("itunes.apple.com/us/artist/radiohead/id657515", "apple-artist", "Radiohead", null, null)]
    [TestCase("www.shazam.com/ru-ru/song/6783768916/freaked-out", "shazam-track", "Fat Papi & prodshushy FREAKED OUT", null, null)]
    [TestCase("shazam.com/album/716153185/teenage-dream", "shazam-album", "Katy Perry Teenage Dream", null, 12)]
    [TestCase("www.shazam.com/artist/katy-perry/64387566", "shazam-artist", "Katy Perry", null, null)]
    public async Task ReadsPublicDescriptions(string address, string fixture, string expected, int? duration, int? count)
    {
        var link = MusicLinks.Parse(address)!;
        string[] files = fixture.Split('-')[0] switch
        {
            "spotify" => [fixture + ".json", fixture + ".html"],
            "deezer" or "apple" => [fixture + ".json"],
            _ => [fixture + ".html"],
        };
        var target = (await Read(address, files)).Query!;
        Assert.That(target, Is.Not.Null);
        Assert.That(target.SearchText, Is.EqualTo(expected));
        Assert.That(target.DurationMs, Is.EqualTo(duration));
        Assert.That(target.TrackCount, Is.EqualTo(count));
        Assert.That(_transport.Calls, Has.Count.EqualTo(files.Length));
        var entries = await _journal.ReadAsync();
        Assert.That(entries, Has.Count.EqualTo(files.Length));
        Assert.That(entries.All(e => e.Provider == link.Service && e.Operation == OutboundOperation.MusicLinkResolve && e.Ok));
        switch (fixture)
        {
            case "spotify-track":
                Assert.That(target.Version, Is.EqualTo(RecordingVersion.Remaster));
                Assert.That(target.Album, Is.EqualTo("Abbey Road (Remastered 2009)"));
                break;
            case "deezer-track":
                Assert.That(target.Isrc, Is.EqualTo("GBDUW0000059"));
                Assert.That(target.Album, Is.EqualTo("Discovery"));
                Assert.That(_transport.Calls.Single(), Is.EqualTo("https://api.deezer.com/track/3135556"));
                break;
            case "apple-track":
                Assert.That(_transport.Calls.Single(), Is.EqualTo("https://itunes.apple.com/lookup?id=1369380479&country=us"));
                break;
        }
    }

    [TestCase("lovely - Single", "lovely")]
    [TestCase("No Time To Die - Single", "No Time To Die")]
    [TestCase("First Release - EP", "First Release")]
    [TestCase("First Release - EP Sessions", "First Release - EP Sessions")]
    public void AppleRemovesOnlyCollectionSuffixes(string title, string expected) =>
        Assert.That(MusicLinkResolver.AppleCollectionTitle(title), Is.EqualTo(expected));

    [Test]
    public async Task SpotifyKeepsTheEmbedTitleWhenThePageFails()
    {
        _transport.PageStatus = HttpStatusCode.BadGateway;
        var target = (await Read("open.spotify.com/track/abc", "spotify-track.json")).Query!;
        Assert.That(target.SearchText, Is.EqualTo("Here Comes The Sun"));
        Assert.That(target.Version, Is.EqualTo(RecordingVersion.Remaster));
        Assert.That(_transport.Calls, Has.Count.EqualTo(2));
        Assert.That((await _journal.ReadAsync()).Count(entry => entry.Ok), Is.EqualTo(1));
    }

    [TestCase("album/15/track/1", "Группа крови — Кино. Слушать онлайн на Яндекс Музыке", "Кино Группа крови")]
    [TestCase("album/15", "Группа крови", "Кино Группа крови")]
    [TestCase("artist/10", "Кино. Слушать онлайн на Яндекс Музыке", "Кино")]
    public void YandexUsesOpenGraphWhenPresent(string path, string title, string expected)
    {
        var link = MusicLinks.Parse("music.yandex.ru/" + path)!;
        var target = MusicPage.Read(link, new() { ["og:title"] = title, ["music:musician"] = "Кино" });
        Assert.That(target?.SearchText, Is.EqualTo(expected));
    }

    [Test]
    public async Task YandexCaptchaRedirectStopsWithoutAnotherRequest()
    {
        _transport.Redirect = new("https://music.yandex.ru/showcaptcha");
        Assert.That((await Read("music.yandex.ru/artist/41052")).Query, Is.Null);
        Assert.That(_transport.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ShortLinksUseOnlyTheRedirectedIdentity()
    {
        _transport.Redirect = new("https://www.deezer.com/en/track/3135556?si=secret");
        var deezer = await Read("link.deezer.com/s/x", "deezer-track.json");
        Assert.That(deezer.Query?.Artist, Is.EqualTo("Daft Punk"));
        _transport.Redirect = new("https://open.spotify.com/intl-de/track/abc?si=secret");
        var spotify = await Read("spotify.link/x", "spotify-track.json", "spotify-track.html");
        Assert.That(spotify.Query?.Artist, Is.EqualTo("The Beatles"));
        Assert.That(_transport.Calls, Is.EqualTo(new[]
        {
            "https://link.deezer.com/s/x", "https://api.deezer.com/track/3135556", "https://spotify.link/x",
            "https://open.spotify.com/oembed?url=https%3A%2F%2Fopen.spotify.com%2Ftrack%2Fabc", "https://open.spotify.com/track/abc",
        }));
    }

    [TestCase("music.apple.com/us/album/ok/1", "empty.json", 200)]
    [TestCase("music.yandex.ru/artist/41052", "yandex-generic.html", 200)]
    [TestCase("music.yandex.ru/album/10364", "yandex-generic.html", 200)]
    [TestCase("music.yandex.ru/album/10364/track/99845", "yandex-generic.html", 200)]
    [TestCase("deezer.com/track/1", "deezer-error.json", 200)]
    [TestCase("deezer.com/track/1", null, 200)]
    [TestCase("www.shazam.com/song/123/blue-monday", null, 405)]
    [TestCase("open.spotify.com/track/abc", null, 404)]
    public async Task FailsOnceWithoutTechnicalDetails(string url, string? file, int status)
    {
        _transport.Status = (HttpStatusCode)status;
        Assert.That((await Read(url, file is null ? [] : [file])).Query, Is.Null);
        Assert.That(_transport.Calls, Has.Count.EqualTo(1));
    }

    [TestCase("open.spotify.com/playlist/abc")]
    [TestCase("music.yandex.ru/users/test/playlists/1")]
    [TestCase("open.spotify.com/episode/abc")]
    public async Task RefusalsNeverDispatch(string url)
    {
        Assert.That((await Read(url)).Query, Is.Null);
        Assert.That(_transport.Calls, Is.Empty);
        Assert.That(await _journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task OneDeadlineCoversAllHops()
    {
        _transport.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Read("open.spotify.com/track/abc", "spotify-track.json");
        await _transport.Hold.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _library.Time.Advance(TimeSpan.FromSeconds(7));
        Assert.That(pending.IsCompleted, Is.False);
        _library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That((await pending.WaitAsync(TimeSpan.FromSeconds(5))).Query, Is.Null);
        Assert.That(_transport.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task StopsAtHeadOrHalfAMegabyte()
    {
        const string meta = "<meta name='og:title' content='body'>";
        foreach (var text in new[] { new string(' ', 4093) + "</HEAD>" + meta, new string(' ', MusicPage.Limit) + meta })
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
            Assert.That(await MusicPage.HeadAsync(stream, default), Is.Empty);
            Assert.That(stream.Position, Is.LessThanOrEqualTo(MusicPage.Limit));
        }
    }
}
