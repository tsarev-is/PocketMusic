package com.pocketmusic.playback;

import android.content.Context;
import android.net.Uri;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.DefaultDataSource;
import androidx.media3.datasource.TransferListener;
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory;
import java.io.IOException;
import java.util.List;
import java.util.Map;

/** Retries an inaccessible collection URI by its provider-issued ID on the Media3 loader thread. */
public final class PlaybackSources {
    private PlaybackSources() {}

    public interface Resolver {
        Uri resolve(Uri direct);
    }

    public static DefaultMediaSourceFactory create(Context context, Resolver resolver) {
        DefaultDataSource.Factory upstream = new DefaultDataSource.Factory(context);
        return new DefaultMediaSourceFactory(() -> new DataSource() {
            private final DataSource source = upstream.createDataSource();

            @Override
            public long open(DataSpec spec) throws IOException {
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
                return source.read(buffer, offset, length);
            }
            @Override public void close() throws IOException { source.close(); }
            @Override public Uri getUri() { return source.getUri(); }
            @Override public Map<String, List<String>> getResponseHeaders() { return source.getResponseHeaders(); }
            @Override public void addTransferListener(TransferListener listener) { source.addTransferListener(listener); }
        });
    }
}
