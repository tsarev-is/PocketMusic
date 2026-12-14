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
    private boolean queueActive = true;
    private boolean shuffle;
    private int repeat;
    private boolean stationSkips;

    public QueueForwardingPlayer(Player player, QueueCommands commands) {
        super(player);
        this.commands = commands;
    }

    // A station is a single live item, for which Media3 offers no next or previous: with favourites to step to, the buttons are given
    // back so the notification, the lock screen and the car can switch stations.
    public void updateModes(boolean queueActive, boolean shuffle, int repeat, boolean skips) {
        if (this.queueActive != queueActive || this.shuffle != shuffle || this.repeat != repeat || stationSkips != skips) {
            this.queueActive = queueActive;
            this.shuffle = shuffle;
            this.repeat = repeat;
            stationSkips = skips;
            invalidateState();
        }
    }

    @Override
    protected State getState() {
        State state = super.getState();
        if (queueActive) {
            return state.buildUpon().setShuffleModeEnabled(shuffle).setRepeatMode(repeat).build();
        }
        Player.Commands.Builder available = state.availableCommands.buildUpon()
                .remove(Player.COMMAND_SET_REPEAT_MODE).remove(Player.COMMAND_SET_SHUFFLE_MODE);
        if (stationSkips) {
            available.addAll(Player.COMMAND_SEEK_TO_NEXT, Player.COMMAND_SEEK_TO_PREVIOUS,
                    Player.COMMAND_SEEK_TO_NEXT_MEDIA_ITEM, Player.COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM);
        }
        return state.buildUpon().setAvailableCommands(available.build()).setShuffleModeEnabled(false)
                .setRepeatMode(Player.REPEAT_MODE_OFF).build();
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
