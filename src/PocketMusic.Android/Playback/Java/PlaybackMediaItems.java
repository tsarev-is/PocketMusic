package com.pocketmusic.playback;

import androidx.media3.common.MediaItem;
import androidx.media3.common.Player;
import androidx.media3.session.MediaSession.MediaItemsWithStartPosition;
import java.util.Arrays;

/** Supplies Media3 with native Java lists. The managed list binding loses the items at this boundary. */
public final class PlaybackMediaItems {
    private PlaybackMediaItems() {}

    public static void replace(Player player, MediaItem[] items, int index, long positionMs) {
        player.setMediaItems(Arrays.asList(items), index, positionMs);
    }

    public static void insert(Player player, int index, MediaItem[] items) {
        player.addMediaItems(index, Arrays.asList(items));
    }

    public static MediaItemsWithStartPosition resume(MediaItem[] items, int index, long positionMs) {
        return new MediaItemsWithStartPosition(Arrays.asList(items), index, positionMs);
    }
}
