package com.pocketmusic.playback;

import android.content.Context;
import android.net.Uri;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.DefaultDataSource;
import androidx.media3.datasource.TransferListener;
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory;
import androidx.media3.exoplayer.source.MediaSource;
import java.io.IOException;
import java.util.List;
import java.util.Map;

/** Retries an inaccessible collection URI by its provider-issued ID on the Media3 loader thread. */
public final class PlaybackSources {
    private PlaybackSources() {}

    public interface Resolver {
        Uri resolve(Uri direct);
    }

    public interface PreviewFactory {
        PreviewReader createFor(Uri uri);
    }

    public interface NetworkProvider {
        NetworkSources network();
    }

    public interface PreviewReader {
        long open(String uri, long position, long length) throws IOException;
        int read(byte[] buffer, int offset, int length) throws IOException;
        void close();
    }

    public static final class PreviewHttpException extends IOException {
        public final int status;

        public PreviewHttpException(int status) {
            super("Bandcamp preview HTTP " + status);
            this.status = status;
        }
    }

    /** The sources of the player: files and episodes, and the tracks outside the collection, which play by their streams. */
    public static MediaSource.Factory create(Context context, Resolver resolver, PreviewFactory previews, NetworkProvider network) {
        return new NetworkSources.Split(network, files(context, resolver, previews));
    }

    private static MediaSource.Factory files(Context context, Resolver resolver, PreviewFactory previews) {
        DefaultDataSource.Factory upstream = new DefaultDataSource.Factory(context);
        return new DefaultMediaSourceFactory(() -> new DataSource() {
            private final DataSource source = upstream.createDataSource();
            private PreviewReader preview;
            private Uri previewUri;

            @Override
            public long open(DataSpec spec) throws IOException {
                preview = previews.createFor(spec.uri);
                if (preview != null) {
                    previewUri = spec.uri;
                    long size = preview.open(spec.uri.toString(), spec.position, spec.length);
                    if (size < -1) {
                        close();
                        throw new PreviewHttpException((int)-size);
                    }
                    return size;
                }
                try {
                    return source.open(spec);
                } catch (IOException failure) {
                    source.close();
                    Uri fallback = resolver.resolve(spec.uri);
                    if (fallback == null || fallback.equals(spec.uri)) throw failure;
                    return source.open(spec.withUri(fallback));
                }
            }

            @Override public int read(byte[] buffer, int offset, int length) throws IOException {
                if (length == 0) return 0;
                return preview != null ? preview.read(buffer, offset, length) : source.read(buffer, offset, length);
            }
            @Override public void close() throws IOException {
                if (preview != null) {
                    preview.close();
                    preview = null;
                    previewUri = null;
                } else {
                    source.close();
                }
            }
            @Override public Uri getUri() { return preview != null ? previewUri : source.getUri(); }
            @Override public Map<String, List<String>> getResponseHeaders() { return preview != null ? java.util.Collections.emptyMap() : source.getResponseHeaders(); }
            @Override public void addTransferListener(TransferListener listener) { source.addTransferListener(listener); }
        });
    }
}
