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
        ListenableFuture<LibraryResult<MediaItem>> root(MediaSession session, MediaSession.ControllerInfo browser, LibraryParams params);
        ListenableFuture<LibraryResult<MediaItem>> item(MediaSession session, MediaSession.ControllerInfo browser, String mediaId);
        ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> children(MediaSession session, MediaSession.ControllerInfo browser,
                String parentId, int page, int pageSize, LibraryParams params);
        ListenableFuture<LibraryResult<Void>> search(MediaLibrarySession session, MediaSession.ControllerInfo browser, String query,
                LibraryParams params);
        ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> found(MediaSession session, MediaSession.ControllerInfo browser,
                String query, int page, int pageSize, LibraryParams params);
        ListenableFuture<SessionResult> command(MediaSession session, MediaSession.ControllerInfo controller,
                SessionCommand command, Bundle args);
        ListenableFuture<MediaSession.MediaItemsWithStartPosition> resume(boolean forPlayback);
        ListenableFuture<List<MediaItem>> add(MediaSession session, MediaSession.ControllerInfo controller, String[] mediaIds,
                String[] searchQueries);
        ListenableFuture<MediaSession.MediaItemsWithStartPosition> set(MediaSession session,
                MediaSession.ControllerInfo controller, List<MediaItem> items, String mediaId, String searchQuery, int startIndex,
                long startPositionMs);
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
        return host.root(session, browser, params);
    }

    @Override
    public ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> onGetChildren(MediaLibrarySession session,
            MediaSession.ControllerInfo browser, String parentId, int page, int pageSize, LibraryParams params) {
        return host.children(session, browser, parentId, page, pageSize, params);
    }

    @Override
    public ListenableFuture<LibraryResult<MediaItem>> onGetItem(MediaLibrarySession session, MediaSession.ControllerInfo browser,
            String mediaId) {
        return host.item(session, browser, mediaId);
    }

    @Override
    public ListenableFuture<LibraryResult<Void>> onSearch(MediaLibrarySession session, MediaSession.ControllerInfo browser,
            String query, LibraryParams params) {
        return host.search(session, browser, query, params);
    }

    @Override
    public ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> onGetSearchResult(MediaLibrarySession session,
            MediaSession.ControllerInfo browser, String query, int page, int pageSize, LibraryParams params) {
        return host.found(session, browser, query, page, pageSize, params);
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
        String[] ids = new String[items.size()];
        String[] queries = new String[items.size()];
        for (int i = 0; i < ids.length; i++) {
            ids[i] = items.get(i).mediaId;
            queries[i] = items.get(i).requestMetadata.searchQuery;
        }
        return host.add(session, controller, ids, queries);
    }

    @Override
    public ListenableFuture<MediaSession.MediaItemsWithStartPosition> onSetMediaItems(MediaSession session,
            MediaSession.ControllerInfo controller, List<MediaItem> items, int index, long positionMs) {
        // A touch in the tree and a voice query arrive as one item that has only an ID or a query.
        MediaItem first = items.isEmpty() ? null : items.get(0);
        return host.set(session, controller, items, first == null ? null : first.mediaId,
                first == null ? null : first.requestMetadata.searchQuery, index, positionMs);
    }
}
