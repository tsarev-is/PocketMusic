package com.pocketmusic.playback;

import androidx.media3.datasource.DataSource;
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy;
import java.util.Collections;

/** The source of radio streams: HTTP or HTTPS, never cached, each request and each redirect asked of the policy first. */
public final class RadioSources {
    private RadioSources() {}

    public static DataSource.Factory create(RadioStreamPolicy policy) {
        return () -> new GuardedHttpDataSource(policy, Collections.emptyMap(), true);
    }

    // No retries inside the player: a failed load reaches the app, which reconnects through the guard.
    public static LoadErrorHandlingPolicy errors() {
        return new RadioLoadErrorPolicy();
    }
}
