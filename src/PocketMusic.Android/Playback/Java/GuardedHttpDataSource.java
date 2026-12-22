package com.pocketmusic.playback;

import android.net.Uri;
import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.datasource.BaseDataSource;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.HttpDataSource;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.MalformedURLException;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Reads a preview stream (an HLS playlist, its child playlists and segments, or a progressive file) over HTTPS, or the stream of a radio
 * station over HTTP or HTTPS. Redirects are followed by hand: the policy is asked before the first request and before every redirected
 * one, so no request leaves for an address the outbound boundary would refuse, or for a source the owner switched off.
 */
final class GuardedHttpDataSource extends BaseDataSource {
    private static final int MAX_REDIRECTS = 5;
    private static final int TIMEOUT_MS = 8000;

    // The media servers of YouTube give a request without a range hardly faster than the track plays, about 32 KB/s; the same file asked for
    // with one, also from its first byte, comes at the full speed of the network.
    private static final String MEDIA_NODES = ".googlevideo.com";
    private static final ScheduledThreadPoolExecutor LIMITS = limits();

    private final StreamPolicy policy;
    private final Map<String, String> headers;
    private final boolean radio;
    private final StreamStall stall;
    private DataSpec dataSpec;
    private HttpURLConnection connection;
    private final Object connecting = new Object();
    private HttpURLConnection opening;
    private boolean cancelled;
    private InputStream stream;
    private Uri uri;
    private long bytesToRead;
    private long bytesRead;
    private boolean opened;
    // The range of the whole file was asked for by itself, and a server that gave only a part of the file for it is asked without one.
    private boolean wholeAsked;
    private boolean rangeRefused;

    GuardedHttpDataSource(StreamPolicy policy, Map<String, String> headers) {
        this(policy, headers, false, null);
    }

    // A network track: the requests share the patience of its stream.
    GuardedHttpDataSource(StreamPolicy policy, Map<String, String> headers, StreamStall stall) {
        this(policy, headers, false, stall);
    }

    // A radio source: plain HTTP is allowed (many stations have no HTTPS), and a refused address is the station refusing.
    GuardedHttpDataSource(StreamPolicy policy, Map<String, String> headers, boolean radio) {
        this(policy, headers, radio, null);
    }

    private GuardedHttpDataSource(StreamPolicy policy, Map<String, String> headers, boolean radio, StreamStall stall) {
        super(/* isNetwork= */ true);
        this.stall = stall;
        this.policy = policy;
        this.headers = headers;
        this.radio = radio;
    }

    @Override
    public long open(DataSpec dataSpec) throws HttpDataSource.HttpDataSourceException {
        if (!(policy instanceof RadioStreamPolicy)) {
            return openGuarded(dataSpec, -1);
        }
        // A radio stream: the first request is written to the journal before it leaves, and the opening completes the entry.
        RadioStreamPolicy radioPolicy = (RadioStreamPolicy) policy;
        String address = dataSpec.uri.toString();
        long attempt = "https".equals(dataSpec.uri.getScheme()) || "http".equals(dataSpec.uri.getScheme()) ? radioPolicy.begin(address) : -1;
        if (attempt < 0) {
            throw refused(dataSpec);
        }
        boolean ok = false;
        try {
            long length = openGuarded(dataSpec, attempt);
            ok = true;
            return length;
        } finally {
            radioPolicy.opened(attempt, ok);
        }
    }

    // Connecting and the first answer may take what is left of the patience together.
    private int timeout() throws SocketTimeoutException {
        if (stall == null) {
            return TIMEOUT_MS;
        }
        long left = stall.stalled(0) / 2;
        if (left <= 0) {
            throw new SocketTimeoutException("The stream has been silent for too long.");
        }
        return (int) Math.min(TIMEOUT_MS, left);
    }

    /** Ends a request or a blocked read from another thread, and every request it would open later. */
    void cancel() {
        HttpURLConnection running;
        synchronized (connecting) {
            cancelled = true;
            running = opening;
        }
        if (running != null) {
            running.disconnect();
        }
    }

    // A connection is known to cancel() before it connects; one opened after the end does not connect.
    private void register(HttpURLConnection current) throws IOException {
        synchronized (connecting) {
            if (cancelled) {
                throw new IOException("The request was ended.");
            }
            opening = current;
        }
    }

    private HttpDataSource.HttpDataSourceException refused(DataSpec dataSpec) {
        return new HttpDataSource.HttpDataSourceException("The address of the stream is not allowed.", dataSpec,
                radio ? PlaybackException.ERROR_CODE_IO_NO_PERMISSION : PlaybackException.ERROR_CODE_IO_UNSPECIFIED,
                HttpDataSource.HttpDataSourceException.TYPE_OPEN);
    }

    // Connects by the route of the host, if it has one. A route that does not connect, or whose server refuses the host, is followed by one
    // ordinary attempt, and the host keeps the ordinary way for a while; a connection that was made and then broke is not tried again. A way
    // that stays silent until the player gives the request up counts as failed too: the next request goes the other way at once.
    private HttpURLConnection connect(URL url, DataSpec dataSpec) throws IOException {
        ConnectionRoutes.Route route = ConnectionRoutes.find(url);
        if (route != null && ConnectionRoutes.lastFailure(url) == null) {
            HttpURLConnection routed = connectByRoute(route, url, dataSpec);
            if (routed != null) {
                return routed;
            }
            route.failed(url);
        }
        HttpURLConnection ordinary = prepare((HttpURLConnection) url.openConnection(), url, dataSpec);
        if (route == null) {
            ordinary.connect();
            return ordinary;
        }
        Long failed = ConnectionRoutes.lastFailure(url);
        route.ordinary();
        long began = System.nanoTime();
        try {
            ordinary.connect();
            ordinary.getResponseCode();
        } catch (IOException e) {
            if (!isCancelled() || isStalled(began)) {
                ConnectionRoutes.forget(url, failed);
            }
            throw e;
        }
        return ordinary;
    }

    // Null when the route did not connect in time or its server refused the host; an ended request throws instead.
    private HttpURLConnection connectByRoute(ConnectionRoutes.Route route, URL url, DataSpec dataSpec) throws IOException {
        HttpURLConnection routed;
        try {
            routed = route.open(url);
        } catch (IOException e) {
            return null;
        }
        prepare(routed, url, dataSpec);
        long began = System.nanoTime();
        // The timeouts of the connection are for each address and each read, so the time of the whole is watched from outside.
        // Until the platform has begun to connect there is nothing to end, so a connection out of time is ended again until it is.
        AtomicBoolean settled = new AtomicBoolean();
        AtomicBoolean late = new AtomicBoolean();
        ScheduledFuture<?> limit = LIMITS.scheduleWithFixedDelay(() -> {
            if (settled.compareAndSet(false, true)) {
                late.set(true);
            }
            if (late.get()) {
                routed.disconnect();
            }
        }, ConnectionRoutes.connectionMs, 100, TimeUnit.MILLISECONDS);
        boolean made = false;
        try {
            routed.connect();
            made = settled.compareAndSet(false, true);
        } catch (IOException e) {
            settled.set(true);
        } finally {
            limit.cancel(false);
        }
        try {
            if (made && !isCancelled() && routed.getResponseCode() != ConnectionRoutes.MISDIRECTED) {
                return routed;
            }
        } catch (IOException e) {
            // The request has been sent and is not repeated.
            if ((e instanceof SocketTimeoutException || isCancelled()) && isStalled(began)) {
                route.failed(url);
            }
            throw e;
        }
        routed.disconnect();
        if (isCancelled()) {
            if (isStalled(began)) {
                route.failed(url);
            }
            throw new IOException("The request was ended.");
        }
        return null;
    }

    private static boolean isStalled(long began) {
        return System.nanoTime() - began >= TimeUnit.MILLISECONDS.toNanos(ConnectionRoutes.stallMs);
    }

    private boolean isCancelled() {
        synchronized (connecting) {
            return cancelled;
        }
    }

    // «bytes 0-99/100»: the answer to the range from the first byte holds every byte of the file.
    private static boolean isWhole(HttpURLConnection current) {
        String range = current.getHeaderField("Content-Range");
        long length = current.getContentLengthLong();
        return range != null && length > 0 && range.trim().equals("bytes 0-" + (length - 1) + "/" + length);
    }

    private HttpURLConnection prepare(HttpURLConnection current, URL url, DataSpec dataSpec) throws IOException {
        register(current);
        current.setInstanceFollowRedirects(false);
        int timeout = timeout();
        current.setConnectTimeout(timeout);
        current.setReadTimeout(timeout);
        setHeaders(current, headers);
        if (radio) {
            // «Icy-MetaData: 1» from the progressive source: the station sends the title of its song between the audio blocks.
            setHeaders(current, dataSpec.httpRequestHeaders);
        }
        current.setRequestProperty("Accept-Encoding", "identity");
        String range = range(dataSpec.position, dataSpec.length);
        wholeAsked = false;
        if (range == null && !rangeRefused && url.getHost().endsWith(MEDIA_NODES)) {
            range = "bytes=0-";
            wholeAsked = true;
        }
        if (range != null) {
            current.setRequestProperty("Range", range);
        }
        return current;
    }

    // The host is always the one of the address the policy allowed.
    private static void setHeaders(HttpURLConnection current, Map<String, String> headers) {
        for (Map.Entry<String, String> header : headers.entrySet()) {
            if (!"Host".equalsIgnoreCase(header.getKey())) {
                current.setRequestProperty(header.getKey(), header.getValue());
            }
        }
    }

    private static ScheduledThreadPoolExecutor limits() {
        ScheduledThreadPoolExecutor executor = new ScheduledThreadPoolExecutor(1, task -> {
            Thread thread = new Thread(task, "route-limits");
            thread.setDaemon(true);
            return thread;
        });
        executor.setRemoveOnCancelPolicy(true);
        executor.setKeepAliveTime(30, TimeUnit.SECONDS);
        executor.allowCoreThreadTimeOut(true);
        return executor;
    }

    // attempt: the opening a radio policy already allowed for its first request, or -1 when every request is asked of the policy.
    private long openGuarded(DataSpec dataSpec, long attempt) throws HttpDataSource.HttpDataSourceException {
        this.dataSpec = dataSpec;
        bytesRead = 0;
        bytesToRead = C.LENGTH_UNSET;
        rangeRefused = false;
        transferInitializing(dataSpec);
        URL url = parse(null, dataSpec.uri.toString());
        boolean redirect = false;
        HttpURLConnection current;
        int code;
        for (int hop = 0; ; hop++) {
            String protocol = url.getProtocol();
            boolean asked = hop == 0 && attempt >= 0;
            if (!("https".equals(protocol) || radio && "http".equals(protocol)) || !asked && !policy.allows(url.toString(), redirect)) {
                throw refused(dataSpec);
            }
            try {
                current = connect(url, dataSpec);
                code = current.getResponseCode();
            } catch (IOException e) {
                throw HttpDataSource.HttpDataSourceException.createForIOException(e, dataSpec, HttpDataSource.HttpDataSourceException.TYPE_OPEN);
            }
            if (code >= 300 && code < 400 && code != HttpURLConnection.HTTP_NOT_MODIFIED) {
                String location = current.getHeaderField("Location");
                current.disconnect();
                if (location == null || hop >= MAX_REDIRECTS) {
                    throw new HttpDataSource.HttpDataSourceException("A redirect without an address, or too many.", dataSpec,
                            PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED, HttpDataSource.HttpDataSourceException.TYPE_OPEN);
                }
                url = parse(url, location);
                redirect = true;
                continue;
            }
            if (code == HttpURLConnection.HTTP_PARTIAL && (wholeAsked || rangeRefused) && !isWhole(current)) {
                // A part would pass for the whole file: the length of the answer is the length the cache keeps.
                current.disconnect();
                if (rangeRefused) {
                    throw new HttpDataSource.HttpDataSourceException("The server gives only a part of the file.", dataSpec,
                            PlaybackException.ERROR_CODE_IO_UNSPECIFIED, HttpDataSource.HttpDataSourceException.TYPE_OPEN);
                }
                rangeRefused = true;
                continue;
            }
            break;
        }

        connection = current;
        uri = Uri.parse(url.toString());
        if (code < 200 || code > 299) {
            Map<String, List<String>> headers = current.getHeaderFields();
            closeConnection();
            // An expired address answers 403: the app may resolve it once more.
            throw new HttpDataSource.InvalidResponseCodeException(code, null, null, headers, dataSpec, new byte[0]);
        }

        // A server that ignored the range sends the whole file: its start is skipped.
        long skip = code == HttpURLConnection.HTTP_OK && dataSpec.position != 0 ? dataSpec.position : 0;
        long length = current.getContentLengthLong();
        if (dataSpec.length != C.LENGTH_UNSET) {
            bytesToRead = dataSpec.length;
        } else if (length != -1) {
            bytesToRead = length - skip;
        }
        try {
            stream = current.getInputStream();
            while (skip > 0) {
                long skipped = stream.skip(skip);
                if (skipped <= 0) {
                    throw new IOException("The start of the stream could not be skipped.");
                }
                skip -= skipped;
            }
        } catch (IOException e) {
            closeConnection();
            throw HttpDataSource.HttpDataSourceException.createForIOException(e, dataSpec, HttpDataSource.HttpDataSourceException.TYPE_OPEN);
        }
        opened = true;
        transferStarted(dataSpec);
        return bytesToRead;
    }

    @Override
    public int read(byte[] buffer, int offset, int length) throws HttpDataSource.HttpDataSourceException {
        if (length == 0) {
            return 0;
        }
        if (bytesToRead != C.LENGTH_UNSET) {
            long left = bytesToRead - bytesRead;
            if (left == 0) {
                return C.RESULT_END_OF_INPUT;
            }
            length = (int) Math.min(length, left);
        }
        int read;
        try {
            read = stream.read(buffer, offset, length);
        } catch (IOException e) {
            throw HttpDataSource.HttpDataSourceException.createForIOException(e, dataSpec, HttpDataSource.HttpDataSourceException.TYPE_READ);
        }
        if (read == -1) {
            return C.RESULT_END_OF_INPUT;
        }
        bytesRead += read;
        bytesTransferred(read);
        return read;
    }

    @Override
    public Uri getUri() {
        return uri;
    }

    @Override
    public Map<String, List<String>> getResponseHeaders() {
        return connection == null ? Collections.emptyMap() : connection.getHeaderFields();
    }

    @Override
    public void close() {
        closeConnection();
        uri = null;
        if (opened) {
            opened = false;
            transferEnded();
        }
    }

    private void closeConnection() {
        synchronized (connecting) {
            opening = null;
        }
        if (stream != null) {
            try {
                stream.close();
            } catch (IOException ignored) {
                // The connection is dropped anyway.
            }
            stream = null;
        }
        if (connection != null) {
            connection.disconnect();
            connection = null;
        }
    }

    private URL parse(URL base, String address) throws HttpDataSource.HttpDataSourceException {
        try {
            return base == null ? new URL(address) : new URL(base, address);
        } catch (MalformedURLException e) {
            throw new HttpDataSource.HttpDataSourceException(e, dataSpec, PlaybackException.ERROR_CODE_IO_UNSPECIFIED,
                    HttpDataSource.HttpDataSourceException.TYPE_OPEN);
        }
    }

    private static String range(long position, long length) {
        if (position == 0 && length == C.LENGTH_UNSET) {
            return null;
        }
        return "bytes=" + position + "-" + (length == C.LENGTH_UNSET ? "" : String.valueOf(position + length - 1));
    }
}
