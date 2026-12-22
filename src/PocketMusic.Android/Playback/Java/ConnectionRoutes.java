package com.pocketmusic.playback;

import java.io.IOException;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.ProxySelector;
import java.net.URI;
import java.net.URISyntaxException;
import java.net.URL;
import java.net.URLConnection;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicIntegerArray;
import java.util.function.LongSupplier;
import javax.net.ssl.HostnameVerifier;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLSession;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * The connection routes of the app for the requests of the player. The app hands its table over at start. A connection to a host of the
 * table goes to the address of its rule and shows the cover name in TLS; the real name travels in the Host header, inside the encryption.
 */
public final class ConnectionRoutes {
    /** The answer of a server that does not serve the host of the request. */
    static final int MISDIRECTED = 421;

    /** The time for the address, the TCP connection and the TLS handshake of a route together. */
    static volatile long connectionMs = 10_000;

    /** A way that has given nothing for this long has failed when its request is given up; one ended sooner tells nothing about it. */
    static volatile long stallMs = 2_500;

    /** Measures the time that has passed, in nanoseconds. */
    static volatile LongSupplier clock = System::nanoTime;

    private static final long MEMORY_NS = TimeUnit.MINUTES.toNanos(10);

    // The places of the outcomes in the numbers of a family: the same order as in the table of the app.
    private static final int ROUTED = 0;
    private static final int FAILED = 1;
    private static final int ORDINARY = 2;

    private static final Map<String, AtomicIntegerArray> COUNTS = new ConcurrentHashMap<>();
    // The hosts whose route failed, and when.
    private static final Map<String, Long> FAILURES = new ConcurrentHashMap<>();
    private static volatile List<Route> routes = Collections.emptyList();

    private ConnectionRoutes() {}

    /** Takes the table; called once, before the player asks for anything. */
    public static void use(String json) throws JSONException {
        JSONArray rules = new JSONArray(json);
        List<Route> table = new ArrayList<>();
        for (int i = 0; i < rules.length(); i++) {
            table.add(new Route(rules.getJSONObject(i)));
        }
        routes = table;
    }

    /** The connections of a family since the app started: made by a route, failed by a route, and ordinary ones after a failure. */
    public static int[] counts(String family) {
        AtomicIntegerArray counts = COUNTS.get(family);
        return counts == null ? new int[3] : new int[] {counts.get(ROUTED), counts.get(FAILED), counts.get(ORDINARY)};
    }

    /** The route of an address, or null for one outside the table or behind a proxy of the system. */
    static Route find(URL url) {
        if (!"https".equals(url.getProtocol())) {
            return null;
        }
        String host = name(url.getHost());
        for (Route route : routes) {
            if (route.matches(host)) {
                return isDirect(host) ? route : null;
            }
        }
        return null;
    }

    /** The last failure of the route of a host, or null when the route may be tried: for ten minutes the host keeps the ordinary way. */
    static Long lastFailure(URL url) {
        Long failed = FAILURES.get(name(url.getHost()));
        return failed != null && clock.getAsLong() - failed < MEMORY_NS ? failed : null;
    }

    /** Lets the route be tried again after the ordinary way failed too; a failure later than the one that led to it stays remembered. */
    static void forget(URL url, Long failed) {
        if (failed != null) {
            FAILURES.remove(name(url.getHost()), failed);
        }
    }

    private static String name(String host) {
        return (host.endsWith(".") ? host.substring(0, host.length() - 1) : host).toLowerCase(Locale.ROOT);
    }

    private static boolean isDirect(String host) {
        ProxySelector selector = ProxySelector.getDefault();
        if (selector == null) {
            return true;
        }
        try {
            for (Proxy proxy : selector.select(new URI("https", host, "/", null))) {
                if (proxy.type() != Proxy.Type.DIRECT) {
                    return false;
                }
            }
            return true;
        } catch (URISyntaxException e) {
            return false;
        }
    }

    /** One rule of the table. */
    static final class Route {
        private final List<String> hosts = new ArrayList<>();
        private final String cover;
        private final boolean atCover;
        private final AtomicIntegerArray counts;
        private CoverNameSocketFactory sockets;

        private Route(JSONObject rule) throws JSONException {
            JSONArray names = rule.getJSONArray("hosts");
            for (int i = 0; i < names.length(); i++) {
                hosts.add(names.getString(i));
            }
            cover = rule.getString("cover");
            atCover = rule.getBoolean("atCover");
            counts = COUNTS.computeIfAbsent(rule.getString("family"), family -> new AtomicIntegerArray(3));
        }

        private boolean matches(String host) {
            for (String name : hosts) {
                if (name.startsWith("*.") ? host.endsWith(name.substring(1)) : host.equals(name)) {
                    return true;
                }
            }
            return false;
        }

        /** A connection to the address by this route, not connected yet. */
        HttpURLConnection open(URL url) throws IOException {
            // The platform looks up the host of the URL and shows the same name in TLS: with the cover name there, both are the cover's.
            URL target = atCover ? new URL("https", cover, url.getPort(), url.getFile()) : url;
            URLConnection opened = target.openConnection(Proxy.NO_PROXY);
            if (!(opened instanceof HttpsURLConnection)) {
                throw new IOException("The platform has another kind of connections.");
            }
            HttpsURLConnection connection = (HttpsURLConnection) opened;
            if (atCover) {
                boolean usual = url.getPort() == -1 || url.getPort() == url.getDefaultPort();
                connection.setRequestProperty("Host", usual ? url.getHost() : url.getHost() + ":" + url.getPort());
            } else {
                connection.setSSLSocketFactory(sockets());
            }
            connection.setHostnameVerifier(new Names(this, name(url.getHost())));
            return connection;
        }

        /** Remembers and counts that this route did not connect or that its server refused the host. */
        void failed(URL url) {
            FAILURES.put(name(url.getHost()), clock.getAsLong());
            counts.incrementAndGet(FAILED);
        }

        /** Counts an ordinary attempt after a failure of this route. */
        void ordinary() {
            counts.incrementAndGet(ORDINARY);
        }

        private synchronized CoverNameSocketFactory sockets() throws IOException {
            if (sockets == null) {
                sockets = new CoverNameSocketFactory(cover);
            }
            return sockets;
        }
    }

    /**
     * Takes a certificate issued for the real host or for the cover name; the chain has been checked by then as for any connection. The
     * platform asks once per connection it makes, and reuses a connection only for an equal verifier, which is one of the same host.
     */
    private static final class Names implements HostnameVerifier {
        private final Route route;
        private final String host;

        Names(Route route, String host) {
            this.route = route;
            this.host = host;
        }

        @Override
        public boolean verify(String asked, SSLSession session) {
            HostnameVerifier usual = HttpsURLConnection.getDefaultHostnameVerifier();
            boolean good = usual.verify(host, session) || usual.verify(route.cover, session);
            if (good) {
                route.counts.incrementAndGet(ROUTED);
            }
            return good;
        }

        @Override
        public boolean equals(Object other) {
            return other instanceof Names && ((Names) other).route == route && ((Names) other).host.equals(host);
        }

        @Override
        public int hashCode() {
            return host.hashCode();
        }
    }
}
