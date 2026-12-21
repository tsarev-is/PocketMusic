using System.Globalization;
using System.Text.Json;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Tests.Networking;

/// <summary>
/// The wrapper of yt-dlp under the Python of the desktop, with a stand-in of yt-dlp that asks over urllib as the real one does, against a
/// TLS server on loopback. A stand-in of the DNS leads the names to it.
/// </summary>
public sealed class ExtractorRoutesTests
{
    private const string Page = "https://music.youtube.com/watch";
    private const string Node = "rr3---sn-4g5e6nz7.googlevideo.com";
    private const string Routed = "PMCONN\tGoogle\tRouted";
    private const string Failed = "PMCONN\tGoogle\tFailed";
    private const string Ordinary = "PMCONN\tGoogle\tOrdinary";

    private string _root = null!;
    private TestCertificates _certificates = null!;
    private RouteServer _server = null!;
    private Dictionary<string, string> _dns = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("pm-routes-").FullName;
        _certificates = new TestCertificates();
        File.WriteAllText(Path.Combine(_root, "roots.pem"), _certificates.RootPem);
        var package = Directory.CreateDirectory(Path.Combine(_root, "modules", "yt_dlp", "networking")).Parent!.FullName;
        File.WriteAllText(Path.Combine(package, "__init__.py"), StandIn);
        File.WriteAllText(Path.Combine(package, "networking", "__init__.py"), "");
        File.WriteAllText(Path.Combine(package, "networking", "exceptions.py"), Errors);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "site")).FullName, "sitecustomize.py"), Dns);
        var (cover, own) = (_certificates.Issue("*.google.com"), _certificates.Issue("music.youtube.com", "i1.sndcdn.com"));
        _server = new RouteServer { Certificate = (address, _) => address == RouteServer.Cover ? cover : own };
        _dns = new Dictionary<string, string> { ["www.google.com"] = RouteServer.Cover, ["music.youtube.com"] = RouteServer.Own };
    }

    [TearDown]
    public void TearDown()
    {
        _server.Dispose();
        _certificates.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Test]
    public async Task AHostTheDnsDoesNotKnowIsReachedAtTheAddressOfTheCoverName()
    {
        _dns.Remove("music.youtube.com");

        Assert.That(await RunAsync(Page + "?v=1 body"), Is.EqualTo(new[] { Routed, "200 music.youtube.com" }));

        Assert.That(_server.Requests, Is.EqualTo(new[]
        {
            new RouteRequest(RouteServer.Cover, "www.google.com", "music.youtube.com", "POST /watch?v=1 HTTP/1.1", null, "body"),
        }));
    }

    [Test]
    public async Task AMediaNodeIsReachedAtItsOwnAddressUnderTheCoverName()
    {
        _dns[Node] = RouteServer.Own;
        var node = _certificates.Issue("*.googlevideo.com");
        _server.Certificate = (_, _) => node;
        _server.Answer = request => (request.Range is null ? 200 : 206, "part");

        Assert.That(await RunAsync("range", $"https://{Node}/videoplayback"), Is.EqualTo(new[] { Routed, "206 part" }));

        Assert.That(_server.Requests, Is.EqualTo(new[]
        {
            new RouteRequest(RouteServer.Own, "www.google.com", Node, "GET /videoplayback HTTP/1.1", "bytes=100-199", ""),
        }));
    }

    [TestCase("foreign")]
    [TestCase("expired")]
    [TestCase("untrusted")]
    public async Task ACertificateThatIsNotGoodGetsNothingOfTheRequest(string fault)
    {
        using var others = new TestCertificates();
        var own = _certificates.Issue("music.youtube.com");
        var bad = fault switch
        {
            "foreign" => _certificates.Issue("example.com"),
            "expired" => _certificates.Issue(DateTimeOffset.UtcNow.AddDays(-1), "www.google.com"),
            _ => others.Issue("www.google.com"),
        };
        _server.Certificate = (address, _) => address == RouteServer.Cover ? bad : own;

        Assert.That(await RunAsync(Page), Is.EqualTo(new[] { Failed, Ordinary, "200 music.youtube.com" }));

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, "music.youtube.com") }));
    }

    [Test]
    public async Task ARefusalIsTheAnswerAndTheHostThenKeepsTheOrdinaryWayForTenMinutes()
    {
        _server.Answer = request => (request.Address == RouteServer.Cover ? 421 : 200, "");

        var output = await RunAsync(Page + " body", Page, "later", Page);

        Assert.That(output, Is.EqualTo(new[] { Routed, Failed, "421", Ordinary, "200 ", Routed, Failed, "421" }));
        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown, r.Body)), Is.EqualTo(new[]
        {
            (RouteServer.Cover, "www.google.com", "body"), (RouteServer.Own, "music.youtube.com", ""), (RouteServer.Cover, "www.google.com", ""),
        }));
    }

    [Test]
    public async Task ARefusalAfterARedirectOfTheSameHostSendsNothingTwice()
    {
        _server.Answer = request => request.Line.Contains("/watch", StringComparison.Ordinal) ? (302, "https://music.youtube.com/next") : (421, "");

        Assert.That(await RunAsync(Page), Is.EqualTo(new[] { Routed, Routed, Failed, "421" }));
        Assert.That(_server.Requests.Select(r => r.Line), Is.EqualTo(new[] { "GET /watch HTTP/1.1", "GET /next HTTP/1.1" }));
    }

    [Test]
    public async Task ARedirectToAHostWhoseRouteFailsGetsItsOrdinaryConnectionInTheSameRequest()
    {
        _dns["i1.sndcdn.com"] = RouteServer.Own;
        _dns["www.google.com"] = RouteServer.Nobody;
        _server.Answer = request => request.Host == "i1.sndcdn.com" ? (302, Page) : (200, "");

        Assert.That(await RunAsync("https://i1.sndcdn.com/a"), Is.EqualTo(new[] { Failed, Ordinary, "PMREDIRECT\t\"" + Page + "\"", "200 " }));
        Assert.That(_server.Requests.Select(r => r.Host), Is.EqualTo(new[] { "i1.sndcdn.com", "music.youtube.com" }));
    }

    [Test]
    public async Task EveryThreadWhoseRouteFailsGetsItsOwnOrdinaryConnection()
    {
        // The stand-in of the DNS holds the address of the cover until both threads have asked for it.
        _dns["www.google.com"] = RouteServer.Nobody;

        var output = await RunAsync("together", Page, Page);

        const string answer = "200 music.youtube.com";
        Assert.That(output, Is.EquivalentTo(new[] { Failed, Failed, Ordinary, Ordinary, answer, answer, Ordinary, answer }));
        Assert.That(_server.Requests.Select(r => r.Address), Is.EqualTo(new[] { RouteServer.Own, RouteServer.Own, RouteServer.Own }));
    }

    [Test]
    public async Task AnOrdinaryFailureForgetsOnlyTheFailureThatLedToIt() =>
        Assert.That(await RunAsync("forget"), Is.EqualTo(new[] { Failed, Failed, "kept", "forgotten" }));

    [Test]
    public async Task TheAddressAndTheHandshakeShareOneLimit()
    {
        var (cover, own) = (_certificates.Issue("www.google.com"), _certificates.Issue("music.youtube.com"));
        _server.Certificate = (address, _) =>
        {
            if (address == RouteServer.Own)
                return own;
            Thread.Sleep(700);
            return cover;
        };

        Assert.That(await RunAsync("quick", "slow", Page), Is.EqualTo(new[] { Failed, Ordinary, "200 music.youtube.com" }));
    }

    [Test]
    public async Task ARouteWithoutATcpConnectionIsFollowedByOneOrdinaryRequest()
    {
        _dns["www.google.com"] = RouteServer.Nobody;

        Assert.That(await RunAsync(Page), Is.EqualTo(new[] { Failed, Ordinary, "200 music.youtube.com" }));
        Assert.That(_server.Requests.Select(r => r.Address), Is.EqualTo(new[] { RouteServer.Own }));
    }

    [Test]
    public async Task AHandshakeWithoutAnAnswerIsFollowedByOneOrdinaryRequest()
    {
        var own = _certificates.Issue("music.youtube.com");
        _server.Certificate = (address, _) => address == RouteServer.Cover ? null : own;

        Assert.That(await RunAsync("quick", Page), Is.EqualTo(new[] { Failed, Ordinary, "200 music.youtube.com" }));
        Assert.That(_server.Handshakes, Is.EqualTo(new[] { (RouteServer.Cover, "www.google.com"), (RouteServer.Own, "music.youtube.com") }));
    }

    [Test]
    public async Task WhenBothWaysFailTheErrorIsTheOrdinaryOneAndTheRouteIsTriedAgain()
    {
        _dns.Clear();

        Assert.That(await RunAsync(Page, Page), Is.EqualTo(new[] { Failed, Ordinary, "gaierror", Failed, Ordinary, "gaierror" }));
    }

    [Test]
    public async Task AnAnswerWithAnotherErrorIsNotFollowedByAnotherRequest()
    {
        _server.Answer = _ => (403, "");

        Assert.That(await RunAsync(Page), Is.EqualTo(new[] { Routed, "403" }));
        Assert.That(_server.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ASystemProxyTurnsTheRoutesOff()
    {
        Assert.That(await RunAsync([Page], ("https_proxy", "http://127.0.0.1:3128")), Is.EqualTo(new[] { "200 music.youtube.com" }));
        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, "music.youtube.com") }));
    }

    [Test]
    public async Task AHostOutsideTheTableIsConnectedToAsBefore()
    {
        _dns["i1.sndcdn.com"] = RouteServer.Own;

        Assert.That(await RunAsync("https://i1.sndcdn.com/a"), Is.EqualTo(new[] { "200 i1.sndcdn.com" }));
        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, "i1.sndcdn.com") }));
    }

    [Test]
    public async Task TheResidentExtractorTellsOfItsConnectionsBesideTheOutputOfYtDlp()
    {
        var command = ExtractorCommand.Server(Path.Combine(_root, "modules"), [], Environment());
        var request = JsonSerializer.Serialize(new { args = new[] { Page }, cwd = _root, tmp = _root });

        var output = await HostTool.RunAsync("python3", command.Arguments, command.Environment, request + "\n");

        Assert.That(output, Is.EqualTo(new[] { "PMREADY", Routed, "O\t200 music.youtube.com", "X\t0" }));
    }

    // Each argument is the address of a request with its body after a space, or a word: "later" lets more than ten minutes pass, "quick"
    // gives the next requests a second each, "slow" makes the address of the cover take most of it, "range" makes them ask for a part,
    // "together" sends the next two at once and the second of them again, "forget" tries the memory of the wrapper.
    private Task<string[]> RunAsync(params string[] arguments) => RunAsync(arguments, null);

    private Task<string[]> RunAsync(string[] arguments, (string Name, string Value)? variable)
    {
        var environment = Environment();
        if (variable is { } extra)
            environment[extra.Name] = extra.Value;
        var command = ExtractorCommand.Create(_root, _root, _root, _root, _root, compiled: true, arguments);
        return HostTool.RunAsync("python3", command.Arguments, environment);
    }

    // The environment the app gives, without the parts that belong to its own Python.
    private Dictionary<string, string> Environment()
    {
        var environment = new Dictionary<string, string>(ExtractorCommand.BuildEnvironment(_root, _root, _root, _root))
        {
            ["SSL_CERT_FILE"] = Path.Combine(_root, "roots.pem"),
            ["PYTHONPATH"] = Path.Combine(_root, "site"),
            ["TEST_DNS"] = JsonSerializer.Serialize(_dns),
            ["TEST_PORT"] = _server.Port.ToString(CultureInfo.InvariantCulture),
        };
        environment.Remove("PYTHONHOME");
        environment.Remove("LD_LIBRARY_PATH");
        return environment;
    }

    private const string StandIn = """
        import socket, ssl, sys, threading, time, urllib.error, urllib.request
        from yt_dlp.networking.exceptions import HTTPError

        class YoutubeDL:
            timeout = 30

            def urlopen(self, request):
                context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
                context.load_default_certs()
                opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context))
                try:
                    return opener.open(request, timeout=self.timeout)
                except urllib.error.HTTPError as error:
                    raise HTTPError(error) from error

        def ask(ydl, argument, headers):
            address, _, body = argument.partition(' ')
            try:
                with ydl.urlopen(urllib.request.Request(address, body.encode() or None, headers)) as response:
                    sys.stdout.write('%d %s\n' % (response.status, response.read().decode()))
            except HTTPError as error:
                print(error.status)
            except urllib.error.URLError as error:
                print(type(error.reason).__name__)

        def main(argv=None):
            ydl, headers, clock, together = YoutubeDL(), {}, time.monotonic, None
            for argument in sys.argv[1:] if argv is None else argv:
                if argument == 'later':
                    time.monotonic = lambda: clock() + 601
                elif argument == 'quick':
                    ydl.timeout = 1
                elif argument == 'slow':
                    socket.before_cover = lambda: time.sleep(0.7)
                elif argument == 'range':
                    headers['Range'] = 'bytes=100-199'
                elif argument == 'together':
                    socket.before_cover = threading.Barrier(2, timeout=20).wait
                    together = []
                elif argument == 'forget':
                    wrapper = sys.modules['__main__']
                    route = wrapper.routes[0]
                    first, second = wrapper.route_failed('host', route), wrapper.route_failed('host', route)
                    wrapper.forget_failure('host', first)
                    print('kept' if wrapper.last_failure('host') == second else 'lost')
                    wrapper.forget_failure('host', second)
                    print('forgotten' if wrapper.last_failure('host') is None else 'kept')
                elif argument.startswith('https://'):
                    if together is None:
                        ask(ydl, argument, headers)
                        continue
                    together.append(threading.Thread(target=ask, args=(ydl, argument, headers)))
                    if len(together) == 2:
                        [thread.start() for thread in together]
                        [thread.join() for thread in together]
                        together = None
                        ask(ydl, argument, headers)
        """;

    private const string Errors = """
        class HTTPError(Exception):
            def __init__(self, response):
                super().__init__(response)
                self.response, self.status = response, response.status
        """;

    private const string Dns = """
        import json, os, socket

        names, port = json.loads(os.environ['TEST_DNS']), int(os.environ['TEST_PORT'])

        socket.before_cover = lambda: None

        def getaddrinfo(host, asked, *args, **kwargs):
            if host == 'www.google.com':
                socket.before_cover()
            if host not in names:
                raise socket.gaierror(socket.EAI_NONAME, 'Name or service not known')
            return [(socket.AF_INET, socket.SOCK_STREAM, 6, '', (names[host], port))]

        socket.getaddrinfo = getaddrinfo
        """;
}
