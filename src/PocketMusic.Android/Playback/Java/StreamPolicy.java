package com.pocketmusic.playback;

/** Decides whether the player may send a request of a preview stream: every request, and every redirect it gets. */
public interface StreamPolicy {
    // The address of the request, and whether it came from a redirect; true when the request may be sent.
    boolean allows(String url, boolean redirect);
}
