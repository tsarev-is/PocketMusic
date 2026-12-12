package com.pocketmusic.playback;

/**
 * Decides whether the player may send a request of a radio stream, and learns how each opening ended, so the journal of the app records
 * the attempt before it leaves and completes it from what the server did.
 */
public interface RadioStreamPolicy extends StreamPolicy {
    // Before the first request of an opening: a number for opened(), or a negative number when the request may not be sent.
    long begin(String url);

    // The outcome of an opening that begin() allowed: true when the server answered and the stream started to arrive.
    void opened(long attempt, boolean ok);
}
