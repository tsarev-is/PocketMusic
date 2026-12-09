package com.pocketmusic.playback;

import androidx.media3.session.MediaLibraryService;
import androidx.media3.session.MediaSession;

public abstract class PlaybackLibraryService extends MediaLibraryService {
    // The .NET binding exposes both JVM return signatures as abstract C# methods.
    // Implement the covariant Java override here so the native bridge belongs to javac.
    @Override
    public MediaLibrarySession onGetSession(MediaSession.ControllerInfo controller) {
        return getPlaybackSession();
    }

    protected abstract MediaLibrarySession getPlaybackSession();
}
