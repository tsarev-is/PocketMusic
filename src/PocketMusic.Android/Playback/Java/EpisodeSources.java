package com.pocketmusic.playback;

import android.net.Uri;
import androidx.annotation.Nullable;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.HttpDataSource;
import androidx.media3.datasource.TransferListener;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * The audio of a video among the podcasts. Its address answers for a few hours and in one network only, so it is asked for when the player
 * opens the stream, and once more when the media servers refuse it. Nothing is cached.
 */
public final class EpisodeSources {
    private EpisodeSources() {}

    /** Finds the address and decides which requests may leave. Called on loader threads. */
    public interface Addresses extends RadioStreamPolicy {
        /**
         * The address and the headers it needs (address, name, value, name, value...). An empty array: the network failed, asking again may
         * help. Null: there is nothing to play. {@code refused} is the address the source did not serve any more, or null.
         */
        String[] find(String refused);
    }

    public static DataSource.Factory create(Addresses addresses) {
        return () -> new Source(addresses);
    }

    private static final class Source implements DataSource {
        private final Addresses addresses;
        private final List<TransferListener> listeners = new ArrayList<>(1);
        private GuardedHttpDataSource source;
        private Uri uri;

        Source(Addresses addresses) {
            this.addresses = addresses;
        }

        @Override
        public long open(DataSpec spec) throws IOException {
            uri = spec.uri;
            String[] found = find(null);
            try {
                return open(spec, found);
            } catch (HttpDataSource.InvalidResponseCodeException refused) {
                if (refused.responseCode != 403 && refused.responseCode != 410) {
                    throw refused;
                }
                // The address has expired, or belongs to another network.
                source.close();
                return open(spec, find(found[0]));
            }
        }

        private String[] find(@Nullable String refused) throws IOException {
            String[] found = addresses.find(refused);
            if (found == null) {
                // The player does not repeat a load that ends so.
                throw new FileNotFoundException("The video has no audio to play.");
            }
            if (found.length == 0) {
                throw new IOException("The address of the audio was not found.");
            }
            return found;
        }

        private long open(DataSpec spec, String[] found) throws IOException {
            Map<String, String> headers = new HashMap<>();
            for (int i = 1; i + 1 < found.length; i += 2) {
                headers.put(found[i], found[i + 1]);
            }
            source = new GuardedHttpDataSource(addresses, headers);
            for (TransferListener listener : listeners) {
                source.addTransferListener(listener);
            }
            return source.open(spec.withUri(Uri.parse(found[0])));
        }

        @Override
        public int read(byte[] buffer, int offset, int length) throws IOException {
            return source.read(buffer, offset, length);
        }

        // The address of the audio does not leave the source.
        @Nullable
        @Override
        public Uri getUri() {
            return uri;
        }

        @Override
        public Map<String, List<String>> getResponseHeaders() {
            return source == null ? Collections.emptyMap() : source.getResponseHeaders();
        }

        @Override
        public void addTransferListener(TransferListener listener) {
            listeners.add(listener);
            if (source != null) {
                source.addTransferListener(listener);
            }
        }

        @Override
        public void close() {
            if (source != null) {
                source.close();
                source = null;
            }
            uri = null;
        }
    }
}
