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
import java.net.URL;
import java.util.Collections;
import java.util.List;
import java.util.Map;

/**
 * Reads a preview stream (an HLS playlist, its child playlists and segments, or a progressive file) over HTTPS. Redirects are followed
 * by hand: the policy is asked before the first request and before every redirected one, so no request leaves for an address the
 * outbound boundary would refuse, or for a source the owner switched off.
 */
final class GuardedHttpDataSource extends BaseDataSource {
    private static final int MAX_REDIRECTS = 5;
    private static final int TIMEOUT_MS = 8000;

    private final StreamPolicy policy;
    private final Map<String, String> headers;
    private DataSpec dataSpec;
    private HttpURLConnection connection;
    private InputStream stream;
    private Uri uri;
    private long bytesToRead;
    private long bytesRead;
    private boolean opened;

    GuardedHttpDataSource(StreamPolicy policy, Map<String, String> headers) {
        super(/* isNetwork= */ true);
        this.policy = policy;
        this.headers = headers;
    }

    @Override
    public long open(DataSpec dataSpec) throws HttpDataSource.HttpDataSourceException {
        this.dataSpec = dataSpec;
        bytesRead = 0;
        bytesToRead = C.LENGTH_UNSET;
        transferInitializing(dataSpec);
        URL url = parse(null, dataSpec.uri.toString());
        boolean redirect = false;
        HttpURLConnection current;
        int code;
        for (int hop = 0; ; hop++) {
            if (!"https".equals(url.getProtocol()) || !policy.allows(url.toString(), redirect)) {
                throw new HttpDataSource.HttpDataSourceException("The address of the stream is not allowed.", dataSpec,
                        PlaybackException.ERROR_CODE_IO_UNSPECIFIED, HttpDataSource.HttpDataSourceException.TYPE_OPEN);
            }
            try {
                current = (HttpURLConnection) url.openConnection();
                current.setInstanceFollowRedirects(false);
                current.setConnectTimeout(TIMEOUT_MS);
                current.setReadTimeout(TIMEOUT_MS);
                for (Map.Entry<String, String> header : headers.entrySet()) {
                    current.setRequestProperty(header.getKey(), header.getValue());
                }
                current.setRequestProperty("Accept-Encoding", "identity");
                String range = range(dataSpec.position, dataSpec.length);
                if (range != null) {
                    current.setRequestProperty("Range", range);
                }
                current.connect();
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
