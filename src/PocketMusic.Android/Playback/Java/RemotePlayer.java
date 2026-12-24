package com.pocketmusic.playback;

import android.os.Looper;
import androidx.media3.common.C;
import androidx.media3.common.DeviceInfo;
import androidx.media3.common.MediaItem;
import androidx.media3.common.Player;
import androidx.media3.common.SimpleBasePlayer;
import com.google.common.util.concurrent.Futures;
import com.google.common.util.concurrent.ListenableFuture;
import java.util.Collections;
import java.util.List;

/**
 * The player of a paired computer as the media session sees it: the notification, the lock screen, the headset and the volume keys control
 * the computer. It makes no sound here.
 */
public final class RemotePlayer extends SimpleBasePlayer {
    /** The steps the volume keys go through. */
    public static final int MAX_VOLUME = 25;

    public interface RemoteCommands {
        void play();
        void pause();
        void next();
        void previous();
        void seek(long positionMs);
        void setShuffle(boolean enabled);
        void setRepeat(int repeat);
        void setVolume(int volume);
    }

    private final RemoteCommands commands;
    private DeviceInfo device = describe(null);
    private MediaItem item;
    private long itemId;
    private long durationMs;
    private long positionMs;
    private boolean playing;
    private boolean loading;
    private boolean canSeek;
    private boolean hasModes;
    private boolean shuffle;
    private int repeat;
    private int volume;

    public RemotePlayer(Looper looper, RemoteCommands commands) {
        super(looper);
        this.commands = commands;
    }

    private static DeviceInfo describe(String controllerId) {
        return new DeviceInfo.Builder(DeviceInfo.PLAYBACK_TYPE_REMOTE).setMinVolume(0).setMaxVolume(MAX_VOLUME)
                .setRoutingControllerId(controllerId).build();
    }

    /** The notification names the computer by the way the system has to it. */
    public void updateController(String controllerId) {
        DeviceInfo now = describe(controllerId);
        if (!device.equals(now)) {
            device = now;
            invalidateState();
        }
    }

    public void show(MediaItem item, long itemId, long durationMs) {
        this.item = item;
        this.itemId = itemId;
        this.durationMs = durationMs;
    }

    public void update(long positionMs, boolean playing, boolean loading, boolean canSeek, boolean hasModes, boolean shuffle, int repeat) {
        this.positionMs = positionMs;
        this.playing = playing;
        this.loading = loading;
        this.canSeek = canSeek;
        this.hasModes = hasModes;
        this.shuffle = shuffle;
        this.repeat = repeat;
        invalidateState();
    }

    public void updateVolume(int volume) {
        if (this.volume != volume) {
            this.volume = volume;
            invalidateState();
        }
    }

    @Override
    protected State getState() {
        Player.Commands.Builder available = new Player.Commands.Builder().addAll(
                Player.COMMAND_PLAY_PAUSE, Player.COMMAND_STOP, Player.COMMAND_GET_CURRENT_MEDIA_ITEM, Player.COMMAND_GET_TIMELINE,
                Player.COMMAND_GET_METADATA, Player.COMMAND_SEEK_TO_NEXT, Player.COMMAND_SEEK_TO_PREVIOUS,
                Player.COMMAND_SEEK_TO_NEXT_MEDIA_ITEM, Player.COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM, Player.COMMAND_GET_DEVICE_VOLUME,
                Player.COMMAND_SET_DEVICE_VOLUME_WITH_FLAGS, Player.COMMAND_ADJUST_DEVICE_VOLUME_WITH_FLAGS, Player.COMMAND_RELEASE,
                // A car starts its items through the session, which asks the player here whether it takes any.
                Player.COMMAND_SET_MEDIA_ITEM);
        if (canSeek) {
            available.add(Player.COMMAND_SEEK_IN_CURRENT_MEDIA_ITEM);
        }
        if (hasModes) {
            available.addAll(Player.COMMAND_SET_SHUFFLE_MODE, Player.COMMAND_SET_REPEAT_MODE);
        }
        State.Builder state = new State.Builder().setAvailableCommands(available.build()).setDeviceInfo(device).setDeviceVolume(volume)
                .setPlayWhenReady(playing || loading, Player.PLAY_WHEN_READY_CHANGE_REASON_REMOTE)
                .setShuffleModeEnabled(hasModes && shuffle).setRepeatMode(hasModes ? repeat : Player.REPEAT_MODE_OFF);
        if (item == null) {
            return state.setPlaybackState(Player.STATE_IDLE).build();
        }
        MediaItemData data = new MediaItemData.Builder(itemId).setMediaItem(item).setIsSeekable(canSeek)
                .setDurationUs(durationMs > 0 ? durationMs * 1000 : C.TIME_UNSET).build();
        return state.setPlaybackState(loading ? Player.STATE_BUFFERING : Player.STATE_READY)
                .setPlaylist(Collections.singletonList(data)).setCurrentMediaItemIndex(0)
                .setContentPositionMs(playing && !loading ? PositionSupplier.getExtrapolating(positionMs, 1f) : PositionSupplier.getConstant(positionMs))
                .build();
    }

    // What was asked for is shown at once; the computer tells soon how it is.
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
        commands.pause();
        return Futures.immediateVoidFuture();
    }

    // The session has put the player of the phone in the place of this one before it hands over the items of a car.
    @Override
    protected ListenableFuture<?> handleSetMediaItems(List<MediaItem> mediaItems, int startIndex, long startPositionMs) {
        return Futures.immediateVoidFuture();
    }

    @Override
    protected ListenableFuture<?> handleRelease() {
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
    protected ListenableFuture<?> handleSeek(int index, long position, int reason) {
        switch (reason) {
            case Player.COMMAND_SEEK_TO_NEXT:
            case Player.COMMAND_SEEK_TO_NEXT_MEDIA_ITEM:
                commands.next();
                break;
            case Player.COMMAND_SEEK_TO_PREVIOUS:
            case Player.COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM:
                commands.previous();
                break;
            default:
                positionMs = position == C.TIME_UNSET ? 0 : position;
                commands.seek(positionMs);
                break;
        }
        return Futures.immediateVoidFuture();
    }

    @Override
    protected ListenableFuture<?> handleSetDeviceVolume(int wanted, int flags) {
        volume = Math.max(0, Math.min(MAX_VOLUME, wanted));
        commands.setVolume(volume);
        return Futures.immediateVoidFuture();
    }

    @Override
    protected ListenableFuture<?> handleIncreaseDeviceVolume(int flags) {
        return handleSetDeviceVolume(volume + 1, flags);
    }

    @Override
    protected ListenableFuture<?> handleDecreaseDeviceVolume(int flags) {
        return handleSetDeviceVolume(volume - 1, flags);
    }
}
