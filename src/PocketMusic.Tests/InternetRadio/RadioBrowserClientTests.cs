using System.Net;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.InternetRadio;

/// <summary>
/// The catalog of Radio Browser on recorded answers: what goes out, which servers are asked, what is kept and for how long.
/// </summary>
public sealed class RadioBrowserClientTests
{
    private TempLibrary _library = null!;
    private ExternalServices _services = null!;
    private OutboundJournal _journal = null!;
    private CatalogTransport _transport = null!;
    private HttpClient _http = null!;
    private int _discoveries;
    private string[] _servers = [];

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _services = new ExternalServices(new MemorySettings(), _library.Writer);
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        var boundary = new OutboundBoundary(_journal, _services, () => true, _library.Log.For<OutboundBoundary>());
        _transport = new CatalogTransport();
        _http = new OutboundHttpClientFactory(boundary).CreateClient(_transport);
        _discoveries = 0;
        _servers = ["de1.api.radio-browser.info"];
    }

    [TearDown]
    public async Task TearDown()
    {
        _http.Dispose();
        _transport.Dispose();
        await _library.DisposeAsync();
    }

    private RadioBrowserClient Client() => new(_http, _services, _library.Time, _library.Log.For<RadioBrowserClient>(), _ =>
    {
        _discoveries++;
        return Task.FromResult<IReadOnlyList<string>>(_servers);
    }, new Random(7));

    [Test]
    public async Task WithoutTheConsent_NothingIsResolvedOrSent()
    {
        var client = Client();
        Assert.ThrowsAsync<RadioConsentRequiredException>(() => client.SearchAsync(new(null, "jazz", "RU"), 0, default));
        Assert.ThrowsAsync<RadioConsentRequiredException>(() => client.TagsAsync(default));
        Assert.ThrowsAsync<RadioConsentRequiredException>(() => client.CountriesAsync(default));
        Assert.That((_discoveries, _transport.Requests.Count), Is.EqualTo((0, 0)));
        Assert.That(await _journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task AGenreAndACountry_AreAllThatGoesOutAndTheRecordedPageIsRead()
    {
        await _services.InternetRadio.SetAsync(true);
        var page = await Client().SearchAsync(new(null, "jazz", "ru"), 0, default);

        var request = _transport.Requests.Single();
        Assert.That(request.Host, Is.EqualTo("de1.api.radio-browser.info"));
        Assert.That(request.AbsolutePath, Is.EqualTo("/json/stations/search"));
        Assert.That(request.Query.TrimStart('?').Split('&'), Is.EquivalentTo(new[]
        {
            "tag=jazz", "tagExact=true", "countrycode=RU", "limit=50", "offset=0", "hidebroken=true", "order=votes", "reverse=true",
        }));
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.Stations.Select(s => s.Name), Is.EqualTo(new[] { "Radio Jazz", "Jazz FM Moscow", "Ретро Джаз", "Jazz HLS" }),
            "a station without an address is skipped, names are trimmed");
        var jazz = page.Stations[0];
        Assert.That((jazz.Source, jazz.SourceId, jazz.StreamUrl, jazz.CountryCode, jazz.Format),
            Is.EqualTo((RadioSource.RadioBrowser, "00000000-0000-0000-0000-000000000001", "http://nashe1.hostingradio.ru/jazz-128.mp3", "RU", "MP3 128")));
        Assert.That(jazz.TagList(), Is.EqualTo(new[] { "jazz", "smooth jazz", "russian" }));
        Assert.That(page.Stations[2].FaviconUrl, Is.Null, "a logo over plain HTTP is never loaded");
        Assert.That(page.Stations[3].Hls, Is.True);
        Assert.That(page.Stations[3].Format, Is.EqualTo("AAC+"));
    }

    [Test]
    public async Task AFullPageOffersTheNextOne()
    {
        await _services.InternetRadio.SetAsync(true);
        _transport.SearchFixture = "stations-jazz-ru-page1.json";
        var client = Client();
        var first = await client.SearchAsync(new("jazz", null, null), 0, default);
        Assert.That((first.Stations.Count, first.HasMore), Is.EqualTo((50, true)));

        _transport.SearchFixture = "stations-jazz-ru.json";
        await client.SearchAsync(new("jazz", null, null), 50, default);
        Assert.That(_transport.Requests[^1].Query, Does.Contain("offset=50").And.Contain("name=jazz"));
    }

    [Test]
    public async Task AFailingServerIsFollowedByAnotherAndTheSearchIsOneRowOfTheJournal()
    {
        await _services.InternetRadio.SetAsync(true);
        _servers = ["de1.api.radio-browser.info", "nl1.api.radio-browser.info", "at1.api.radio-browser.info"];
        _transport.Failing.Add("de1.api.radio-browser.info");
        _transport.Failing.Add("nl1.api.radio-browser.info");
        _transport.Throwing.Add("nl1.api.radio-browser.info");

        var page = await Client().SearchAsync(new("jazz", null, null), 0, default);

        Assert.That(page.Stations, Is.Not.Empty);
        Assert.That(_transport.Requests.Select(r => r.Host), Does.Contain("at1.api.radio-browser.info"));
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That((entry.Operation, entry.Provider, entry.Ok), Is.EqualTo((OutboundOperation.RadioCatalog, OutboundProvider.RadioBrowser, true)));
    }

    [Test]
    public async Task NoServerAnswering_IsTheCatalogBeingUnavailable()
    {
        await _services.InternetRadio.SetAsync(true);
        _servers = ["de1.api.radio-browser.info", "nl1.api.radio-browser.info"];
        _transport.Failing.UnionWith(_servers);

        Assert.ThrowsAsync<RadioCatalogUnavailableException>(() => Client().SearchAsync(new("jazz", null, null), 0, default));
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That((entry.Operation, entry.Ok), Is.EqualTo((OutboundOperation.RadioCatalog, false)));

        _servers = [];
        Assert.ThrowsAsync<RadioCatalogUnavailableException>(() => Client().SearchAsync(new("jazz", null, null), 0, default),
            "an empty DNS list is the catalog being unavailable too");
    }

    [Test]
    public async Task WhenTheKeptServersAreGone_TheListIsReadAgainAndTheNewOnesAreAsked()
    {
        await _services.InternetRadio.SetAsync(true);
        var client = Client();
        await client.SearchAsync(new("jazz", null, null), 0, default);
        _transport.Failing.Add("de1.api.radio-browser.info");
        _servers = ["de1.api.radio-browser.info", "at1.api.radio-browser.info"];
        _library.Time.Advance(TimeSpan.FromHours(3));

        var page = await client.SearchAsync(new("rock", null, null), 0, default);

        Assert.That(page.Stations, Is.Not.Empty);
        Assert.That(_transport.Requests.Select(r => r.Host), Is.EqualTo(new[]
        {
            "de1.api.radio-browser.info", "de1.api.radio-browser.info", "at1.api.radio-browser.info",
        }), "a server that has just failed is not asked again");
    }

    [Test]
    public async Task AListOfServersReadByAnotherRequest_IsAskedToo()
    {
        await _services.InternetRadio.SetAsync(true);
        var client = Client();
        await client.SearchAsync(new("jazz", null, null), 0, default);
        _transport.Failing.Add("de1.api.radio-browser.info");
        _servers = ["at1.api.radio-browser.info"];
        _library.Time.Advance(TimeSpan.FromHours(3));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _transport.Before = uri =>
        {
            if (uri.AbsolutePath != "/json/tags")
                return Task.CompletedTask;
            asked.TrySetResult();
            return searched.Task;
        };

        var tags = client.TagsAsync(default);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That((await client.SearchAsync(new("rock", null, null), 0, default)).Stations, Is.Not.Empty);
        searched.SetResult();

        Assert.That(await tags, Is.Not.Empty);
        Assert.That(_discoveries, Is.EqualTo(2), "the list the search has read serves both");
    }

    [Test]
    public async Task AnAddressWithoutAPicture_IsNotAskedAgainAtEveryScroll()
    {
        await _services.InternetRadio.SetAsync(true);
        var client = Client();
        var logo = (await client.SearchAsync(new("jazz", null, null), 0, default)).Stations.First(s => s.FaviconUrl is not null).FaviconUrl!;
        _transport.LogoStatus = HttpStatusCode.ServiceUnavailable;
        Assert.That(await client.LogoAsync(logo, default), Is.Null);
        _transport.LogoStatus = HttpStatusCode.NotFound;
        Assert.That(await client.LogoAsync(logo, default), Is.Null, "a server in trouble is asked again");
        _transport.LogoStatus = HttpStatusCode.OK;
        Assert.That(await client.LogoAsync(logo, default), Is.Null);
        Assert.That(_transport.Requests.Count(r => r.AbsoluteUri == logo), Is.EqualTo(2));
    }

    [Test]
    public async Task TheServersAreKeptForADayAndTheListsForAWeek()
    {
        await _services.InternetRadio.SetAsync(true);
        var client = Client();
        var tags = await client.TagsAsync(default);
        var countries = await client.CountriesAsync(default);
        await client.SearchAsync(new("jazz", null, null), 0, default);
        Assert.That(tags.Select(t => t.Name), Is.EqualTo(new[] { "pop", "music", "rock", "news", "jazz", "classical", "dance" }),
            "an empty genre and one too long for a chip are left out");
        Assert.That(countries.Select(c => c.Code), Is.EqualTo(new[] { "RU", "DE" }));
        Assert.That(_transport.Requests[0].Query, Is.EqualTo("?order=stationcount&reverse=true&limit=40"));
        Assert.That(_discoveries, Is.EqualTo(1));

        _library.Time.Advance(TimeSpan.FromHours(25));
        await client.TagsAsync(default);
        await client.SearchAsync(new("jazz", null, null), 0, default);
        Assert.That(_discoveries, Is.EqualTo(2), "the DNS list is asked again after a day");
        Assert.That(_transport.Requests.Count(r => r.AbsolutePath == "/json/tags"), Is.EqualTo(1), "the genres are kept for seven days");

        _library.Time.Advance(TimeSpan.FromDays(7));
        await client.TagsAsync(default);
        await client.CountriesAsync(default);
        Assert.That(_transport.Requests.Count(r => r.AbsolutePath is "/json/tags" or "/json/countries"), Is.EqualTo(4));
    }

    [Test]
    public async Task OnlyTheLogosOfShownStationsAreLoaded_AndTheCatalogNeverHearsWhatPlays()
    {
        await _services.InternetRadio.SetAsync(true);
        var client = Client();
        var page = await client.SearchAsync(new(null, "jazz", "RU"), 0, default);
        await client.TagsAsync(default);
        await client.CountriesAsync(default);

        Assert.That(await client.LogoAsync("https://unknown.example/logo.png", default), Is.Null);
        Assert.That(await client.LogoAsync("http://retro.example.ru/insecure.png", default), Is.Null);
        var logo = await client.LogoAsync(page.Stations[0].FaviconUrl!, default);
        Assert.That(logo, Is.EqualTo(CatalogTransport.Picture));
        Assert.That(await client.LogoAsync(page.Stations[0].FaviconUrl!, default), Is.EqualTo(logo), "a logo is kept");

        Assert.That(_transport.Requests.Select(r => r.Host), Does.Not.Contain("unknown.example").And.Not.Contain("retro.example.ru"));
        Assert.That(_transport.Requests.Count(r => r.Host == "radiojazzfm.ru"), Is.EqualTo(1));
        Assert.That(_transport.Requests.Select(r => r.AbsolutePath), Has.None.Contains("/json/url/").And.None.Contains("/json/vote/"));
        var rows = await _journal.ReadAsync();
        Assert.That(rows, Has.Count.EqualTo(3), "the search with its logo, the genres and the countries");
        Assert.That(rows.All(r => r is { Operation: OutboundOperation.RadioCatalog, Provider: OutboundProvider.RadioBrowser, Ok: true }));
    }

    [Test]
    public async Task SwitchingTheConsentOffCancelsASearchInFlight()
    {
        await _services.InternetRadio.SetAsync(true);
        _transport.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = Client().SearchAsync(new("jazz", null, null), 0, default);
        await _transport.Hold.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await _services.InternetRadio.SetAsync(false);

        Assert.ThrowsAsync<RadioConsentRequiredException>(async () => await search.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(_transport.Requests, Has.Count.EqualTo(1), "no other server is asked after the withdrawal");
    }

    [Test]
    public async Task AWithdrawalAfterTheHeaders_StopsTheReadingOfTheAnswerAndOfALogo()
    {
        await _services.InternetRadio.SetAsync(true);
        var client = Client();
        var page = await client.SearchAsync(new(null, "jazz", "RU"), 0, default);
        var logo = page.Stations[0].FaviconUrl!;

        _transport.HoldBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = client.SearchAsync(new("jazz", null, null), 0, default);
        await _transport.HoldBody.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _services.InternetRadio.SetAsync(false);
        Assert.ThrowsAsync<RadioConsentRequiredException>(async () => await search.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(_transport.Requests.Count(r => r.AbsolutePath == "/json/stations/search"), Is.EqualTo(2));

        await _services.InternetRadio.SetAsync(true);
        _transport.HoldBody = null;
        page = await client.SearchAsync(new(null, "jazz", "RU"), 0, default);
        _transport.HoldBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var picture = client.LogoAsync(logo, default);
        await _transport.HoldBody.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _services.InternetRadio.SetAsync(false);
        Assert.That(await picture.WaitAsync(TimeSpan.FromSeconds(5)), Is.Null);

        await _services.InternetRadio.SetAsync(true);
        _transport.HoldBody = null;
        await client.SearchAsync(new(null, "jazz", "RU"), 0, default);
        Assert.That(await client.LogoAsync(logo, default), Is.EqualTo(CatalogTransport.Picture), "the cut logo was not kept");
    }

    [Test]
    public async Task AFullPageWithDroppedEntries_StillOffersTheNextOneFromWhereTheCatalogStopped()
    {
        await _services.InternetRadio.SetAsync(true);
        _transport.SearchFixture = "stations-jazz-ru-page-raw.json";
        var client = Client();
        var page = await client.SearchAsync(new("jazz", null, null), 0, default);

        Assert.That(page.Stations, Has.Count.EqualTo(47), "two without an address and one on the click address of the catalog");
        Assert.That((page.HasMore, page.NextOffset), Is.EqualTo((true, 50)), "the page the catalog gave was full");
        var more = await client.SearchAsync(new("jazz", null, null), page.NextOffset, default);
        Assert.That(_transport.Requests[^1].Query, Does.Contain("offset=50"));
        Assert.That(more.NextOffset, Is.EqualTo(100));
    }

    [Test]
    public async Task ALogoOnTheClickOrVoteAddressOfTheCatalog_IsNeverAsked()
    {
        await _services.InternetRadio.SetAsync(true);
        _transport.SearchFixture = "stations-jazz-ru-page-raw.json";
        var client = Client();
        await client.SearchAsync(new("jazz", null, null), 0, default);
        var count = _transport.Requests.Count;

        _services.RadioAddresses.AllowLogos(["https://de1.api.radio-browser.info/json/url/00000000-0000-0000-0000-000000000069"]);
        foreach (var address in new[]
        {
            "https://de1.api.radio-browser.info/json/url/00000000-0000-0000-0000-000000000069",
            "https://nl1.api.radio-browser.info/json/vote/00000000-0000-0000-0000-00000000006a",
            "https://all.api.radio-browser.info/m3u/url/00000000-0000-0000-0000-00000000006b",
        })
            Assert.That(await client.LogoAsync(address, default), Is.Null, address);
        Assert.That(_transport.Requests, Has.Count.EqualTo(count), "no request for them");
        Assert.That(_services.RadioAddresses.IsStream(new Uri("http://all.api.radio-browser.info/m3u/url/x"), redirect: true), Is.False);
    }

    // A body whose bytes do not come.
    private sealed class HeldStream(TaskCompletionSource reading) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            await ReadAsync(buffer.AsMemory(offset, count), token);
    }

    internal sealed class CatalogTransport : HttpMessageHandler
    {
        public static readonly byte[] Picture = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

        public List<Uri> Requests { get; } = [];

        public HashSet<string> Failing { get; } = [];

        public HashSet<string> Throwing { get; } = [];

        public HashSet<string> FailingPaths { get; } = [];

        public string SearchFixture { get; set; } = "stations-jazz-ru.json";

        public HttpStatusCode LogoStatus { get; set; } = HttpStatusCode.OK;

        public TaskCompletionSource? Hold { get; set; }

        // What the request of an address waits for before it is answered.
        public Func<Uri, Task>? Before { get; set; }

        // The headers of the answer arrive, its body does not.
        public TaskCompletionSource? HoldBody { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            lock (Requests)
                Requests.Add(uri);
            if (Hold is { } hold)
            {
                hold.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            if (Before is { } before)
                await before(uri);
            if (Throwing.Contains(uri.Host))
                throw new HttpRequestException("Connection refused");
            if (Failing.Contains(uri.Host) || FailingPaths.Contains(uri.AbsolutePath))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (HoldBody is { } body)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldStream(body)) };
            if (!uri.Host.EndsWith(".api.radio-browser.info", StringComparison.Ordinal))
            {
                var picture = new ByteArrayContent(Picture);
                picture.Headers.ContentType = new("image/png");
                return new HttpResponseMessage(LogoStatus) { Content = picture };
            }

            var file = uri.AbsolutePath switch
            {
                "/json/stations/search" => SearchFixture,
                "/json/tags" => "tags.json",
                "/json/countries" => "countries.json",
                _ => throw new InvalidOperationException(uri.ToString()),
            };
            var content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "radio", file), token));
            content.Headers.ContentType = new("application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
