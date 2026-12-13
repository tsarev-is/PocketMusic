package com.pocketmusic.playback;

import androidx.media3.common.ForwardingSimpleBasePlayer;
import androidx.media3.common.Player;
import com.google.common.util.concurrent.Futures;
import com.google.common.util.concurrent.ListenableFuture;

public final class QueueForwardingPlayer extends ForwardingSimpleBasePlayer {
    public interface QueueCommands {
        void play();
        void pause();
        void stop();
        void next();
        void previous();
        void seek(long positionMs);
        void setShuffle(boolean enabled);
        void setRepeat(int repeat);
    }

    private final QueueCommands commands;
    private boolean shuffle;
    private int repeat;
    private boolean stationSkips;

    public QueueForwardingPlayer(Player player, QueueCommands commands) {
        super(player);
        this.commands = commands;
    }

    public void updateModes(boolean shuffle, int repeat) {
        if (this.shuffle != shuffle || this.repeat != repeat) {
            this.shuffle = shuffle;
            this.repeat = repeat;
            invalidateState();
        }
    }

    // A station is a single live item, for which Media3 offers no next or previous: with favourites to step to, the buttons are given
    // back so the notification, the lock screen and the car can switch stations.
    public void updateStationSkips(boolean skips) {
        if (stationSkips != skips) {
            stationSkips = skips;
            invalidateState();
        }
    }

    @Override
    protected State getState() {
        State state = super.getState();
        State.Builder builder = state.buildUpon().setShuffleModeEnabled(shuffle).setRepeatMode(repeat);
        if (stationSkips) {
            builder.setAvailableCommands(state.availableCommands.buildUpon()
                    .addAll(Player.COMMAND_SEEK_TO_NEXT, Player.COMMAND_SEEK_TO_PREVIOUS,
                            Player.COMMAND_SEEK_TO_NEXT_MEDIA_ITEM, Player.COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM)
                    .build());
        }
        return builder.build();
    }

    @Override
    protected ListenableFuture<?> handleSetPlayWhenReady(boolean playWhenReady) {
        if (playWhenReady) {
            commands.play();
        } else {
            commands.pause();
        }
        return Futures.immediateVoidFuture();
    }

    @Override
    protected ListenableFuture<?> handleStop() {
        commands.stop();
        return Futures.immediateVoidFuture();
    }

    @Override
    protected ListenableFuture<?> handleSetRepeatMode(int mode) {
        commands.setRepeat(mode);
        return Futures.immediateVoidFuture();
    }

    @Override
    protected ListenableFuture<?> handleSetShuffleModeEnabled(boolean enabled) {
        commands.setShuffle(enabled);
        return Futures.immediateVoidFuture();
    }

    @Override
    protected ListenableFuture<?> handleSeek(int index, long positionMs, int reason) {
        switch (reason) {
            case Player.COMMAND_SEEK_TO_NEXT:
            case Player.COMMAND_SEEK_TO_NEXT_MEDIA_ITEM:
                commands.next();
                break;
            case Player.COMMAND_SEEK_TO_PREVIOUS:
            case Player.COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM:
                commands.previous();
                break;
            case Player.COMMAND_SEEK_IN_CURRENT_MEDIA_ITEM:
                commands.seek(positionMs);
                break;
            default:
                return super.handleSeek(index, positionMs, reason);
        }
        return Futures.immediateVoidFuture();
    }
}
