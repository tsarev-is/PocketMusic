package com.pocketmusic.playback;

import android.os.Bundle;
import androidx.media3.common.MediaItem;
import androidx.media3.session.LibraryResult;
import androidx.media3.session.MediaLibraryService.LibraryParams;
import androidx.media3.session.MediaLibraryService.MediaLibrarySession;
import androidx.media3.session.MediaSession;
import androidx.media3.session.SessionCommand;
import androidx.media3.session.SessionResult;
import com.google.common.collect.ImmutableList;
import com.google.common.util.concurrent.ListenableFuture;
import java.util.List;

// Keep Media3's unhandled default interface methods on the Java side.
public final class LibrarySessionCallbacks implements MediaLibrarySession.Callback {
    public interface Host {
        MediaSession.ConnectionResult connect(MediaSession session, MediaSession.ControllerInfo controller);
        ListenableFuture<LibraryResult<MediaItem>> root(LibraryParams params);
        ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> children(LibraryParams params);
        ListenableFuture<SessionResult> command(MediaSession session, MediaSession.ControllerInfo controller,
                SessionCommand command, Bundle args);
        ListenableFuture<MediaSession.MediaItemsWithStartPosition> resume(boolean forPlayback);
        ListenableFuture<List<MediaItem>> add(MediaSession session, MediaSession.ControllerInfo controller, List<MediaItem> items);
        ListenableFuture<MediaSession.MediaItemsWithStartPosition> set(MediaSession session,
                MediaSession.ControllerInfo controller, List<MediaItem> items, int startIndex, long startPositionMs);
    }

    private final Host host;

    public LibrarySessionCallbacks(Host host) {
        this.host = host;
    }

    @Override
    public MediaSession.ConnectionResult onConnect(MediaSession session, MediaSession.ControllerInfo controller) {
        return host.connect(session, controller);
    }

    @Override
    public ListenableFuture<LibraryResult<MediaItem>> onGetLibraryRoot(MediaLibrarySession session,
            MediaSession.ControllerInfo browser, LibraryParams params) {
        return host.root(params);
    }

    @Override
    public ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> onGetChildren(MediaLibrarySession session,
            MediaSession.ControllerInfo browser, String parentId, int page, int pageSize, LibraryParams params) {
        return host.children(params);
    }

    @Override
    public ListenableFuture<SessionResult> onCustomCommand(MediaSession session, MediaSession.ControllerInfo controller,
            SessionCommand command, Bundle args) {
        return host.command(session, controller, command, args);
    }

    @Override
    public ListenableFuture<MediaSession.MediaItemsWithStartPosition> onPlaybackResumption(MediaSession session,
            MediaSession.ControllerInfo controller, boolean isForPlayback) {
        return host.resume(isForPlayback);
    }

    @Override
    public ListenableFuture<List<MediaItem>> onAddMediaItems(MediaSession session, MediaSession.ControllerInfo controller,
            List<MediaItem> items) {
        return host.add(session, controller, items);
    }

    @Override
    public ListenableFuture<MediaSession.MediaItemsWithStartPosition> onSetMediaItems(MediaSession session,
            MediaSession.ControllerInfo controller, List<MediaItem> items, int index, long positionMs) {
        return host.set(session, controller, items, index, positionMs);
    }
}
