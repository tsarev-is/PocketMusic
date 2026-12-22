using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Networking;

/// <summary>
/// The transport of the clients against a TLS server on loopback: which address a request reaches, which name TLS shows there and what
/// happens when the route does not connect.
/// </summary>
public sealed class RoutedTransportTests
{
    private const string Search = "https://music.youtube.com/youtubei/v1/search";
    private const string Media = "https://rr3---sn-4g5e6nz7.googlevideo.com/videoplayback";

    private TestCertificates _certificates = null!;
    private RouteServer _server = null!;
    private RouteCounters _counters = null!;
    private FakeTimeProvider _clock = null!;
    private RouteMemory _memory = null!;
    private Dictionary<string, string> _dns = null!;
    private List<string> _asked = null!;
    private TimeSpan _dnsDelay;
    private Action? _closed;
    private HttpMessageInvoker _client = null!;

    [SetUp]
    public void SetUp()
    {
        _certificates = new TestCertificates();
        var cover = _certificates.Issue("*.google.com");
        var own = new Dictionary<string, X509Certificate2>();
        _server = new RouteServer
        {
            // The address of the cover answers with the certificate of the cover; a host itself with its own one.
            Certificate = (address, shown) =>
            {
                lock (own)
                    return address == RouteServer.Cover ? cover : own.TryGetValue(shown, out var known) ? known : own[shown] = _certificates.Issue(shown);
            },
        };
        _counters = new RouteCounters();
        _clock = new FakeTimeProvider();
        _memory = new RouteMemory(_clock);
        _asked = [];
        _dnsDelay = TimeSpan.Zero;
        _closed = null;
        _dns = new Dictionary<string, string> { ["www.google.com"] = RouteServer.Cover, ["a-v2.sndcdn.com"] = RouteServer.Cover };
        _client = new HttpMessageInvoker(Routed());
    }

    [TearDown]
    public void TearDown()
    {
        _client.Dispose();
        _server.Dispose();
        _certificates.Dispose();
    }

    [Test]
    public async Task AHostTheDnsDoesNotKnowIsReachedAtTheAddressOfTheCoverName()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Search + "?alt=json") { Content = new StringContent("{\"query\":\"song\"}") };

        using var response = await _client.SendAsync(request, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(_server.Requests, Is.EqualTo(new[]
            {
                new RouteRequest(RouteServer.Cover, "www.google.com", "music.youtube.com", "POST /youtubei/v1/search?alt=json HTTP/1.1", null,
                    "{\"query\":\"song\"}"),
            }));
            Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 1, 0, 0 }));
            Assert.That(_counters.Read(RouteFamily.SoundCloud), Is.EqualTo(new[] { 0, 0, 0 }));
        });
    }

    [Test]
    public async Task TheRequestIsTheSameAfterItsRoute()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Search)
        {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };

        using var response = await _client.SendAsync(request, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(response.RequestMessage, Is.SameAs(request));
            Assert.That(request.RequestUri, Is.EqualTo(new Uri(Search)));
            Assert.That((request.Version, request.VersionPolicy, request.Headers.Host),
                Is.EqualTo((HttpVersion.Version20, HttpVersionPolicy.RequestVersionOrHigher, (string?)null)));
        });
    }

    [Test]
    public async Task AMediaNodeIsReachedAtItsOwnAddressUnderTheCoverName()
    {
        _dns["rr3---sn-4g5e6nz7.googlevideo.com"] = RouteServer.Own;
        var node = _certificates.Issue("*.googlevideo.com");
        _server.Certificate = (_, _) => node;
        _server.Answer = request => (request.Range is null ? 200 : 206, "part");
        using var request = new HttpRequestMessage(HttpMethod.Get, Media);
        request.Headers.Range = new RangeHeaderValue(100, 199);

        using var response = await _client.SendAsync(request, CancellationToken.None);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
        Assert.That(_server.Requests, Is.EqualTo(new[]
        {
            new RouteRequest(RouteServer.Own, "www.google.com", "rr3---sn-4g5e6nz7.googlevideo.com", "GET /videoplayback HTTP/1.1", "bytes=100-199", ""),
        }));
    }

    [Test]
    public async Task SoundCloudShowsTheCoverNameOfItsOwnNetwork()
    {
        var cover = _certificates.Issue("*.sndcdn.com");
        _server.Certificate = (_, _) => cover;

        Assert.That(await SendAsync("https://api-v2.soundcloud.com/search"), Is.EqualTo(HttpStatusCode.OK));

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown, r.Host)),
            Is.EqualTo(new[] { (RouteServer.Cover, "a-v2.sndcdn.com", "api-v2.soundcloud.com") }));
        Assert.That(_counters.Read(RouteFamily.SoundCloud), Is.EqualTo(new[] { 1, 0, 0 }));
    }

    [Test]
    public async Task AServerThatRefusesTheHostIsFollowedByOneOrdinaryRequestWithTheSameBody()
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        _server.Answer = request => (request.Address == RouteServer.Cover ? 421 : 200, "");
        using var request = new HttpRequestMessage(HttpMethod.Post, Search) { Content = new StringContent("song") };

        using var response = await _client.SendAsync(request, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(_server.Requests.Select(r => (r.Address, r.Shown, r.Host, r.Body)), Is.EqualTo(new[]
            {
                (RouteServer.Cover, "www.google.com", "music.youtube.com", "song"),
                (RouteServer.Own, "music.youtube.com", "music.youtube.com", "song"),
            }));
            Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 1, 1, 1 }));
        });
    }

    [Test]
    public async Task ARefusalOfTheOrdinaryRequestIsItsAnswer()
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        _server.Answer = _ => (421, "");

        Assert.That(await SendAsync(Search), Is.EqualTo(HttpStatusCode.MisdirectedRequest));
        Assert.That(_server.Requests, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ABodyThatCanBeReadOnlyOnceIsNotSentAgainAfterARefusal()
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        _server.Answer = _ => (421, "");
        using var request = new HttpRequestMessage(HttpMethod.Post, Search) { Content = new StreamContent(new MemoryStream("song"u8.ToArray())) };

        using var response = await _client.SendAsync(request, CancellationToken.None);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MisdirectedRequest));
        Assert.That(_server.Requests, Has.Count.EqualTo(1));
    }

    [TestCase("foreign")]
    [TestCase("expired")]
    [TestCase("untrusted")]
    public async Task ACertificateThatIsNotGoodGetsNothingOfTheRequest(string fault)
    {
        using var others = new TestCertificates();
        var bad = fault switch
        {
            "foreign" => _certificates.Issue("example.com"),
            "expired" => _certificates.Issue(DateTimeOffset.UtcNow.AddDays(-1), "www.google.com"),
            _ => others.Issue("www.google.com"),
        };
        var own = _certificates.Issue("music.youtube.com");
        _server.Certificate = (address, _) => address == RouteServer.Cover ? bad : own;
        _dns["music.youtube.com"] = RouteServer.Own;

        Assert.That(await SendAsync(Search), Is.EqualTo(HttpStatusCode.OK));

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, "music.youtube.com") }));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 0, 1, 1 }));
    }

    [Test]
    public async Task ARouteWithoutATcpConnectionLeavesEvenAStreamBodyToTheOrdinaryRequest()
    {
        _dns["www.google.com"] = RouteServer.Nobody;
        _dns["music.youtube.com"] = RouteServer.Own;
        using var request = new HttpRequestMessage(HttpMethod.Post, Search) { Content = new StreamContent(new MemoryStream("song"u8.ToArray())) };

        using var response = await _client.SendAsync(request, CancellationToken.None);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_server.Requests.Select(r => (r.Address, r.Body)), Is.EqualTo(new[] { (RouteServer.Own, "song") }));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 0, 1, 1 }));
    }

    [Test]
    public async Task AHandshakeWithoutAnAnswerEndsInTime()
    {
        var own = _certificates.Issue("music.youtube.com");
        _server.Certificate = (address, _) => address == RouteServer.Cover ? null : own;
        _dns["music.youtube.com"] = RouteServer.Own;
        using var client = new HttpMessageInvoker(Routed(TimeSpan.FromMilliseconds(300)));
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        using var response = await client.SendAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_server.Handshakes, Is.EqualTo(new[] { (RouteServer.Cover, "www.google.com"), (RouteServer.Own, "music.youtube.com") }));
    }

    [Test]
    public async Task TheAddressAndTheHandshakeShareOneLimit()
    {
        var (cover, own) = (_certificates.Issue("www.google.com"), _certificates.Issue("music.youtube.com"));
        _dnsDelay = TimeSpan.FromMilliseconds(700);
        _server.Certificate = (address, _) =>
        {
            if (address == RouteServer.Own)
                return own;
            Thread.Sleep(700);
            return cover;
        };
        _dns["music.youtube.com"] = RouteServer.Own;
        using var client = new HttpMessageInvoker(Routed(TimeSpan.FromSeconds(1)));
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        using var response = await client.SendAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(_server.Requests.Select(r => r.Address), Is.EqualTo(new[] { RouteServer.Own }));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 0, 1, 1 }));
    }

    [TestCase("tcp")]
    [TestCase("certificate")]
    [TestCase("refusal")]
    public async Task AHostWhoseRouteFailedKeepsTheOrdinaryWayForTenMinutes(string fault)
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        if (fault == "tcp")
            _dns["www.google.com"] = RouteServer.Nobody;
        else if (fault == "certificate")
        {
            var (foreign, own) = (_certificates.Issue("example.com"), _certificates.Issue("music.youtube.com"));
            _server.Certificate = (address, _) => address == RouteServer.Cover ? foreign : own;
        }
        else
            _server.Answer = request => (request.Address == RouteServer.Cover ? 421 : 200, "");

        Assert.That(await SendAsync(Search), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await SendAsync(Search), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_asked, Is.EqualTo(new[] { "www.google.com", "music.youtube.com", "music.youtube.com" }));
        Assert.That(_counters.Read(RouteFamily.Google)[1..], Is.EqualTo(new[] { 1, 2 }));

        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.That(await SendAsync(Search), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_asked.Skip(3), Is.EqualTo(new[] { "www.google.com", "music.youtube.com" }));
    }

    [Test]
    public void AfterAnOrdinaryFailureTheRouteIsTriedAgain()
    {
        _dns.Clear();

        Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(Search));
        Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(Search));

        Assert.That(_asked, Is.EqualTo(new[] { "www.google.com", "music.youtube.com", "www.google.com", "music.youtube.com" }));
    }

    [Test]
    public async Task RoutedAndOrdinaryConnectionsAreReusedApart()
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        _server.KeepAlive = true;

        await SendAsync(Search);
        await SendAsync(Search);
        _memory.Remember("music.youtube.com");
        await SendAsync(Search);
        await SendAsync(Search);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await SendAsync(Search);

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[]
        {
            (RouteServer.Cover, "www.google.com"), (RouteServer.Cover, "www.google.com"),
            (RouteServer.Own, "music.youtube.com"), (RouteServer.Own, "music.youtube.com"),
            (RouteServer.Cover, "www.google.com"),
        }));
        Assert.That(_server.Handshakes, Is.EqualTo(new[] { (RouteServer.Cover, "www.google.com"), (RouteServer.Own, "music.youtube.com") }));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 1, 0, 2 }));
    }

    [Test]
    public void ACancelledRequestIsNotSentAgain()
    {
        _server.Certificate = (_, _) => null;
        _dns["music.youtube.com"] = RouteServer.Own;
        using var owner = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        Assert.That(async () => await _client.SendAsync(request, owner.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(_server.Handshakes, Has.Count.LessThan(2));
        Assert.That(_counters.Read(RouteFamily.Google)[(int)RouteOutcome.Ordinary], Is.Zero);
    }

    [Test]
    public async Task ARouteThatOnlyHangsIsLeftAlsoWhenItsRequestIsGivenUpSooner()
    {
        var own = _certificates.Issue("music.youtube.com");
        _server.Certificate = (address, _) => address == RouteServer.Cover ? null : own;
        _dns["music.youtube.com"] = RouteServer.Own;
        using var owner = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        var sending = _client.SendAsync(request, owner.Token);
        await UntilAsync(() => !_server.Handshakes.IsEmpty);
        _clock.Advance(TimeSpan.FromSeconds(3));
        owner.Cancel();
        Assert.That(async () => await sending, Throws.InstanceOf<OperationCanceledException>());

        Assert.That(await SendAsync(Search), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 0, 1, 1 }));
    }

    [TestCase(3, true)]
    [TestCase(1, false)]
    public async Task ARouteThatConnectsAndNeverAnswersIsLeftAndItsRequestIsNotRepeated(int seconds, bool left)
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        _server.Held = new TaskCompletionSource().Task;
        using var owner = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, Search) { Content = new StringContent("song") };

        var sending = _client.SendAsync(request, owner.Token);
        await UntilAsync(() => !_server.Requests.IsEmpty);
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        owner.Cancel();
        Assert.That(async () => await sending, Throws.InstanceOf<OperationCanceledException>());

        Assert.That(_memory.Find("music.youtube.com") is not null, Is.EqualTo(left));
        Assert.That(_server.Requests.Select(r => r.Address), Is.EqualTo(new[] { RouteServer.Cover }));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 1, left ? 1 : 0, 0 }));
    }

    [Test]
    public async Task TheTimeAfterARequestWasGivenUpIsNotTheRoutes()
    {
        _server.Certificate = (_, _) => null;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closed = () => closed.TrySetResult();
        using var owner = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        var sending = _client.SendAsync(request, owner.Token);
        await UntilAsync(() => !_server.Handshakes.IsEmpty);
        owner.Cancel();
        Assert.That(async () => await sending, Throws.InstanceOf<OperationCanceledException>());
        _clock.Advance(TimeSpan.FromSeconds(5));
        // The handler keeps a connection nobody waits for five seconds longer.
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // What is decided about the route comes right after that; the test passes without this pause too, it would only see less.
        await Task.Delay(100);

        Assert.That(_memory.Find("music.youtube.com"), Is.Null);
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 0, 0, 0 }));
    }

    [TestCase(3, true)]
    [TestCase(1, false)]
    public async Task AnOrdinaryWayThatOnlyHangsLetsTheRouteBeTriedAgain(int seconds, bool forgotten)
    {
        _server.Certificate = (_, _) => null;
        _dns["music.youtube.com"] = RouteServer.Own;
        _memory.Remember("music.youtube.com");
        using var owner = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        var sending = _client.SendAsync(request, owner.Token);
        await UntilAsync(() => !_server.Handshakes.IsEmpty);
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        owner.Cancel();
        Assert.That(async () => await sending, Throws.InstanceOf<OperationCanceledException>());

        Assert.That(_memory.Find("music.youtube.com") is null, Is.EqualTo(forgotten));
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!done())
            await Task.Delay(20, limit.Token);
    }

    [Test]
    public void WhenBothWaysFailTheErrorIsTheOrdinaryOne()
    {
        _dns.Clear();
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        var error = Assert.ThrowsAsync<HttpRequestException>(async () => await _client.SendAsync(request, CancellationToken.None));

        Assert.That(error!.InnerException, Is.InstanceOf<SocketException>());
        Assert.That(((SocketException)error.InnerException!).SocketErrorCode, Is.EqualTo(SocketError.HostNotFound));
        Assert.That(error.HttpRequestError, Is.EqualTo(HttpRequestError.NameResolutionError));
    }

    [Test]
    public void AnAnswerThatBreaksIsNotFollowedByAnotherRequest()
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        _server.Answer = _ => (0, "");
        using var request = new HttpRequestMessage(HttpMethod.Post, Search) { Content = new StringContent("song") };

        Assert.ThrowsAsync<HttpRequestException>(async () => await _client.SendAsync(request, CancellationToken.None));

        Assert.That(_server.Requests.Select(r => r.Address), Is.EqualTo(new[] { RouteServer.Cover }));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 1, 0, 0 }));
    }

    [Test]
    public async Task ASystemProxyTurnsTheRoutesOff()
    {
        _dns["music.youtube.com"] = RouteServer.Own;
        using var client = new HttpMessageInvoker(Routed(proxy: new WebProxy("http://127.0.0.1:3128")));
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, "music.youtube.com") }));
        Assert.That(_counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 0, 0, 0 }));
    }

    [Test]
    public async Task AHostOutsideTheTableIsConnectedToAsBefore()
    {
        _dns["i1.sndcdn.com"] = RouteServer.Own;

        Assert.That(await SendAsync("https://i1.sndcdn.com/cover.jpg"), Is.EqualTo(HttpStatusCode.OK));

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, "i1.sndcdn.com") }));
        Assert.That(_counters.Read(RouteFamily.SoundCloud), Is.EqualTo(new[] { 0, 0, 0 }));
    }

    [Test]
    public async Task TheJournalAndTheHandlersAboveSeeTheOrdinaryAddress()
    {
        await using var library = await TempLibrary.CreateAsync();
        var journal = new OutboundJournal(library.Writer, library.Time);
        var boundary = new OutboundBoundary(journal, new ExternalServices(new MemorySettings(), library.Writer), () => true, library.Log.For<OutboundBoundary>());
        var seen = new List<Uri?>();
        using var client = new OutboundHttpClientFactory(boundary).CreateClient(Routed(), inner => new Watching(inner, seen));
        using var request = new HttpRequestMessage(HttpMethod.Post, Search) { Content = new StringContent("song") };
        request.Options.Set(OutboundHttpClientFactory.Operation, new OutboundIntent(OutboundOperation.SourceSearch));

        using var response = await client.SendAsync(request);
        var journalled = await journal.ReadAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Select(r => (r.Shown, r.Host)), Is.EqualTo(new[] { ("www.google.com", "music.youtube.com") }));
            Assert.That(seen, Is.EqualTo(new[] { new Uri(Search), new Uri(Search) }));
            Assert.That(response.RequestMessage!.RequestUri, Is.EqualTo(new Uri(Search)));
            Assert.That(journalled, Is.EqualTo(new[]
            {
                new OutboundEntry(OutboundOperation.SourceSearch, OutboundProvider.YouTubeMusic, library.Time.GetUtcNow(), true, false),
            }));
        });
    }

    private async Task<HttpStatusCode> SendAsync(string address)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        using var response = await _client.SendAsync(request, CancellationToken.None);
        return response.StatusCode;
    }

    private OutboundHttpClientFactory.RoutedTransport Routed(TimeSpan? timeout = null, IWebProxy? proxy = null)
    {
        var ordinary = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = (context, token) => OpenAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token),
            SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = _certificates.Trust },
        };
        return new OutboundHttpClientFactory.RoutedTransport(ordinary, _counters, _memory, OpenAsync, proxy ?? new WebProxy(), _certificates.Trust, timeout);
    }

    // The DNS of the tests: a name leads to an address of the server, and one that is not there does not exist.
    private async ValueTask<Stream> OpenAsync(string host, int port, CancellationToken token)
    {
        Assert.That(port, Is.EqualTo(443));
        lock (_asked)
            _asked.Add(host);
        if (host == "www.google.com")
            await Task.Delay(_dnsDelay, token);
        if (!_dns.TryGetValue(host, out var address))
            throw new SocketException((int)SocketError.HostNotFound);
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Parse(address), _server.Port, token);
        return new WatchedStream(client.Client, () => _closed?.Invoke());
    }

    private sealed class WatchedStream(Socket socket, Action closed) : NetworkStream(socket, ownsSocket: true)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            closed();
        }
    }

    private sealed class Watching(HttpMessageHandler inner, List<Uri?> seen) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            seen.Add(request.RequestUri);
            var response = await base.SendAsync(request, token);
            seen.Add(response.RequestMessage!.RequestUri);
            return response;
        }
    }
}
