package com.pocketmusic.playback;

import androidx.media3.common.MediaItem;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.analytics.AnalyticsListener;

public final class PlaybackObserver implements Player.Listener, AnalyticsListener {
    public interface Host {
        void mediaTransition(long repeatedEntryId);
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
        if (reason == Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT && item != null && item.mediaMetadata.extras != null) {
            repeatedEntryId = item.mediaMetadata.extras.getLong(ReplayGainAudioProcessor.ENTRY);
        }
        host.mediaTransition(repeatedEntryId);
    }

    @Override
    public void onPlaybackStateChanged(int state) {
        if (state == Player.STATE_ENDED) {
            host.playerEnded();
        }
    }

    @Override
    public void onPlayWhenReadyChanged(boolean playWhenReady, int reason) {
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
}
