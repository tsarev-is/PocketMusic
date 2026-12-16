package com.pocketmusic.playback;

/**
 * The patience of a stream of a network track from the moment nothing comes, for every request, address and pause together: thirty
 * seconds until its first bytes, while its address may still be found, and ten seconds once bytes have come from the network or the cache.
 */
public interface StreamStall {
    /** Nothing comes: begins to count, {@code alreadyMs} ago, or goes on counting; returns what is left in milliseconds, 0 when it is over. */
    long stalled(long alreadyMs);

    /** Whether the address may be asked for again; once until bytes come. */
    boolean renew();

    /** Bytes have come from the network. */
    void goesOn();

    /** Bytes have come, from the cache or the network: the stream has begun, although its address may not be known yet. */
    void began();
}
