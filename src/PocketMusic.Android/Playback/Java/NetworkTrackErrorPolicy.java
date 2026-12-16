package com.pocketmusic.playback;

import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.HttpDataSource;
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy;

/**
 * A broken stream of a network track has the patience of its {@link StreamStall} to go on (thirty seconds before its first bytes, ten after),
 * counted from the moment nothing came and not from the failure of a request; then the player gives up and the queue plays the next track. A
 * track whose address the source does not give is given up at once.
 */
final class NetworkTrackErrorPolicy extends DefaultLoadErrorHandlingPolicy {
    private static final long RETRY_MS = 500;

    static final class Unavailable extends HttpDataSource.HttpDataSourceException {
        Unavailable(DataSpec spec) {
            super("The stream of the track could not be found.", spec, PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED, TYPE_OPEN);
        }
    }

    private final StreamStall stall;

    NetworkTrackErrorPolicy(StreamStall stall) {
        this.stall = stall;
    }

    @Override
    public long getRetryDelayMsFor(LoadErrorInfo info) {
        boolean over = info.exception instanceof Unavailable || stall.stalled(0) <= RETRY_MS;
        return over || super.getRetryDelayMsFor(info) == C.TIME_UNSET ? C.TIME_UNSET : RETRY_MS;
    }

    // The time decides, not the number of attempts.
    @Override
    public int getMinimumLoadableRetryCount(int dataType) {
        return Integer.MAX_VALUE;
    }
}
