package com.pocketmusic.playback;

import android.content.ComponentName;
import android.content.Context;
import android.os.Bundle;
import android.util.Log;
import androidx.media3.common.MediaItem;
import androidx.media3.common.Player;
import androidx.media3.session.LibraryResult;
import androidx.media3.session.MediaBrowser;
import androidx.media3.session.MediaLibraryService;
import androidx.media3.session.SessionError;
import androidx.media3.session.SessionToken;
import com.google.common.collect.ImmutableList;
import com.google.common.util.concurrent.Futures;
import com.google.common.util.concurrent.ListenableFuture;
import com.google.common.util.concurrent.MoreExecutors;
import java.util.concurrent.Executor;

/** Debug only: browses the tree as Android Auto does and writes it to logcat under PM_CAR. */
public final class CarProbe {
    private static final String TAG = "PM_CAR";
    private static final int DEPTH = 3;
    private static final int SHOWN = 20;

    private static final long SEARCH_TIMEOUT_MS = 10_000;

    private final Executor executor;
    private final android.os.Handler handler = new android.os.Handler(android.os.Looper.getMainLooper());
    private MediaBrowser browser;
    private String waitingFor;

    private CarProbe(Executor executor) {
        this.executor = executor;
    }

    public static void run(Context context, String service, Bundle hints, String query) {
        Executor executor = context.getMainExecutor();
        SessionToken token = new SessionToken(context, new ComponentName(context.getPackageName(), service));
        CarProbe probe = new CarProbe(executor);
        ListenableFuture<MediaBrowser> connecting = new MediaBrowser.Builder(context, token).setConnectionHints(hints)
                .setListener(probe.new Answers()).buildAsync();
        connecting.addListener(() -> {
            try {
                probe.browser = Futures.getDone(connecting);
                probe.walk(query);
            } catch (java.util.concurrent.ExecutionException | RuntimeException failure) {
                Log.e(TAG, "failed", failure);
                MediaBrowser.releaseFuture(connecting);
            }
        }, executor);
    }

    private void walk(String query) {
        Log.i(TAG, "connected next=" + browser.isCommandAvailable(Player.COMMAND_SEEK_TO_NEXT)
                + " pause=" + browser.isCommandAvailable(Player.COMMAND_PLAY_PAUSE)
                + " setItem=" + browser.isCommandAvailable(Player.COMMAND_SET_MEDIA_ITEM));
        ListenableFuture<LibraryResult<MediaItem>> root = browser.getLibraryRoot(null);
        root.addListener(() -> guarded(() -> {
            LibraryResult<MediaItem> result = Futures.getUnchecked(root);
            Log.i(TAG, "root code=" + result.resultCode);
            ListenableFuture<?> tree = result.value == null ? Futures.immediateVoidFuture() : children(result.value.mediaId, 1);
            tree.addListener(() -> guarded(() -> {
                Futures.getUnchecked(tree);
                search(query);
            }), executor);
        }), executor);
    }

    // One list after another, so that the lines of a list stay together.
    private ListenableFuture<?> children(String parent, int depth) {
        long start = android.os.SystemClock.elapsedRealtime();
        ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> list = browser.getChildren(parent, 0, Integer.MAX_VALUE, null);
        return Futures.transformAsync(list, result -> {
            print(parent, result, android.os.SystemClock.elapsedRealtime() - start);
            ListenableFuture<?> chain = Futures.immediateVoidFuture();
            if (result.value != null && depth < DEPTH) {
                for (MediaItem item : result.value.subList(0, Math.min(SHOWN, result.value.size()))) {
                    if (Boolean.TRUE.equals(item.mediaMetadata.isBrowsable)) {
                        chain = Futures.transformAsync(chain, done -> same(children(item.mediaId, depth + 1)), executor);
                    }
                }
            }
            return same(chain);
        }, executor);
    }

    private static ListenableFuture<Object> same(ListenableFuture<?> future) {
        return Futures.transform(future, value -> "", MoreExecutors.directExecutor());
    }

    // As a car does: the search is asked for, the session tells that the results are there, and only then they are read.
    private void search(String query) {
        if (query == null || query.isEmpty()) {
            finish();
            return;
        }
        waitingFor = query;
        handler.postDelayed(() -> {
            if (waitingFor != null) {
                Log.e(TAG, "search " + query + " was never answered");
                finish();
            }
        }, SEARCH_TIMEOUT_MS);
        ListenableFuture<LibraryResult<Void>> asked = browser.search(query, null);
        asked.addListener(() -> guarded(() -> {
            int code = Futures.getUnchecked(asked).resultCode;
            Log.i(TAG, "search " + query + " code=" + code);
            if (code != LibraryResult.RESULT_SUCCESS) {
                finish();
            }
        }), executor);
    }

    private void read(String query, int count) {
        ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> found = browser.getSearchResult(query, 0, SHOWN, null);
        found.addListener(() -> guarded(() -> {
            Log.i(TAG, "search " + query + " announced=" + count);
            print("search " + query, Futures.getUnchecked(found), 0);
            // The error of an empty search comes right after the results.
            handler.postDelayed(this::finish, 1000);
        }), executor);
    }

    private void guarded(Runnable step) {
        try {
            step.run();
        } catch (RuntimeException failure) {
            Log.e(TAG, "failed", failure);
            finish();
        }
    }

    private void finish() {
        waitingFor = null;
        browser.release();
    }

    private final class Answers implements MediaBrowser.Listener {
        @Override
        public void onSearchResultChanged(MediaBrowser source, String query, int count, MediaLibraryService.LibraryParams params) {
            if (query.equals(waitingFor)) {
                waitingFor = null;
                read(query, count);
            }
        }

        @Override
        public void onError(androidx.media3.session.MediaController source, SessionError error) {
            Log.i(TAG, "error code=" + error.code + " " + error.message);
        }
    }

    private static void print(String parent, LibraryResult<ImmutableList<MediaItem>> result, long elapsed) {
        int count = result.value == null ? 0 : result.value.size();
        Log.i(TAG, "[" + parent + "] code=" + result.resultCode + " count=" + count + " ms=" + elapsed);
        for (int i = 0; i < Math.min(SHOWN, count); i++) {
            MediaItem item = result.value.get(i);
            Log.i(TAG, "  " + item.mediaId + " | " + item.mediaMetadata.title + " | " + item.mediaMetadata.subtitle + " | "
                    + item.mediaMetadata.artworkUri);
        }
    }
}
