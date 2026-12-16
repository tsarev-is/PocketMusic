package com.pocketmusic.playback;

import android.content.Context;
import android.net.Uri;
import android.os.SystemClock;
import androidx.annotation.Nullable;
import androidx.media3.common.C;
import androidx.media3.common.MediaItem;
import androidx.media3.common.PlaybackException;
import androidx.media3.database.StandaloneDatabaseProvider;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.HttpDataSource;
import androidx.media3.datasource.TransferListener;
import androidx.media3.datasource.cache.Cache;
import androidx.media3.datasource.cache.CacheDataSource;
import androidx.media3.datasource.cache.CacheEvictor;
import androidx.media3.datasource.cache.CacheSpan;
import androidx.media3.datasource.cache.CacheWriter;
import androidx.media3.datasource.cache.ContentMetadata;
import androidx.media3.datasource.cache.SimpleCache;
import androidx.media3.exoplayer.source.MediaSource;
import androidx.media3.exoplayer.source.ProgressiveMediaSource;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Streams of tracks outside the collection: {@code pmnet://track/<ID>}. What was received is kept by the ID of the track, never by the address,
 * which is asked for only when bytes are missing and is written nowhere.
 */
public final class NetworkSources {
    public static final String SCHEME = "pmnet";

    /** Finds addresses and decides which requests may leave. Called on loader threads. */
    public interface Streams extends StreamPolicy {
        /**
         * The address of a track and the headers it needs (address, name, value, name, value...), or null when there is none. Waits for
         * {@code patienceMs} at most. {@code refused} is the address the source did not serve any more, or null.
         */
        String[] find(String id, String refused, long patienceMs);

        /** Whether streams are allowed now. */
        boolean allowed();

        /** The patience with one stream. */
        StreamStall stall();

        /** The first bytes of a track came from the source: the measured start of the track reaches this stage. */
        void received(String id);
    }

    /** Decides which tracks leave when there is no room. Called under the lock of the cache. */
    public interface Room {
        void added(String id, long bytes, long usedAt);
        void removed(String id, long bytes);
        String[] makeRoom(long bytes);
    }

    private final SimpleCache cache;
    private final Streams streams;
    private final Object transfers = new Object();
    private final Map<String, Receiving> fills = new HashMap<>();
    private final Set<String> discarded = new HashSet<>();
    private final Set<Upstream> open = new HashSet<>();

    public NetworkSources(Context context, String directory, Room room, Streams streams) {
        this.streams = streams;
        cache = new SimpleCache(new File(directory), new Evictor(room), new StandaloneDatabaseProvider(context));
    }

    public long cached(String id) {
        return Math.max(0, cache.getCachedLength(id, 0, C.LENGTH_UNSET));
    }

    /** The whole length of a stream, or -1 before the source has told it. */
    public long length(String id) {
        return ContentMetadata.getContentLength(cache.getContentMetadata(id));
    }

    /** The tracks whose whole streams are here. */
    public String[] whole() {
        List<String> found = new ArrayList<>();
        for (String id : cache.getKeys()) {
            if (length(id) > 0 && missing(id) == 0) {
                found.add(id);
            }
        }
        return found.toArray(new String[0]);
    }

    /** How many bytes of a stream of a known length are not here. */
    public long missing(String id) {
        long length = length(id);
        return length < 0 ? -1 : Math.max(0, length - cache.getCachedBytes(id, 0, length));
    }

    public void remove(String id) {
        synchronized (transfers) {
            // What is being received would be written after the removal: it goes when the writing has ended.
            Receiving fill = fills.get(id);
            if (fill != null) {
                // Any thread may remove: closing a connection may not run on the main one.
                discarded.add(id);
                fill.stopWriting();
            }
        }
        cache.removeResource(id);
    }

    /** Ends everything that is being received: streams are not allowed any more. The player goes on with what it has. */
    public void stop() {
        List<Receiving> filling;
        List<Upstream> running;
        synchronized (transfers) {
            filling = new ArrayList<>(fills.values());
            running = new ArrayList<>(open);
        }
        for (Receiving fill : filling) {
            fill.cancel();
        }
        for (Upstream upstream : running) {
            upstream.cancel();
        }
    }

    public long size() {
        return cache.getCacheSpace();
    }

    /** Writes a whole stream into a file; asks the network for nothing. */
    public void copy(String id, String path) throws IOException {
        DataSource source = new CacheDataSource.Factory().setCache(cache).setCacheKeyFactory(NetworkSources::key).setCacheWriteDataSinkFactory(null).createDataSource();
        try (OutputStream file = new FileOutputStream(path)) {
            source.open(new DataSpec(uri(id)));
            byte[] buffer = new byte[64 * 1024];
            for (int read; (read = source.read(buffer, 0, buffer.length)) != C.RESULT_END_OF_INPUT; ) {
                file.write(buffer, 0, read);
            }
        } finally {
            source.close();
        }
    }

    /** Receives what is missing of the first bytes of a stream; waits until it is done. */
    public void fill(String id, long bytes) throws IOException {
        Receiving fill = new Receiving();
        Receiving before;
        synchronized (transfers) {
            before = fills.put(id, fill);
        }
        if (before != null) {
            before.cancel();
        }
        receive(id, bytes, streams, fill, false);
    }

    /**
     * Receives a whole stream before anybody plays it; waits until it is done or {@code fill} is ended. Leaves a stream alone that is being
     * received for the player. {@code own} decides for this stream alone: the stock asks for its address and sends every request only while
     * its own conditions hold and it has not ended. Ending {@code fill} ends this receiving and nothing else, also a search for its address, a
     * request under way and a wait for a part of the cache another reader holds. It is called on a thread of its own.
     */
    public void stock(String id, Streams own, Receiving fill) throws IOException {
        synchronized (transfers) {
            if (fills.containsKey(id)) {
                return;
            }
            fills.put(id, fill);
        }
        receive(id, C.LENGTH_UNSET, own, fill, true);
    }

    // by: whoever decides for this stream, the player's streams or those of the stock. interruptible: the thread is the stock's own one.
    private void receive(String id, long bytes, Streams by, Receiving fill, boolean interruptible) throws IOException {
        try {
            StreamStall stall = by.stall();
            CacheDataSource source = new CacheDataSource.Factory().setCache(cache).setCacheKeyFactory(NetworkSources::key)
                    .setUpstreamDataSourceFactory(() -> fill.add(new Upstream(stall, by))).createDataSourceForDownloading();
            fill.writer(new CacheWriter(source, new DataSpec(uri(id), 0, bytes), null, null));
            // Streams may have been forbidden before the writer stood in the list; a later change finds it there.
            if (by.allowed()) {
                fill.cache(interruptible);
            }
        } finally {
            boolean discard = false;
            synchronized (transfers) {
                if (fills.get(id) == fill) {
                    fills.remove(id);
                    discard = discarded.remove(id);
                }
            }
            if (discard) {
                cache.removeResource(id);
            }
        }
    }

    /** The source of a network track for the player: through the cache, with a patience of its own. */
    MediaSource source(MediaItem item) {
        // Two players may want the same track during a crossfade: the one that finds a part locked reads past the cache instead of waiting.
        StreamStall stall = streams.stall();
        CacheDataSource.Factory cached = new CacheDataSource.Factory().setCache(cache).setCacheKeyFactory(NetworkSources::key).setUpstreamDataSourceFactory(() -> upstream(stall))
                .setFlags(CacheDataSource.FLAG_IGNORE_CACHE_ON_ERROR);
        return new ProgressiveMediaSource.Factory(() -> new Begun(cached.createDataSource(), stall)).setLoadErrorHandlingPolicy(new NetworkTrackErrorPolicy(stall))
                .createMediaSource(item);
    }

    private DataSource upstream(StreamStall stall) {
        return new Upstream(stall, streams);
    }

    static boolean isNetworkTrack(@Nullable Uri uri) {
        return uri != null && SCHEME.equals(uri.getScheme());
    }

    private static Uri uri(String id) {
        return new Uri.Builder().scheme(SCHEME).authority("track").appendPath(id).build();
    }

    private static String key(DataSpec spec) {
        return id(spec.uri);
    }

    private static String id(Uri uri) {
        String id = uri.getLastPathSegment();
        return id == null ? "" : id;
    }

    /**
     * Asks for the address when it is needed and once more when the source refuses it, all within the patience of the stream. Its own address is
     * always that of the track.
     */
    private final class Upstream implements DataSource {
        private final StreamStall stall;
        private final Streams streams;
        private final List<TransferListener> listeners = new ArrayList<>(1);
        private Uri uri;
        private volatile GuardedHttpDataSource source;
        private volatile boolean cancelled;
        private volatile boolean ended;
        private boolean silent;

        Upstream(StreamStall stall, Streams streams) {
            this.stall = stall;
            this.streams = streams;
        }

        void cancel() {
            cancelled = true;
            GuardedHttpDataSource running = source;
            if (running != null) {
                running.cancel();
            }
        }

        // The receiving it belongs to has ended: it opens nothing any more.
        void end() {
            ended = true;
            cancel();
        }

        @Override
        public long open(DataSpec spec) throws IOException {
            uri = spec.uri;
            silent = true;
            stall.stalled(0);
            cancelled = false;
            synchronized (transfers) {
                open.add(this);
            }
            if (ended) {
                throw new IOException("The receiving has ended.");
            }
            String[] found = find(spec, null);
            try {
                return open(spec, found);
            } catch (HttpDataSource.InvalidResponseCodeException refused) {
                if (refused.responseCode != 403 && refused.responseCode != 410 || !stall.renew()) {
                    throw refused;
                }
                // The address has expired, or belongs to another network: another one, once until bytes come.
                source.close();
                uri = spec.uri;
                return open(spec, find(spec, found[0]));
            }
        }

        private String[] find(DataSpec spec, String refused) throws IOException {
            String[] found = streams.find(id(spec.uri), refused, stall.stalled(0));
            if (ended) {
                throw new IOException("The receiving has ended.");
            }
            if (found == null || found.length == 0) {
                if (!streams.allowed()) {
                    // The network may come back within the patience.
                    throw new IOException("Streams are not allowed now.");
                }
                throw new NetworkTrackErrorPolicy.Unavailable(spec);
            }
            return found;
        }

        private long open(DataSpec spec, String[] found) throws IOException {
            Map<String, String> headers = new HashMap<>();
            for (int i = 1; i + 1 < found.length; i += 2) {
                headers.put(found[i], found[i + 1]);
            }
            GuardedHttpDataSource opened = new GuardedHttpDataSource(streams, headers, stall);
            source = opened;
            // An end that came before the request stood here did not reach it.
            if (ended) {
                throw new IOException("The receiving has ended.");
            }
            for (TransferListener listener : listeners) {
                opened.addTransferListener(listener);
            }
            return opened.open(spec.withUri(Uri.parse(found[0])));
        }

        @Override
        public int read(byte[] buffer, int offset, int length) throws IOException {
            long asked = SystemClock.elapsedRealtime();
            int read;
            try {
                if (cancelled) {
                    throw new IOException("Streams are not allowed any more.");
                }
                read = source.read(buffer, offset, length);
            } catch (IOException broken) {
                stall.stalled(SystemClock.elapsedRealtime() - asked);
                throw broken;
            }
            if (silent && read > 0) {
                silent = false;
                stall.goesOn();
                streams.received(id(uri));
            }
            return read;
        }

        // The cache writes down an address that differs from the asked one: the address of a stream is kept nowhere.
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
            synchronized (transfers) {
                open.remove(this);
            }
            if (source != null) {
                source.close();
                source = null;
            }
            uri = null;
        }
    }

    /**
     * Tells the patience of a stream that its bytes have begun to come, also from the cache: a stream that has sounded and stops waits as one
     * that has begun, whether its first bytes were here or came from the network. The measured start hears only the network ({@link Upstream}).
     */
    private static final class Begun implements DataSource {
        private final DataSource source;
        private final StreamStall stall;
        private boolean silent;

        Begun(DataSource source, StreamStall stall) {
            this.source = source;
            this.stall = stall;
        }

        @Override
        public void addTransferListener(TransferListener listener) {
            source.addTransferListener(listener);
        }

        @Override
        public long open(DataSpec spec) throws IOException {
            silent = true;
            return source.open(spec);
        }

        @Override
        public int read(byte[] buffer, int offset, int length) throws IOException {
            int read = source.read(buffer, offset, length);
            if (silent && read > 0) {
                silent = false;
                stall.began();
            }
            return read;
        }

        @Nullable
        @Override
        public Uri getUri() {
            return source.getUri();
        }

        @Override
        public Map<String, List<String>> getResponseHeaders() {
            return source.getResponseHeaders();
        }

        @Override
        public void close() throws IOException {
            source.close();
        }
    }

    /**
     * What is being received of one track into the cache: its writer, the requests it has opened and, for the stock, the thread that waits for
     * it. Ending it ends them all and nothing else; a request opened after the end is ended at once.
     */
    public static final class Receiving {
        private final List<Upstream> upstreams = new ArrayList<>(1);
        private CacheWriter writer;
        private Thread waiting;
        private boolean ended;
        private boolean unwritten;

        public Receiving() {
        }

        /** Ends the receiving, also a search for the address, a request under way and a wait for a part of the cache; what came stays. */
        public void cancel() {
            CacheWriter running;
            List<Upstream> opened;
            synchronized (this) {
                ended = true;
                running = writer;
                opened = new ArrayList<>(upstreams);
                // A part of the cache another reader holds is waited for without an end of its own.
                if (waiting != null) {
                    waiting.interrupt();
                }
            }
            if (running != null) {
                running.cancel();
            }
            for (Upstream upstream : opened) {
                upstream.end();
            }
        }

        synchronized void writer(CacheWriter writer) {
            this.writer = writer;
            if (ended || unwritten) {
                writer.cancel();
            }
        }

        void cache(boolean interruptible) throws IOException {
            CacheWriter running;
            synchronized (this) {
                if (ended || unwritten) {
                    return;
                }
                running = writer;
                if (interruptible) {
                    waiting = Thread.currentThread();
                }
            }
            try {
                running.cache();
            } finally {
                if (interruptible) {
                    synchronized (this) {
                        waiting = null;
                    }
                    // An end that came while it waited leaves nothing behind on the thread.
                    Thread.interrupted();
                }
            }
        }

        synchronized DataSource add(Upstream upstream) {
            if (ended) {
                upstream.end();
            } else {
                upstreams.add(upstream);
            }
            return upstream;
        }

        void stopWriting() {
            CacheWriter running;
            synchronized (this) {
                unwritten = true;
                running = writer;
            }
            if (running != null) {
                running.cancel();
            }
        }
    }

    /** The order of leaving is the app's: the track that plays and the next one stay. */
    private static final class Evictor implements CacheEvictor {
        private final Room room;

        Evictor(Room room) {
            this.room = room;
        }

        // The time of the last use is written into the names of the files, so the order survives the process.
        @Override
        public boolean requiresCacheSpanTouches() {
            return true;
        }

        @Override
        public void onCacheInitialized() {
        }

        @Override
        public void onStartFile(Cache cache, String key, long position, long length) {
            free(cache, length == C.LENGTH_UNSET ? 0 : length);
        }

        @Override
        public void onSpanAdded(Cache cache, CacheSpan span) {
            room.added(span.key, span.length, span.lastTouchTimestamp);
            free(cache, 0);
        }

        @Override
        public void onSpanRemoved(Cache cache, CacheSpan span) {
            room.removed(span.key, span.length);
        }

        @Override
        public void onSpanTouched(Cache cache, CacheSpan oldSpan, CacheSpan newSpan) {
            room.added(newSpan.key, 0, newSpan.lastTouchTimestamp);
        }

        private void free(Cache cache, long bytes) {
            String[] leaving = room.makeRoom(bytes);
            if (leaving != null) {
                for (String key : leaving) {
                    cache.removeResource(key);
                }
            }
        }
    }

    /** Network tracks by their streams, everything else as before. The cache is opened only when a track needs it. */
    static final class Split implements MediaSource.Factory {
        private final PlaybackSources.NetworkProvider network;
        private final MediaSource.Factory others;

        Split(PlaybackSources.NetworkProvider network, MediaSource.Factory others) {
            this.network = network;
            this.others = others;
        }

        @Override
        public MediaSource createMediaSource(MediaItem item) {
            return item.localConfiguration != null && isNetworkTrack(item.localConfiguration.uri) ? network.network().source(item) : others.createMediaSource(item);
        }

        @Override
        public int[] getSupportedTypes() {
            return others.getSupportedTypes();
        }

        @Override
        public MediaSource.Factory setDrmSessionManagerProvider(androidx.media3.exoplayer.drm.DrmSessionManagerProvider provider) {
            others.setDrmSessionManagerProvider(provider);
            return this;
        }

        // A network track keeps its own patience.
        @Override
        public MediaSource.Factory setLoadErrorHandlingPolicy(androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy policy) {
            others.setLoadErrorHandlingPolicy(policy);
            return this;
        }
    }
}
