package com.pocketmusic.playback;

import androidx.media3.datasource.DataSource;
import java.util.HashMap;
import java.util.Map;

/** The sources of preview streams: plain HTTPS, never cached, each request and each redirect asked of the policy first. */
public final class PreviewSources {
    private PreviewSources() {}

    public static DataSource.Factory create(StreamPolicy policy, Map<String, String> headers) {
        Map<String, String> copy = new HashMap<>(headers);
        return () -> new GuardedHttpDataSource(policy, copy);
    }
}
