package com.pocketmusic.playback;

import androidx.media3.common.C;
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy;

/**
 * Lets no failed load of a radio stream be retried inside the player: the error reaches the app at once, and the app reconnects after 2,
 * 5 and 10 seconds, each time through the checks of the station and the consent.
 */
final class RadioLoadErrorPolicy extends DefaultLoadErrorHandlingPolicy {
    @Override
    public long getRetryDelayMsFor(LoadErrorInfo loadErrorInfo) {
        return C.TIME_UNSET;
    }

    @Override
    public int getMinimumLoadableRetryCount(int dataType) {
        return 0;
    }
}
