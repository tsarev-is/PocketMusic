package com.pocketmusic.playback;

/** The ten seconds a stream of a network track has from the moment nothing comes, for every request, address and pause together. */
public interface StreamStall {
    /** Nothing comes: begins to count, {@code alreadyMs} ago, or goes on counting; returns what is left in milliseconds, 0 when it is over. */
    long stalled(long alreadyMs);

    /** Whether the address may be asked for again; once until bytes come. */
    boolean renew();

    /** Bytes have come. */
    void goesOn();
}
