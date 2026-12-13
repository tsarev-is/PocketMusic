package com.pocketmusic.playback;

import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.TransferListener;
import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.atomic.AtomicBoolean;

/** The sources of preview streams: plain HTTPS, never cached, each request and each redirect asked of the policy first. */
public final class PreviewSources {
    private PreviewSources() {}

    public static DataSource.Factory create(StreamPolicy policy, Map<String, String> headers) {
        return create(policy, headers, null);
    }

    // received runs once, when the first bytes of the preview came: the start of the preview is measured up to them.
    public static DataSource.Factory create(StreamPolicy policy, Map<String, String> headers, Runnable received) {
        Map<String, String> copy = new HashMap<>(headers);
        AtomicBoolean first = new AtomicBoolean();
        return () -> {
            GuardedHttpDataSource source = new GuardedHttpDataSource(policy, copy);
            if (received != null) {
                source.addTransferListener(new TransferListener() {
                    @Override public void onTransferInitializing(DataSource s, DataSpec spec, boolean network) {}
                    @Override public void onTransferStart(DataSource s, DataSpec spec, boolean network) {}
                    @Override public void onBytesTransferred(DataSource s, DataSpec spec, boolean network, int bytes) {
                        if (bytes > 0 && first.compareAndSet(false, true)) received.run();
                    }
                    @Override public void onTransferEnd(DataSource s, DataSpec spec, boolean network) {}
                });
            }
            return source;
        };
    }
}
