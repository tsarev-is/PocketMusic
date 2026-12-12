using System.Net;
using System.Text;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.InternetRadio;

/// <summary>
/// «Поток радиостанции»: the guard the player asks before every request of a stream, and «Добавить по ссылке» on recorded answers.
/// </summary>
public sealed class RadioStreamTests
{
    private const string Stream = "http://nashe1.hostingradio.ru/jazz-128.mp3";

    private static readonly RadioStation Jazz = new(RadioSource.RadioBrowser, "uuid-1", "Radio Jazz", Stream);

    private TempLibrary _library = null!;
    private ExternalServices _services = null!;
    private OutboundJournal _journal = null!;
    private RadioStations _stations = null!;
    private StationTransport _transport = null!;
    private HttpClient _http = null!;
    private MemorySettings _settings = null!;
    private bool _wifi;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _services = new ExternalServices(new MemorySettings(), _library.Writer);
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        _stations = new RadioStations(_library.Writer, _library.Time);
        _settings = new MemorySettings();
        _wifi = true;
        var boundary = new OutboundBoundary(_journal, _services, () => _wifi, _library.Log.For<OutboundBoundary>());
        _transport = new StationTransport();
        _http = new OutboundHttpClientFactory(boundary).CreateClient(_transport);
    }

    [TearDown]
    public async Task TearDown()
    {
        _http.Dispose();
        _transport.Dispose();
        await _library.DisposeAsync();
    }

    private RadioStreamGuard Guard(MemorySettings? settings = null) =>
        new(_services, _journal, _library.Log.For<RadioStreamGuard>(), _stations, settings);

    private RadioLinkCheck Check() => new(_http, _services, _stations, _library.Log.For<RadioLinkCheck>(), _settings);

    [Test]
    public async Task WithoutTheConsent_TheStreamIsNotOpened()
    {
        var guard = Guard();
        Assert.That(guard.Open(Jazz, reconnect: false), Is.False);
        Assert.That(guard.Allows(Stream, redirect: false), Is.False);
        Assert.That(await _journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task TheChosenStation_IsOneRowOfTheJournalWithItsServer()
    {
        await _services.InternetRadio.SetAsync(true);
        var guard = Guard();
        Assert.That(guard.Open(Jazz, reconnect: false), Is.True);

        Assert.That(guard.Allows(Stream, redirect: false), Is.True);
        Assert.That(guard.Allows(Stream, redirect: false), Is.True, "a reconnection of the same start is the same row");
        Assert.That(guard.Allows("http://nashe1.hostingradio.ru:80/other.mp3", redirect: false), Is.True);
        Assert.That(guard.Allows("https://cdn.example/jazz.aac", redirect: true), Is.True, "the station may redirect its stream");
        Assert.That(guard.Allows("http://tracker.example/pixel", redirect: false), Is.False, "another server is not the station");
        Assert.That(guard.Allows("ftp://nashe1.hostingradio.ru/jazz", redirect: false), Is.False);

        var entry = (await _journal.ReadAsync()).Single();
        Assert.That((entry.Operation, entry.Provider, entry.Host, entry.Ok),
            Is.EqualTo((OutboundOperation.RadioStream, OutboundProvider.RadioStation, "nashe1.hostingradio.ru", true)));

        guard.Close();
        Assert.That(guard.Allows(Stream, redirect: false), Is.False, "a closed station sends nothing");
        Assert.That(guard.Open(Jazz, reconnect: false), Is.True);
        Assert.That(guard.Allows(Stream, redirect: false), Is.True);
        Assert.That(await _journal.ReadAsync(), Has.Count.EqualTo(2), "a new start is a new row");
    }

    [Test]
    public async Task WithdrawingTheConsent_StopsTheNextRequestOfAnOpenStation()
    {
        await _services.InternetRadio.SetAsync(true);
        var guard = Guard();
        guard.Open(Jazz, reconnect: false);
        Assert.That(guard.Allows(Stream, redirect: false), Is.True);

        await _services.InternetRadio.SetAsync(false);
        Assert.That(guard.Allows(Stream, redirect: false), Is.False);
        await _services.InternetRadio.SetAsync(true);
        Assert.That(guard.Allows(Stream, redirect: false), Is.False, "a new consent does not reopen a stream of the old one");
    }

    [Test]
    public async Task AStreamStarts_UnderTheNumberKnownInMemoryWithoutReadingTheDatabase()
    {
        Assert.That(_services.InternetRadio.Start(OutboundOperation.RadioStream), Is.Null);
        await _services.InternetRadio.SetAsync(true);
        var stored = _library.Count("SELECT grant_epoch FROM operation_grant WHERE operation = 'InternetRadio'");

        // The database is held by a long write: a start on the main thread does not wait for it.
        var hold = new TaskCompletionSource();
        var writing = _library.Writer.ExecuteAsync(_ => hold.Task.Wait());
        var started = Task.Run(() => _services.InternetRadio.Start(OutboundOperation.RadioStream));
        Assert.That(started.Wait(TimeSpan.FromSeconds(5)), Is.True, "the start does not wait for the database");
        hold.SetResult();
        await writing;
        var first = started.Result!;
        Assert.That(first.GrantEpoch, Is.EqualTo(stored));

        await _services.InternetRadio.SetAsync(false);
        Assert.That((_services.InternetRadio.Start(OutboundOperation.RadioStream), first.OwnerCancellation.IsCancellationRequested), Is.EqualTo(((OutboundIntent?)null, true)));
        await _services.InternetRadio.SetAsync(true);
        var second = _services.InternetRadio.Start(OutboundOperation.RadioStream)!;
        Assert.That(second.GrantEpoch, Is.EqualTo(stored + 2));
        Assert.That((_services.InternetRadio.IsCurrent(first), _services.InternetRadio.IsCurrent(second)), Is.EqualTo((false, true)));
    }

    [Test]
    public void RadioOnWifiOnly_IsASettingOffByDefault()
    {
        var settings = new MemorySettings();
        var guard = Guard(settings);
        Assert.That(guard.WifiOnly, Is.False);
        settings.Set(RadioStreamGuard.WifiOnlyKey, "on");
        Assert.That((guard.WifiOnly, settings.Get(RadioStreamGuard.WifiOnlyKey)), Is.EqualTo((true, "on")));
    }

    [Test]
    public async Task APlaylistLink_AddsItsFirstStreamToTheFavourites()
    {
        await _services.InternetRadio.SetAsync(true);
        _transport.Answers["http://radio.example/listen.pls"] = Text("audio/x-scpls",
            "[playlist]\nNumberOfEntries=2\nFile2=http://backup.example:8000/live\nFile1=http://stream.example:8000/live\n");
        _transport.Answers["http://stream.example:8000/live"] = Sound("audio/mpeg");

        var result = await Check().AddAsync(" http://radio.example/listen.pls ", "", default);

        Assert.That(result.Outcome, Is.EqualTo(RadioLinkOutcome.Added));
        Assert.That((result.Station!.Source, result.Station.Name, result.Station.StreamUrl),
            Is.EqualTo((RadioSource.Url, "stream.example", "http://stream.example:8000/live")));
        Assert.That((await _stations.FavoritesAsync()).Single().StreamUrl, Is.EqualTo("http://stream.example:8000/live"));
        Assert.That(_transport.Requests, Is.EqualTo(new[] { "http://radio.example/listen.pls", "http://stream.example:8000/live" }));
        Assert.That(_services.RadioAddresses.IsStream(new Uri("http://stream.example:8000/live"), false), Is.False,
            "after the check the servers of the link are closed again");
        Assert.That((await _journal.ReadAsync()).Select(e => (e.Operation, e.Host)), Is.EquivalentTo(new (OutboundOperation?, string?)[]
        {
            (OutboundOperation.RadioStream, "radio.example"), (OutboundOperation.RadioStream, "stream.example"),
        }));
    }

    [Test]
    public async Task AStreamWithIcyHeaders_IsAddedUnderTheGivenName()
    {
        await _services.InternetRadio.SetAsync(true);
        var answer = Sound("application/octet-stream");
        answer.Headers.Add("icy-name", "Jazz");
        _transport.Answers["https://ice.example/jazz"] = answer;

        var result = await Check().AddAsync("https://ice.example/jazz", " Мой джаз ", default);
        Assert.That((result.Outcome, result.Station!.Name), Is.EqualTo((RadioLinkOutcome.Added, "Мой джаз")));
    }

    [Test]
    public async Task APageWithoutSound_IsNoStreamAndNothingIsAdded()
    {
        await _services.InternetRadio.SetAsync(true);
        _transport.Answers["https://radio.example/"] = Text("text/html", "<html></html>");

        var result = await Check().AddAsync("https://radio.example/", null, default);
        Assert.That(result.Outcome, Is.EqualTo(RadioLinkOutcome.NoStream));
        Assert.That(await _stations.FavoritesAsync(), Is.Empty);

        _transport.Answers["https://radio.example/missing.mp3"] = new HttpResponseMessage(HttpStatusCode.NotFound);
        Assert.That((await Check().AddAsync("https://radio.example/missing.mp3", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NoStream));
    }

    [Test]
    public async Task WithoutTheConsentOrAnAddress_NothingIsSent()
    {
        Assert.That((await Check().AddAsync("http://stream.example/live", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NoConsent));
        await _services.InternetRadio.SetAsync(true);
        Assert.That((await Check().AddAsync("радио джаз", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NotAddress));
        Assert.That((await Check().AddAsync("file:///sdcard/a.mp3", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NotAddress));
        Assert.That(_transport.Requests, Is.Empty);
        Assert.That(await _journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task RadioOnWifiOnly_ChecksNoLinkOnAMobileNetwork()
    {
        await _services.InternetRadio.SetAsync(true);
        _settings.Set(RadioStreamGuard.WifiOnlyKey, "on");
        _wifi = false;
        _transport.Answers["http://stream.example:8000/live"] = Sound("audio/mpeg");
        _transport.Answers["http://radio.example/listen.pls"] = Text("audio/x-scpls", "[playlist]\nFile1=http://stream.example:8000/live\n");

        Assert.That((await Check().AddAsync("http://stream.example:8000/live", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.WifiOnly));
        Assert.That((await Check().AddAsync("http://radio.example/listen.pls", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.WifiOnly));
        Assert.That(_transport.Requests, Is.Empty, "nothing leaves on a mobile network");
        Assert.That(await _stations.FavoritesAsync(), Is.Empty);

        _wifi = true;
        Assert.That((await Check().AddAsync("http://stream.example:8000/live", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.Added));
    }

    [Test]
    public async Task AnAnswerThatOnlyLooksLikeSound_IsNoStream()
    {
        await _services.InternetRadio.SetAsync(true);
        var page = Text("audio/mpeg", "<html><body>Станция переехала</body></html>");
        page.Headers.Add("icy-name", "Jazz");
        _transport.Answers["http://moved.example/live"] = page;
        _transport.Answers["http://empty.example/live"] = Bytes("audio/aac", []);
        _transport.Answers["http://noise.example/live"] = Bytes("audio/mpeg", [0xFF, 0xFB, 0x90, 0x00, 1, 2, 3, 4, 5, 6, 7, 8]);

        foreach (var link in new[] { "http://moved.example/live", "http://empty.example/live", "http://noise.example/live" })
            Assert.That((await Check().AddAsync(link, null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NoStream), link);
        Assert.That(await _stations.FavoritesAsync(), Is.Empty);
    }

    [Test]
    public async Task AnHlsStream_IsAddedOnlyWhenItsFirstSegmentSounds()
    {
        await _services.InternetRadio.SetAsync(true);
        const string Media = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:6,\nseg7.ts\n#EXTINF:6,\nseg8.ts\n";
        _transport.Answers["https://hls.example/master.m3u8"] = Text("application/vnd.apple.mpegurl",
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=128000\nlow/index.m3u8\n");
        _transport.Answers["https://hls.example/low/index.m3u8"] = Text("application/vnd.apple.mpegurl", Media);
        _transport.Answers["https://hls.example/low/seg7.ts"] = Bytes("video/mp2t", Packets());

        var result = await Check().AddAsync("https://hls.example/master.m3u8", "HLS", default);
        Assert.That((result.Outcome, result.Station!.Hls, result.Station.StreamUrl),
            Is.EqualTo((RadioLinkOutcome.Added, true, "https://hls.example/master.m3u8")));
        Assert.That(_transport.Requests, Is.EqualTo(new[]
        {
            "https://hls.example/master.m3u8", "https://hls.example/low/index.m3u8", "https://hls.example/low/seg7.ts",
        }));

        // No segments, a segment that is a page, a segment that is gone.
        _transport.Answers["https://empty.example/live.m3u8"] = Text("application/vnd.apple.mpegurl", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n");
        _transport.Answers["https://corrupt.example/live.m3u8"] = Text("application/vnd.apple.mpegurl", Media);
        _transport.Answers["https://corrupt.example/seg7.ts"] = Text("video/mp2t", "<html>Not found</html>");
        _transport.Answers["https://gone.example/live.m3u8"] = Text("application/vnd.apple.mpegurl", Media);
        _transport.Answers["https://gone.example/seg7.ts"] = new HttpResponseMessage(HttpStatusCode.NotFound);
        foreach (var link in new[] { "https://empty.example/live.m3u8", "https://corrupt.example/live.m3u8", "https://gone.example/live.m3u8" })
            Assert.That((await Check().AddAsync(link, null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NoStream), link);
        Assert.That((await _stations.FavoritesAsync()).Select(s => s.Name), Is.EqualTo(new[] { "HLS" }));
    }

    [Test]
    public async Task AWithdrawalAfterTheHeaders_StopsTheReadingAndAddsNothing()
    {
        await _services.InternetRadio.SetAsync(true);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new HttpResponseMessage(HttpStatusCode.OK) { Content = new HeldContent(reading) };
        held.Content.Headers.ContentType = new("audio/mpeg");
        _transport.Answers["http://stream.example:8000/live"] = held;

        var check = Check().AddAsync("http://stream.example:8000/live", null, default);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _services.InternetRadio.SetAsync(false);

        var result = await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Outcome, Is.EqualTo(RadioLinkOutcome.NoConsent));
        Assert.That(await _stations.FavoritesAsync(), Is.Empty);
    }

    [Test]
    public async Task TheAddressesThatCountClicks_AreNeverReached()
    {
        await _services.InternetRadio.SetAsync(true);
        var click = "https://de1.api.radio-browser.info/m3u/url/9617a958-0601-11e8-ae97-52543be04c81";
        _transport.Answers[click] = Text("audio/x-mpegurl", "http://stream.example:8000/live\n");
        _transport.Answers["http://radio.example/listen.m3u"] = Text("audio/x-mpegurl", "https://nl1.api.radio-browser.info/json/url/uuid-1\n");

        Assert.That((await Check().AddAsync(click, null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NoStream));
        Assert.That((await Check().AddAsync("http://radio.example/listen.m3u", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.NoStream));
        Assert.That(_transport.Requests, Is.EqualTo(new[] { "http://radio.example/listen.m3u" }), "a link may not lead to the catalog");

        var guard = Guard();
        Assert.That(guard.Open(new RadioStation(RadioSource.Url, null, "Click", "http://all.api.radio-browser.info/json/url/uuid-1"), false), Is.True);
        Assert.That(guard.Allows("http://all.api.radio-browser.info/json/url/uuid-1", redirect: false), Is.False);
        guard.Close();
        Assert.That(guard.Open(Jazz, reconnect: false), Is.True);
        Assert.That(guard.Allows("https://de1.api.radio-browser.info/json/vote/uuid-1", redirect: true), Is.False,
            "a station may not redirect to the catalog");
        Assert.That(guard.Allows(Stream, redirect: false), Is.True);
    }

    [Test]
    public async Task AServerThatDoesNotAnswer_IsUnreachable()
    {
        await _services.InternetRadio.SetAsync(true);
        Assert.That((await Check().AddAsync("http://down.example/live", null, default)).Outcome, Is.EqualTo(RadioLinkOutcome.Unreachable));
    }

    private static HttpResponseMessage Text(string type, string text)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        content.Headers.ContentType = new(type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // Two frames of MPEG audio (layer III, 128 kbit/s, 44.1 kHz), as a live stream starts.
    private static HttpResponseMessage Sound(string type) => Bytes(type, [.. Frame(), .. Frame()]);

    private static byte[] Frame()
    {
        var frame = new byte[417];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = 0x90;
        return frame;
    }

    // Three packets of an MPEG transport stream, as an HLS segment starts.
    private static byte[] Packets()
    {
        var packets = new byte[188 * 3];
        for (var i = 0; i < packets.Length; i += 188)
            packets[i] = 0x47;
        return packets;
    }

    private static HttpResponseMessage Bytes(string type, byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // A body whose bytes do not come: the headers have arrived, the reading waits.
    private sealed class HeldContent(TaskCompletionSource reading) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => throw new NotSupportedException();

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new HeldStream(reading));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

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
    }

    private sealed class StationTransport : HttpMessageHandler
    {
        public Dictionary<string, HttpResponseMessage> Answers { get; } = [];

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            Requests.Add(uri);
            return Answers.TryGetValue(uri, out var answer)
                ? Task.FromResult(answer)
                : throw new HttpRequestException("Connection refused");
        }
    }
}
