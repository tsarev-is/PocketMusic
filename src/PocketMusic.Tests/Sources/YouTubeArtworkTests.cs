using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The pictures of the results: one request per picture under the intent of the search, the size of the row, the memory of the screen.
/// </summary>
public sealed class YouTubeArtworkTests
{
    private const string Cover = "https://yt3.googleusercontent.com/abc=w60-h60-l90-rj";

    private TempLibrary _library = null!;
    private ExternalServices _services = null!;
    private OutboundJournal _journal = null!;
    private FakeWeb _web = null!;
    private YouTubeArtwork _artwork = null!;
    private readonly OutboundIntent _search = OutboundIntent.Search(true, SearchTrigger.Find, "rick astley")!;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _services = new ExternalServices(new MemorySettings());
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        _web = new FakeWeb(_library.Time);
        _web.Route(_ => true, _ => Image());
        _artwork = Create(_web);
    }

    [TearDown]
    public async Task TearDown()
    {
        _web.Dispose();
        await _library.DisposeAsync();
    }

    private YouTubeArtwork Create(HttpMessageHandler web)
    {
        var boundary = new OutboundBoundary(_journal, _services, () => true, NullLogger<OutboundBoundary>.Instance);
        return new YouTubeArtwork(new OutboundHttpClientFactory(boundary), NullLogger<YouTubeArtwork>.Instance, _ => web);
    }

    private static HttpResponseMessage Image(byte[]? body = null, string type = "image/jpeg")
    {
        var content = new ByteArrayContent(body ?? [1, 2, 3, 4]);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [TestCase("https://yt3.googleusercontent.com/abc=w60-h60-l90-rj", 132, "https://yt3.googleusercontent.com/abc=w160-h160-l90-rj")]
    [TestCase("https://yt3.googleusercontent.com/abc=w120-h120-l90-rj", 56, "https://yt3.googleusercontent.com/abc=w64-h64-l90-rj")]
    [TestCase("https://lh3.googleusercontent.com/abc=w544-h544", 396, "https://lh3.googleusercontent.com/abc=w416-h416")]
    [TestCase("https://i.ytimg.com/vi/a4DkPD97AB4/hqdefault.jpg?sqp=x&rs=y", 132, "https://i.ytimg.com/vi/a4DkPD97AB4/hqdefault.jpg?sqp=x&rs=y")]
    public void TheRowAsksTheSizeItShows(string url, int sizePx, string expected) => Assert.That(YouTubeArtwork.Sized(url, sizePx), Is.EqualTo(expected));

    [Test]
    public async Task APictureGoesOutUnderTheSearchAndAsksNoMoreThanTheRowNeeds()
    {
        var bytes = await _artwork.LoadAsync(_search, Cover, 132, CancellationToken.None);

        var entry = (await _journal.ReadAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(bytes, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(_web.Requests.Select(r => r.Uri.AbsoluteUri), Is.EqualTo(new[] { "https://yt3.googleusercontent.com/abc=w160-h160-l90-rj" }));
            Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.SourceSearch));
            Assert.That(entry.Provider, Is.EqualTo(OutboundProvider.YouTubeMusic));
        });
    }

    [TestCase(Cover, OutboundProvider.YouTubeMusic)]
    [TestCase("https://i1.sndcdn.com/avatars-123-large.jpg", OutboundProvider.SoundCloud)]
    [TestCase("https://f4.bcbits.com/img/a0000001234_3.jpg", OutboundProvider.Bandcamp)]
    public async Task RestoredArtworkUsesTheSourceImageCacheAndItsOwnJournalOperation(string url, OutboundProvider provider)
    {
        var intent = OutboundIntent.RestoreSearchArtwork;
        var bytes = await _artwork.LoadAsync(intent, url, 56, CancellationToken.None);
        var cached = await _artwork.LoadAsync(null, url, 56, CancellationToken.None);
        var entry = (await _journal.ReadAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(bytes, Is.Not.Null);
            Assert.That(cached, Is.SameAs(bytes));
            Assert.That(_web.Requests, Has.Count.EqualTo(1));
            Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.RestoredSearchArtwork));
            Assert.That(entry.Provider, Is.EqualTo(provider));
        });
    }

    [TestCase("POST", "https://music.youtube.com/youtubei/v1/search")]
    [TestCase("GET", "https://api-v2.soundcloud.com/search/users")]
    [TestCase("POST", "https://bandcamp.com/api/bcsearch_public_api/1/autocomplete_elastic")]
    [TestCase("POST", Cover)]
    [TestCase("GET", "https://example.com/image.jpg")]
    public void RestoredArtworkIntentCannotDispatchOtherOperations(string method, string address)
    {
        Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.RestoredSearchArtwork, new Uri(address),
            new HttpMethod(method), redirect: false), Is.Null);
    }

    [Test]
    public async Task ManyPicturesOfOneSearchAreOneRowOfTheJournal()
    {
        for (var i = 0; i < 5; i++)
            await _artwork.LoadAsync(_search, $"https://yt3.googleusercontent.com/c{i}=w60-h60", 132, CancellationToken.None);

        Assert.That(await _journal.ReadAsync(), Has.Count.EqualTo(1));
        Assert.That(_web.Requests, Has.Count.EqualTo(5));
    }

    [Test]
    public async Task APictureThatWasLoadedComesFromTheMemoryWithoutAnotherRequest()
    {
        await _artwork.LoadAsync(_search, Cover, 132, CancellationToken.None);

        var again = await _artwork.LoadAsync(_search, Cover, 132, CancellationToken.None);
        var withoutIntent = await _artwork.LoadAsync(null, Cover, 132, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.Not.Null);
            Assert.That(withoutIntent, Is.Not.Null, "a cache-only read can show this picture");
            Assert.That(_web.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task WithoutTheTriggerOfASearchNothingIsSent()
    {
        var bytes = await _artwork.LoadAsync(null, Cover, 132, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(bytes, Is.Null);
            Assert.That(_web.Requests, Is.Empty);
        });
        Assert.That(await _journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task RowsThatAskForTheSamePictureTogetherSendOneRequest()
    {
        var all = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _artwork.LoadAsync(_search, Cover, 132, CancellationToken.None)));

        Assert.That(all, Has.All.Not.Null);
        Assert.That(_web.Requests, Has.Count.EqualTo(1));
    }

    [TestCase(OutboundOperation.SourceSearch)]
    [TestCase(OutboundOperation.RestoredSearchArtwork)]
    public async Task AFailedPictureLeavesThePlaceholderAndIsAskedAgainNextTime(OutboundOperation operation)
    {
        var intent = operation == OutboundOperation.SourceSearch ? _search : OutboundIntent.RestoreSearchArtwork;
        _web.Offline = true;
        var failed = await _artwork.LoadAsync(intent, Cover, 132, CancellationToken.None);
        _web.Offline = false;
        var later = await _artwork.LoadAsync(intent, Cover, 132, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(failed, Is.Null);
            Assert.That(later, Is.Not.Null);
        });
    }

    [Test]
    public async Task APictureWhoseLoadEndedInAnUnusualErrorIsAskedAgainNextTime()
    {
        using var web = new FakeWeb(_library.Time);
        var asked = 0;
        web.Route(_ => true, _ => ++asked == 1 ? throw new InvalidDataException("Not one of the usual errors.") : Image());
        var artwork = Create(web);

        Assert.ThrowsAsync<InvalidDataException>(() => artwork.LoadAsync(_search, Cover, 132, CancellationToken.None));

        Assert.That(await artwork.LoadAsync(_search, Cover, 132, CancellationToken.None), Is.Not.Null);
    }

    [Test]
    public async Task APictureThatIsNotFoundIsNull()
    {
        using var web = new FakeWeb(_library.Time);
        web.Status(_ => true, HttpStatusCode.NotFound);

        Assert.That(await Create(web).LoadAsync(_search, Cover, 132, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task APictureThatIsTooBigOrIsNotAnImageIsRefused()
    {
        using var big = new FakeWeb(_library.Time);
        big.Route(_ => true, _ => Image(new byte[YouTubeArtwork.MaxBytes + 1]));
        using var page = new FakeWeb(_library.Time);
        page.Route(_ => true, _ => Image([1, 2, 3], "text/html"));

        Assert.Multiple(async () =>
        {
            Assert.That(await Create(big).LoadAsync(_search, Cover, 132, CancellationToken.None), Is.Null);
            Assert.That(await Create(page).LoadAsync(_search, Cover, 132, CancellationToken.None), Is.Null);
        });
    }

    [TestCase(OutboundOperation.SourceSearch)]
    [TestCase(OutboundOperation.RestoredSearchArtwork)]
    public async Task ASwitchedOffSourceSendsNoPicture(OutboundOperation operation)
    {
        _services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        var intent = operation == OutboundOperation.SourceSearch ? _search : OutboundIntent.RestoreSearchArtwork;

        var bytes = await _artwork.LoadAsync(intent, Cover, 132, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(bytes, Is.Null);
            Assert.That(_web.Requests, Is.Empty);
        });
    }

    [Test]
    public async Task AnAddressOfAnotherHostIsNeverRequested()
    {
        var bytes = await _artwork.LoadAsync(_search, "https://evil.example/pic=w60-h60", 132, CancellationToken.None);

        Assert.That(await new OutboundJournal(_library.Writer, _library.Time).ReadAsync(), Is.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(bytes, Is.Null);
            Assert.That(_web.Requests, Is.Empty);
        });
    }

    [Test]
    public async Task TheMemoryKeepsTheLastPicturesAndDropsTheOldest()
    {
        for (var i = 0; i <= YouTubeArtwork.Capacity; i++)
            await _artwork.LoadAsync(_search, $"https://yt3.googleusercontent.com/c{i}=w60-h60", 132, CancellationToken.None);
        var sent = _web.Requests.Count;

        var newest = await _artwork.LoadAsync(null, $"https://yt3.googleusercontent.com/c{YouTubeArtwork.Capacity}=w60-h60", 132, CancellationToken.None);
        var oldest = await _artwork.LoadAsync(null, "https://yt3.googleusercontent.com/c0=w60-h60", 132, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(newest, Is.Not.Null);
            Assert.That(oldest, Is.Null, "the first picture was dropped");
            Assert.That(_web.Requests, Has.Count.EqualTo(sent));
        });
    }

    [Test]
    public async Task NoMoreThanFourPicturesAreLoadedAtOnce()
    {
        var slow = new SlowWeb();
        var artwork = Create(slow);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => artwork.LoadAsync(_search, $"https://yt3.googleusercontent.com/c{i}=w60-h60", 132, CancellationToken.None)));

        Assert.That(slow.MostAtOnce, Is.InRange(2, 4));
    }

    [Test]
    public async Task ARowThatLeavesStopsWaitingButThePictureStillArrivesForTheMemory()
    {
        var artwork = Create(new SlowWeb());
        using var left = new CancellationTokenSource();

        var load = artwork.LoadAsync(_search, Cover, 132, left.Token);
        await left.CancelAsync();
        Assert.CatchAsync<OperationCanceledException>(async () => await load);
        await Task.Delay(300);

        Assert.That(await artwork.LoadAsync(null, Cover, 132, CancellationToken.None), Is.Not.Null, "the request was not cancelled with the row");
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.True, "no cancelled attempt in the journal");
    }

    private sealed class SlowWeb : HttpMessageHandler
    {
        private int _now;

        public int MostAtOnce { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _now);
            lock (this)
                MostAtOnce = Math.Max(MostAtOnce, now);
            await Task.Delay(40, cancellationToken);
            Interlocked.Decrement(ref _now);
            return Image();
        }
    }
}
