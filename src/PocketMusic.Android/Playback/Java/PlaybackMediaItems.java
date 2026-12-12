package com.pocketmusic.playback;

import android.os.Bundle;
import androidx.media3.common.MediaItem;
import androidx.media3.common.Player;
import androidx.media3.session.LibraryResult;
import androidx.media3.session.MediaLibraryService.LibraryParams;
import androidx.media3.session.MediaSession.MediaItemsWithStartPosition;
import com.google.common.collect.ImmutableList;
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

    public static LibraryResult<ImmutableList<MediaItem>> list(MediaItem[] items, LibraryParams params) {
        return LibraryResult.ofItemList(Arrays.asList(items), params);
    }

    /** The extras of the root tell the browser how to show the lists that say nothing themselves. */
    public static LibraryResult<MediaItem> root(MediaItem root, Bundle extras) {
        return LibraryResult.ofItem(root, new LibraryParams.Builder().setExtras(extras).build());
    }
}
