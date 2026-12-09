package com.pocketmusic.playback;

import androidx.media3.common.MediaItem;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.analytics.AnalyticsListener;

public final class PlaybackObserver implements Player.Listener, AnalyticsListener {
    public interface Host {
        void mediaTransition(long repeatedEntryId, int reason);
        void positionDiscontinuity(long fromEntryId, long fromPositionMs, long toEntryId, long toPositionMs, int reason);
        void playWhenReadyChanged(boolean playWhenReady, int reason);
        void playerEnded();
        void pausedAtEnd();
        void playerEvents(Player.Events events);
        void playerFailed(PlaybackException error);
        void audioStarted(long startTimeMs);
    }

    private final ExoPlayer player;
    private final Host host;

    public PlaybackObserver(ExoPlayer player, Host host) {
        this.player = player;
        this.host = host;
        player.addListener(this);
        player.addAnalyticsListener(this);
    }

    public void detach() {
        player.removeListener(this);
        player.removeAnalyticsListener(this);
    }

    @Override
    public void onMediaItemTransition(MediaItem item, int reason) {
        long repeatedEntryId = 0;
        if (reason == Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT) {
            repeatedEntryId = entryIdOf(item);
        }
        host.mediaTransition(repeatedEntryId, reason);
    }

    @Override
    public void onPositionDiscontinuity(Player.PositionInfo oldPosition, Player.PositionInfo newPosition, int reason) {
        host.positionDiscontinuity(
                entryIdOf(oldPosition.mediaItem),
                oldPosition.positionMs,
                entryIdOf(newPosition.mediaItem),
                newPosition.positionMs,
                reason);
    }

    @Override
    public void onPlaybackStateChanged(int state) {
        if (state == Player.STATE_ENDED) {
            host.playerEnded();
        }
    }

    @Override
    public void onPlayWhenReadyChanged(boolean playWhenReady, int reason) {
        host.playWhenReadyChanged(playWhenReady, reason);
        if (!playWhenReady && reason == Player.PLAY_WHEN_READY_CHANGE_REASON_END_OF_MEDIA_ITEM) {
            host.pausedAtEnd();
        }
    }

    @Override
    public void onEvents(Player player, Player.Events events) {
        host.playerEvents(events);
    }

    @Override
    public void onPlayerError(PlaybackException error) {
        host.playerFailed(error);
    }

    @Override
    public void onAudioPositionAdvancing(EventTime eventTime, long playoutStartSystemTimeMs) {
        host.audioStarted(playoutStartSystemTimeMs);
    }

    private static long entryIdOf(MediaItem item) {
        if (item == null || item.mediaMetadata == null || item.mediaMetadata.extras == null) {
            return 0;
        }
        return item.mediaMetadata.extras.getLong(ReplayGainAudioProcessor.ENTRY, 0L);
    }
}
