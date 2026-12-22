using System.Globalization;
using PocketMusic.Core.Networking;

namespace PocketMusic.Tests.Networking;

/// <summary>
/// The source of the player and its routes, compiled with the JDK of the desktop against small stand-ins of Android and Media3, against a
/// TLS server on loopback. The HTTP client of the JDK stands for the one of Android, which only a device can show.
/// </summary>
public sealed class PlayerRoutesTests
{
    private const string Page = "music.youtube.com";
    private const string Node = "rr3---sn-4g5e6nz7.googlevideo.com";

    private string _classes = null!;
    private string _root = null!;
    private TestCertificates _certificates = null!;
    private RouteServer _server = null!;
    private Dictionary<string, string> _dns = null!;

    [OneTimeSetUp]
    public async Task CompileAsync()
    {
        _classes = Directory.CreateTempSubdirectory("pm-player-").FullName;
        var sources = new[] { "ConnectionRoutes", "CoverNameSocketFactory", "GuardedHttpDataSource", "StreamPolicy", "RadioStreamPolicy", "StreamStall" }
            .Select(name => RepositoryPaths.File("src", "PocketMusic.Android", "Playback", "Java", name + ".java")).ToList();
        foreach (var (path, text) in StandIns)
        {
            var file = Path.Combine(_classes, "src", path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, text);
            sources.Add(file);
        }

        await HostTool.RunAsync("javac", ["-d", _classes, "-Xlint:none", "-nowarn", .. sources]);
    }

    [OneTimeTearDown]
    public void DeleteClasses() => Directory.Delete(_classes, recursive: true);

    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("pm-player-").FullName;
        _certificates = new TestCertificates();
        File.WriteAllText(Path.Combine(_root, "roots.pem"), _certificates.RootPem);
        // The JDK asks the verifier only about a certificate that is not of the host in the address, so the covers answer with those of the hosts.
        var (cover, own) = (_certificates.Issue(Page), _certificates.Issue(Page, "i1.sndcdn.com"));
        _server = new RouteServer { Certificate = (address, _) => address == RouteServer.Cover ? cover : own };
        _dns = new Dictionary<string, string> { ["www.google.com"] = RouteServer.Cover, [Page] = RouteServer.Own };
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
        _dns.Remove(Page);

        Assert.That(await RunAsync(Address(Page) + "?v=1"), Is.EqualTo(new[] { "200 " + Page, "Google 1 0 0" }));

        Assert.That(_server.Requests, Is.EqualTo(new[] { new RouteRequest(RouteServer.Cover, "www.google.com", Page, "GET /a?v=1 HTTP/1.1", null, "") }));
    }

    [Test]
    public async Task TheCertificateOfTheCoverNameIsTaken()
    {
        _dns.Remove(Page);
        var cover = _certificates.Issue("*.google.com");
        _server.Certificate = (_, _) => cover;

        Assert.That((await RunAsync(Address(Page)))[0], Is.EqualTo("200 " + Page));
    }

    [Test]
    public async Task AMediaNodeIsReachedAtItsOwnAddressAndServesARange()
    {
        _dns[Node] = RouteServer.Own;
        var cover = _certificates.Issue("*.google.com");
        _server.Certificate = (_, _) => cover;
        _server.Answer = request => (request.Range is null ? 200 : 206, "part");

        Assert.That(await RunAsync("range", Address(Node)), Is.EqualTo(new[] { "206 part", "Google 1 0 0" }));

        Assert.That(_server.Requests, Is.EqualTo(new[] { new RouteRequest(RouteServer.Own, "www.google.com", Node, "GET /a HTTP/1.1", "bytes=100-", "") }));
    }

    // The cache keeps the length of the answer as the length of the file: a part of it would be a track that ends early.
    [Test]
    public async Task ANodeThatGivesOnlyAPartOfTheFileForItsRangeIsAskedWithoutOne()
    {
        _dns[Node] = RouteServer.Own;
        var cover = _certificates.Issue("*.google.com");
        _server.Certificate = (_, _) => cover;
        _server.Answer = request => request.Range is null ? (200, "whole") : (206, "who");
        _server.ContentRange = "bytes 0-2/5";

        Assert.That((await RunAsync("again", Address(Node)))[0], Is.EqualTo("200 whole"));

        Assert.That(_server.Requests.Select(r => r.Range), Is.EqualTo(new[] { "bytes=0-", null }));
    }

    [Test]
    public async Task ANodeThatGivesOnlyAPartWhateverItIsAskedGivesNoTrack()
    {
        _dns[Node] = RouteServer.Own;
        var cover = _certificates.Issue("*.google.com");
        _server.Certificate = (_, _) => cover;
        _server.Answer = _ => (206, "who");
        _server.ContentRange = "bytes 0-2/5";

        Assert.That((await RunAsync("again", Address(Node)))[0], Is.EqualTo("HttpDataSourceException"));

        Assert.That(_server.Requests.Select(r => r.Range), Is.EqualTo(new[] { "bytes=0-", null }));
    }

    // Without a range the media servers of YouTube hold a stream back to about the speed it plays at.
    [Test]
    public async Task AStreamFromItsFirstByteIsAskedForWithARangeAtAMediaNodeOnly()
    {
        _dns[Node] = RouteServer.Own;
        var cover = _certificates.Issue("*.google.com");
        var pages = _server.Certificate;
        _server.Certificate = (_, _) => cover;
        _server.Answer = request => (request.Range is null ? 200 : 206, "whole");
        _server.ContentRange = "bytes 0-4/5";

        Assert.That((await RunAsync(Address(Node)))[0], Is.EqualTo("206 whole"));
        _server.Certificate = pages;
        Assert.That((await RunAsync(Address(Page)))[0], Is.EqualTo("200 whole"));

        Assert.That(_server.Requests.Select(r => (r.Host, r.Range)), Is.EqualTo(new[] { (Node, "bytes=0-"), (Page, (string?)null) }));
    }

    // The client of Android gives the name of the host to a socket through its parameters; the one of the JDK does not with a verifier of ours.
    [Test]
    public async Task ASocketShowsTheCoverNameWhateverNameItsClientGives()
    {
        _dns[Node] = RouteServer.Own;

        await RunAsync("socket", Address(Node));

        Assert.That(_server.Handshakes, Is.EqualTo(new[] { (RouteServer.Own, "www.google.com") }));
    }

    [Test]
    public async Task AServerThatRefusesTheHostIsFollowedByOneOrdinaryRequest()
    {
        _server.Answer = request => request.Address == RouteServer.Cover ? (421, "") : (206, "part");

        Assert.That(await RunAsync("range", Address(Page)), Is.EqualTo(new[] { "206 part", "Google 1 1 1" }));

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown, r.Range)), Is.EqualTo(new[]
        {
            (RouteServer.Cover, "www.google.com", "bytes=100-"), (RouteServer.Own, Page, "bytes=100-"),
        }));
    }

    [TestCase("foreign")]
    [TestCase("expired")]
    [TestCase("untrusted")]
    public async Task ACertificateThatIsNotGoodGetsNothingOfTheRequest(string fault)
    {
        using var others = new TestCertificates();
        var own = _certificates.Issue(Page);
        var bad = fault switch
        {
            "foreign" => _certificates.Issue("example.com"),
            "expired" => _certificates.Issue(DateTimeOffset.UtcNow.AddDays(-1), "www.google.com"),
            _ => others.Issue("www.google.com"),
        };
        _server.Certificate = (address, _) => address == RouteServer.Cover ? bad : own;

        Assert.That(await RunAsync(Address(Page)), Is.EqualTo(new[] { "200 " + Page, "Google 0 1 1" }));

        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, Page) }));
    }

    [Test]
    public async Task AHandshakeWithoutAnAnswerIsFollowedByOneOrdinaryRequest()
    {
        var own = _certificates.Issue(Page);
        _server.Certificate = (address, _) => address == RouteServer.Cover ? null : own;

        Assert.That(await RunAsync("quick", Address(Page)), Is.EqualTo(new[] { "200 " + Page, "Google 0 1 1" }));
    }

    [Test]
    public async Task WhenBothWaysFailTheErrorIsTheOrdinaryOne()
    {
        _dns.Clear();

        Assert.That(await RunAsync(Address(Page)), Is.EqualTo(new[] { "UnknownHostException", "Google 0 1 1" }));
    }

    [TestCase("certificate")]
    [TestCase("refusal")]
    public async Task AHostWhoseRouteFailedKeepsTheOrdinaryWayForTenMinutes(string fault)
    {
        if (fault == "certificate")
        {
            var (foreign, own) = (_certificates.Issue("example.com"), _certificates.Issue(Page));
            _server.Certificate = (address, _) => address == RouteServer.Cover ? foreign : own;
        }
        else
            _server.Answer = request => (request.Address == RouteServer.Cover ? 421 : 200, "");

        var output = await RunAsync(Address(Page), Address(Page), "later", Address(Page));

        Assert.That(output[..3].Select(line => line[..3]), Is.All.EqualTo("200"));
        Assert.That(output[3], Does.EndWith(" 2 3"));
        Assert.That(_server.Handshakes.Select(h => h.Address),
            Is.EqualTo(new[] { RouteServer.Cover, RouteServer.Own, RouteServer.Own, RouteServer.Cover, RouteServer.Own }));
    }

    [Test]
    public async Task AfterAnOrdinaryFailureTheRouteIsTriedAgain()
    {
        _dns.Clear();

        Assert.That(await RunAsync(Address(Page), Address(Page)), Is.EqualTo(new[] { "UnknownHostException", "UnknownHostException", "Google 0 2 2" }));
    }

    // The time may also be over before the platform has begun to connect.
    [TestCase("limit")]
    [TestCase("no-time")]
    public async Task ARouteThatTakesTooLongIsEnded(string limit)
    {
        var own = _certificates.Issue(Page);
        _server.Certificate = (address, _) =>
        {
            if (address == RouteServer.Cover)
                Thread.Sleep(1000);
            return own;
        };

        Assert.That(await RunAsync(limit, Address(Page)), Is.EqualTo(new[] { "200 " + Page, "Google 0 1 1" }));

        Assert.That(_server.Requests.Select(r => r.Address), Is.EqualTo(new[] { RouteServer.Own }));
    }

    [Test]
    public async Task ARouteThatConnectsAndGivesNoAnswerIsLeftForTheNextRequest()
    {
        using var end = new ManualResetEventSlim();
        _server.Answer = request =>
        {
            if (request.Address == RouteServer.Cover)
                end.Wait();
            return (200, request.Host);
        };

        try
        {
            Assert.That(await RunAsync("stall", "quick", Address(Page), Address(Page)), Is.EqualTo(new[] { "SocketTimeoutException", "200 " + Page, "Google 1 1 1" }));
        }
        finally
        {
            end.Set();
        }
    }

    [Test]
    public async Task ARouteThatIsSilentUntilThePlayerGivesUpIsLeftForTheNextRequest()
    {
        var own = _certificates.Issue(Page);
        _server.Certificate = (address, _) =>
        {
            if (address != RouteServer.Cover)
                return own;
            File.WriteAllText(Path.Combine(_root, "silent"), string.Empty);
            return null;
        };

        Assert.That(await RunAsync("stall", "give-up", Address(Page), Address(Page)), Is.EqualTo(new[] { "IOException", "200 " + Page, "Google 0 1 1" }));

        Assert.That(_server.Handshakes.Select(h => h.Address), Is.EqualTo(new[] { RouteServer.Cover, RouteServer.Own }));
    }

    [Test]
    public async Task AnOrdinaryWayThatGivesNoAnswerIsLeftForTheRoute()
    {
        using var end = new ManualResetEventSlim();
        var covers = 0;
        _server.Answer = request =>
        {
            if (request.Address == RouteServer.Cover)
                return (Interlocked.Increment(ref covers) == 1 ? 421 : 200, request.Host);
            end.Wait();
            return (200, request.Host);
        };

        try
        {
            Assert.That(await RunAsync("stall", "quick", Address(Page), Address(Page)), Is.EqualTo(new[] { "SocketTimeoutException", "200 " + Page, "Google 2 1 1" }));
        }
        finally
        {
            end.Set();
        }
    }

    [Test]
    public async Task AHostHeaderOfTheExtractorIsDropped()
    {
        _dns["i1.sndcdn.com"] = RouteServer.Own;

        await RunAsync("host", Address(Page), Address("i1.sndcdn.com"));

        Assert.That(_server.Requests.Select(r => (r.Address, r.Host)), Is.EqualTo(new[] { (RouteServer.Cover, Page), (RouteServer.Own, "i1.sndcdn.com") }));
    }

    [TestCase("end-refused", "Google 0 0 0", TestName = "A source ended during the handshake does not ask in the ordinary way")]
    [TestCase("end-taken", "Google 1 0 0", TestName = "A source ended after the handshake does not ask in the ordinary way")]
    [TestCase("end-late", "Google 1 1 0", TestName = "A source ended after a refusal does not ask in the ordinary way")]
    public async Task ASourceEndedDuringItsRouteDoesNotAskInTheOrdinaryWay(string when, string counts)
    {
        _server.Answer = _ => (421, "");

        Assert.That(await RunAsync(when, Address(Page)), Is.EqualTo(new[] { "IOException", counts }));

        Assert.That(_server.Handshakes.Select(h => h.Address), Is.EqualTo(new[] { RouteServer.Cover }));
    }

    [Test]
    public async Task AnEndedSourceAsksInNeitherWay()
    {
        Assert.That(await RunAsync("cancel", Address(Page)), Is.EqualTo(new[] { "IOException", "Google 0 0 0" }));
        Assert.That(_server.Handshakes, Is.Empty);
    }

    [Test]
    public async Task ASystemProxyTurnsTheRoutesOff()
    {
        // The proxy does not answer, so the request fails there.
        Assert.That(await RunAsync("proxy", Address(Page)), Is.EqualTo(new[] { "ConnectException", "Google 0 0 0" }));
        Assert.That(_server.Handshakes, Is.Empty);
    }

    [Test]
    public async Task AHostOutsideTheTableIsConnectedToAsBefore()
    {
        _dns["i1.sndcdn.com"] = RouteServer.Own;

        Assert.That(await RunAsync(Address("i1.sndcdn.com")), Is.EqualTo(new[] { "200 i1.sndcdn.com", "Google 0 0 0" }));
        Assert.That(_server.Requests.Select(r => (r.Address, r.Shown)), Is.EqualTo(new[] { (RouteServer.Own, "i1.sndcdn.com") }));
    }

    private string Address(string host) => string.Create(CultureInfo.InvariantCulture, $"https://{host}:{_server.Port}/a");

    private async Task<string[]> RunAsync(params string[] arguments)
    {
        var hosts = Path.Combine(_root, "hosts");
        await File.WriteAllLinesAsync(hosts, _dns.Select(name => name.Value + " " + name.Key));
        return await HostTool.RunAsync("java",
        [
            "-XX:TieredStopAtLevel=1", "-Djdk.net.hosts.file=" + hosts, "-Dsun.net.http.allowRestrictedHeaders=true", "-cp", _classes,
            "com.pocketmusic.playback.Main", _root, ConnectionRoutes.Json, .. arguments,
        ]);
    }

    // The parts of Android, org.json and Media3 that the classes use, and the program that runs the source.
    private static readonly (string Path, string Text)[] StandIns =
    [
        ("android/net/Uri.java", """
            package android.net;

            public final class Uri {
                private final String text;

                private Uri(String text) {
                    this.text = text;
                }

                public static Uri parse(String text) {
                    return new Uri(text);
                }

                public String getScheme() {
                    return text.substring(0, text.indexOf(':'));
                }

                @Override
                public String toString() {
                    return text;
                }
            }
            """),
        ("android/net/ssl/SSLSockets.java", """
            package android.net.ssl;

            import javax.net.ssl.SSLSocket;

            public final class SSLSockets {
                public static boolean isSupportedSocket(SSLSocket socket) {
                    return true;
                }

                public static void setUseSessionTickets(SSLSocket socket, boolean use) {
                }
            }
            """),
        ("androidx/media3/common/C.java", """
            package androidx.media3.common;

            public final class C {
                public static final int LENGTH_UNSET = -1;
                public static final int RESULT_END_OF_INPUT = -1;
            }
            """),
        ("androidx/media3/common/PlaybackException.java", """
            package androidx.media3.common;

            public final class PlaybackException {
                public static final int ERROR_CODE_IO_UNSPECIFIED = 2000;
                public static final int ERROR_CODE_IO_NETWORK_CONNECTION_FAILED = 2001;
                public static final int ERROR_CODE_IO_NO_PERMISSION = 2006;
            }
            """),
        ("androidx/media3/datasource/DataSpec.java", """
            package androidx.media3.datasource;

            import android.net.Uri;
            import java.util.Collections;
            import java.util.Map;

            public final class DataSpec {
                public final Uri uri;
                public final long position;
                public final long length = -1;
                public final Map<String, String> httpRequestHeaders = Collections.emptyMap();

                public DataSpec(Uri uri, long position) {
                    this.uri = uri;
                    this.position = position;
                }
            }
            """),
        ("androidx/media3/datasource/BaseDataSource.java", """
            package androidx.media3.datasource;

            import android.net.Uri;
            import java.io.IOException;
            import java.util.List;
            import java.util.Map;

            public abstract class BaseDataSource {
                protected BaseDataSource(boolean isNetwork) {
                }

                public abstract long open(DataSpec dataSpec) throws IOException;

                public abstract int read(byte[] buffer, int offset, int length) throws IOException;

                public abstract Uri getUri();

                public abstract Map<String, List<String>> getResponseHeaders();

                public abstract void close() throws IOException;

                protected final void transferInitializing(DataSpec dataSpec) {
                }

                protected final void transferStarted(DataSpec dataSpec) {
                }

                protected final void bytesTransferred(int count) {
                }

                protected final void transferEnded() {
                }
            }
            """),
        ("androidx/media3/datasource/HttpDataSource.java", """
            package androidx.media3.datasource;

            import java.io.IOException;
            import java.util.List;
            import java.util.Map;

            public interface HttpDataSource {
                class HttpDataSourceException extends IOException {
                    public static final int TYPE_OPEN = 1;
                    public static final int TYPE_READ = 2;

                    public HttpDataSourceException(String message, DataSpec dataSpec, int code, int type) {
                        super(message);
                    }

                    public HttpDataSourceException(IOException cause, DataSpec dataSpec, int code, int type) {
                        super(cause);
                    }

                    public static HttpDataSourceException createForIOException(IOException cause, DataSpec dataSpec, int type) {
                        return new HttpDataSourceException(cause, dataSpec, 0, type);
                    }
                }

                final class InvalidResponseCodeException extends HttpDataSourceException {
                    public InvalidResponseCodeException(int code, String message, IOException cause, Map<String, List<String>> headers,
                            DataSpec dataSpec, byte[] body) {
                        super("Status " + code, dataSpec, 0, TYPE_OPEN);
                    }
                }
            }
            """),
        ("org/json/JSONException.java", """
            package org.json;

            public class JSONException extends Exception {
                public JSONException(String message) {
                    super(message);
                }
            }
            """),
        ("org/json/JSONObject.java", """
            package org.json;

            import java.util.HashMap;
            import java.util.Map;

            public final class JSONObject {
                final Map<String, Object> fields = new HashMap<>();

                private Object field(String name) throws JSONException {
                    Object value = fields.get(name);
                    if (value == null) {
                        throw new JSONException("No value for " + name);
                    }
                    return value;
                }

                public String getString(String name) throws JSONException {
                    return (String) field(name);
                }

                public boolean getBoolean(String name) throws JSONException {
                    return (Boolean) field(name);
                }

                public JSONArray getJSONArray(String name) throws JSONException {
                    return (JSONArray) field(name);
                }
            }
            """),
        ("org/json/JSONArray.java", """
            package org.json;

            import java.util.ArrayList;
            import java.util.List;

            // Reads arrays, objects, strings without escapes and booleans: all the table has.
            public final class JSONArray {
                private final List<Object> items = new ArrayList<>();
                private final String text;
                private int at;

                public JSONArray(String text) throws JSONException {
                    this.text = text;
                    if (text.charAt(0) != '[') {
                        throw new JSONException("Not an array");
                    }
                    at = 1;
                    while (text.charAt(at) != ']') {
                        items.add(value());
                        if (text.charAt(at) == ',') {
                            at++;
                        }
                    }
                    at++;
                }

                private Object value() throws JSONException {
                    char first = text.charAt(at);
                    if (first == '"') {
                        int end = text.indexOf('"', at + 1);
                        String value = text.substring(at + 1, end);
                        at = end + 1;
                        return value;
                    }
                    if (first == '[') {
                        JSONArray value = new JSONArray(text.substring(at));
                        at += value.at;
                        return value;
                    }
                    if (first == '{') {
                        JSONObject value = new JSONObject();
                        at++;
                        while (text.charAt(at) != '}') {
                            String name = (String) value();
                            at++;
                            value.fields.put(name, value());
                            if (text.charAt(at) == ',') {
                                at++;
                            }
                        }
                        at++;
                        return value;
                    }
                    boolean value = text.startsWith("true", at);
                    at += value ? 4 : 5;
                    return value;
                }

                public int length() {
                    return items.size();
                }

                public String getString(int index) {
                    return (String) items.get(index);
                }

                public JSONObject getJSONObject(int index) {
                    return (JSONObject) items.get(index);
                }
            }
            """),
        ("com/pocketmusic/playback/Main.java", """
            package com.pocketmusic.playback;

            import android.net.Uri;
            import androidx.media3.datasource.DataSpec;
            import java.io.ByteArrayOutputStream;
            import java.io.FileInputStream;
            import java.io.FileOutputStream;
            import java.io.IOException;
            import java.io.InputStream;
            import java.io.OutputStream;
            import java.net.InetSocketAddress;
            import java.net.Proxy;
            import java.net.ProxySelector;
            import java.net.Socket;
            import java.net.SocketAddress;
            import java.net.URI;
            import java.net.URL;
            import java.security.KeyStore;
            import java.security.cert.Certificate;
            import java.security.cert.CertificateFactory;
            import java.security.cert.X509Certificate;
            import java.util.Collections;
            import java.util.HashMap;
            import java.util.List;
            import java.util.Map;
            import java.util.concurrent.TimeUnit;
            import javax.net.ssl.HttpsURLConnection;
            import javax.net.ssl.SNIHostName;
            import javax.net.ssl.SSLParameters;
            import javax.net.ssl.SSLSession;
            import javax.net.ssl.SSLSocket;

            // Opens addresses with the source of the player and prints the status and the body of each, or the kind of the error, and then the
            // counters of the family Google. "range" asks from the hundredth byte, "quick" gives a request a second, "cancel" ends the source
            // before it opens, "end-refused" and "end-taken" end it while the certificate is checked, which then fails or passes, "end-late" ends
            // it when the failure of the route is remembered, "later" lets ten minutes pass, "limit" leaves a route 300 ms and "no-time" none, "host" adds a header
            // of another host, "again" is for a file asked for twice, each time with the leave of the policy, "stall" calls a way silent after 300 ms, "give-up" ends the request 400 ms after the server began to be silent,
            // "proxy" sets a proxy of the system, "socket" makes only TLS, as the client of Android does.
            final class Main {
                private static final Map<String, String> headers = new HashMap<>();
                private static String ending;
                private static int requests = 1;
                private static volatile GuardedHttpDataSource current;

                public static void main(String[] args) throws Exception {
                    trust(args[0]);
                    HttpsURLConnection.setDefaultHostnameVerifier(Main::isFor);
                    ConnectionRoutes.use(args[1]);
                    long position = 0;
                    StreamStall stall = null;
                    boolean cancel = false;
                    boolean socket = false;
                    for (int i = 2; i < args.length; i++) {
                        switch (args[i]) {
                            case "range": position = 100; break;
                            case "quick": stall = new Quick(); break;
                            case "cancel": cancel = true; break;
                            case "end-refused":
                            case "end-taken": ending = args[i]; break;
                            case "end-late": ConnectionRoutes.clock = () -> { current.cancel(); return System.nanoTime(); }; break;
                            case "later": ConnectionRoutes.clock = () -> System.nanoTime() + TimeUnit.MINUTES.toNanos(10); break;
                            case "limit": ConnectionRoutes.connectionMs = 300; break;
                            case "no-time": ConnectionRoutes.connectionMs = 0; break;
                            case "stall": ConnectionRoutes.stallMs = 300; break;
                            case "give-up": giveUp(new java.io.File(args[0], "silent")); break;
                            case "again": requests = 2; break;
                            case "host": headers.put("hOsT", "example.org"); break;
                            case "proxy": ProxySelector.setDefault(new Behind()); break;
                            case "socket": socket = true; break;
                            default:
                                if (socket) {
                                    shake(new URL(args[i]));
                                } else {
                                    System.out.println(ask(args[i], position, stall, cancel));
                                }
                        }
                    }
                    int[] counts = ConnectionRoutes.counts("Google");
                    System.out.println("Google " + counts[0] + " " + counts[1] + " " + counts[2]);
                }

                private static String ask(String address, long position, StreamStall stall, boolean cancel) {
                    int[] asked = new int[1];
                    GuardedHttpDataSource source = new GuardedHttpDataSource((url, redirect) -> {
                        asked[0]++;
                        return url.equals(address) && !redirect;
                    }, headers, stall);
                    current = source;
                    if (cancel) {
                        source.cancel();
                    }
                    try {
                        source.open(new DataSpec(Uri.parse(address), position));
                        String line = source.getResponseHeaders().get(null).get(0).split(" ")[1];
                        ByteArrayOutputStream body = new ByteArrayOutputStream();
                        byte[] buffer = new byte[64];
                        for (int read; (read = source.read(buffer, 0, buffer.length)) != -1; ) {
                            body.write(buffer, 0, read);
                        }
                        if (asked[0] != requests || !source.getUri().toString().equals(address)) {
                            return "The policy or the caller saw another address.";
                        }
                        source.close();
                        return line + " " + body;
                    } catch (IOException e) {
                        return (e.getCause() == null ? e : e.getCause()).getClass().getSimpleName();
                    }
                }

                private static void giveUp(java.io.File silent) {
                    Thread owner = new Thread(() -> {
                        try {
                            while (!silent.exists()) {
                                Thread.sleep(5);
                            }
                            Thread.sleep(400);
                        } catch (InterruptedException e) {
                            return;
                        }
                        current.cancel();
                    });
                    owner.setDaemon(true);
                    owner.start();
                }

                private static void shake(URL url) throws IOException {
                    Socket plain = new Socket(url.getHost(), url.getPort());
                    try (SSLSocket secured = (SSLSocket) new CoverNameSocketFactory("www.google.com").createSocket(plain, url.getHost(), url.getPort(), true)) {
                        SSLParameters parameters = secured.getSSLParameters();
                        parameters.setServerNames(Collections.singletonList(new SNIHostName(url.getHost())));
                        secured.setSSLParameters(parameters);
                        secured.startHandshake();
                    }
                }

                // The root of the test becomes the trusted one of the system.
                private static void trust(String root) throws Exception {
                    KeyStore store = KeyStore.getInstance("PKCS12");
                    store.load(null, null);
                    try (InputStream pem = new FileInputStream(root + "/roots.pem")) {
                        Certificate certificate = CertificateFactory.getInstance("X.509").generateCertificate(pem);
                        store.setCertificateEntry("root", certificate);
                    }
                    try (OutputStream file = new FileOutputStream(root + "/roots.p12")) {
                        store.store(file, "password".toCharArray());
                    }
                    System.setProperty("javax.net.ssl.trustStore", root + "/roots.p12");
                    System.setProperty("javax.net.ssl.trustStorePassword", "password");
                }

                // The verifier of Android compares the names of the certificate; the one of the JDK refuses every name.
                private static boolean isFor(String host, SSLSession session) {
                    if (ending != null) {
                        current.cancel();
                        return ending.equals("end-taken");
                    }
                    try {
                        X509Certificate certificate = (X509Certificate) session.getPeerCertificates()[0];
                        for (List<?> name : certificate.getSubjectAlternativeNames()) {
                            if (name.get(1).equals(host) || name.get(1).equals("*" + host.substring(host.indexOf('.')))) {
                                return true;
                            }
                        }
                        return false;
                    } catch (Exception e) {
                        return false;
                    }
                }

                private static final class Quick implements StreamStall {
                    @Override
                    public long stalled(long alreadyMs) {
                        return 2000;
                    }

                    @Override
                    public boolean renew() {
                        return false;
                    }

                    @Override
                    public void goesOn() {
                    }

                    @Override
                    public void began() {
                    }
                }

                private static final class Behind extends ProxySelector {
                    @Override
                    public List<Proxy> select(URI uri) {
                        return Collections.singletonList(new Proxy(Proxy.Type.HTTP, new InetSocketAddress("127.0.0.4", 9)));
                    }

                    @Override
                    public void connectFailed(URI uri, SocketAddress address, IOException e) {
                    }
                }
            }
            """),
    ];
}
