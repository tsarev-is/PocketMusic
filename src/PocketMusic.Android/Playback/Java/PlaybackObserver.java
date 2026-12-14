package com.pocketmusic.playback;

import androidx.media3.common.MediaItem;
import androidx.media3.common.Metadata;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.common.Timeline;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.analytics.AnalyticsListener;
import androidx.media3.extractor.metadata.icy.IcyInfo;

public final class PlaybackObserver implements Player.Listener, AnalyticsListener {
    // The extra of a radio item: the number of the stream the coordinator gave it.
    public static final String RADIO_GENERATION = "pocketmusic.radio_generation";

    public interface Host {
        void mediaTransition(long repeatedEntryId, int reason);
        void positionDiscontinuity(long fromEntryId, long fromPositionMs, long toEntryId, long toPositionMs, int reason);
        void playWhenReadyChanged(boolean playWhenReady, int reason);
        void playerEnded();
        void pausedAtEnd();
        // Plain flags: an object per event would leave the .NET side a wrapper to collect together with the Java heap.
        void playerEvents(boolean stateChanged, boolean interrupted, boolean volumeOnly, boolean playingChanged);
        void playerFailed(PlaybackException error);
        void audioStarted(long startTimeMs);
        void radioTitle(byte[] block, long generation);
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
        if (item != null && item.mediaId.startsWith("podcast:")) return;
        long repeatedEntryId = 0;
        if (reason == Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT) {
            repeatedEntryId = entryIdOf(item);
        }
        host.mediaTransition(repeatedEntryId, reason);
    }

    @Override
    public void onPositionDiscontinuity(Player.PositionInfo oldPosition, Player.PositionInfo newPosition, int reason) {
        if (newPosition.mediaItem != null && newPosition.mediaItem.mediaId.startsWith("podcast:")) return;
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
        boolean stateChanged = events.contains(Player.EVENT_PLAYBACK_STATE_CHANGED);
        host.playerEvents(
                stateChanged,
                stateChanged || events.containsAny(Player.EVENT_PLAY_WHEN_READY_CHANGED, Player.EVENT_PLAYBACK_SUPPRESSION_REASON_CHANGED),
                events.size() == 1 && events.contains(Player.EVENT_VOLUME_CHANGED),
                events.contains(Player.EVENT_IS_PLAYING_CHANGED));
    }

    // The metadata block of a radio stream («StreamTitle='...';»): the bytes as sent, the app decodes them.
    // The item of the event names the stream that sent it, so a block that arrives after the stream was reopened is told apart.
    @Override
    public void onMetadata(EventTime eventTime, Metadata metadata) {
        long generation = -1;
        if (!eventTime.timeline.isEmpty() && eventTime.windowIndex < eventTime.timeline.getWindowCount()) {
            MediaItem item = eventTime.timeline.getWindow(eventTime.windowIndex, new Timeline.Window()).mediaItem;
            if (item.mediaMetadata.extras != null) {
                generation = item.mediaMetadata.extras.getLong(RADIO_GENERATION, -1L);
            }
        }
        for (int i = 0; i < metadata.length(); i++) {
            Metadata.Entry entry = metadata.get(i);
            if (entry instanceof IcyInfo) {
                host.radioTitle(((IcyInfo) entry).rawMetadata, generation);
            }
        }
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
