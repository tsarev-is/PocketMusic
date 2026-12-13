package com.pocketmusic.playback;

import android.os.Bundle;
import android.os.SystemClock;
import android.util.Log;
import androidx.media3.common.Timeline;
import androidx.media3.common.audio.BaseAudioProcessor;
import java.io.BufferedOutputStream;
import java.io.Closeable;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.PrintWriter;
import java.nio.ByteBuffer;
import java.util.Locale;

/** Records the actual PCM leaving the ReplayGain processor when armed from the Debug session. */
public final class PcmCapture extends BaseAudioProcessor implements Closeable {
    private final byte[] scratch = new byte[8192];
    private BufferedOutputStream pcm;
    private PrintWriter boundaries;
    private long offset;

    public synchronized void arm(String directory, String name) throws IOException {
        close();
        File base = new File(directory);
        pcm = new BufferedOutputStream(new FileOutputStream(new File(base, name + ".pcm")));
        try {
            boundaries = new PrintWriter(new File(base, name + ".tsv"), "UTF-8");
        } catch (IOException failure) {
            close();
            throw failure;
        }
        offset = 0;
    }

    @Override
    public synchronized void close() {
        if (boundaries != null) {
            boundaries.close();
            boundaries = null;
        }
        if (pcm != null) {
            try {
                pcm.close();
            } catch (IOException failure) {
                Log.w("PocketMusic", "PCM capture close failed", failure);
            }
            pcm = null;
        }
    }

    /**
     * Records a volume the output applies to this stream from now on. The PCM above is taken before the volume, and the processor
     * runs ahead of the output, so each line carries the media position the change applies at and the clock shared by both players.
     */
    public synchronized void gain(long positionMs, float volume) {
        if (boundaries == null) {
            return;
        }

        boundaries.printf(Locale.ROOT, "gain\t%d\t%d\t%d\t%.4f%n", offset, SystemClock.elapsedRealtime(), positionMs, volume);
        boundaries.flush();
    }

    @Override
    protected AudioFormat onConfigure(AudioFormat format) {
        return format;
    }

    @Override
    protected synchronized void onFlush(StreamMetadata metadata) {
        if (boundaries == null) {
            return;
        }

        int periodIndex = metadata.periodUid == null ? -1 : metadata.timeline.getIndexOfPeriod(metadata.periodUid);
        long entry = 0;
        String mediaId = "";
        if (periodIndex >= 0) {
            Timeline.Period period = metadata.timeline.getPeriod(periodIndex, new Timeline.Period());
            Timeline.Window window = metadata.timeline.getWindow(period.windowIndex, new Timeline.Window());
            mediaId = window.mediaItem.mediaId;
            Bundle extras = window.mediaItem.mediaMetadata.extras;
            if (extras != null) {
                entry = extras.getLong(ReplayGainAudioProcessor.ENTRY);
            }
        }

        boundaries.printf("stream\t%d\t%d\t%d\t%d\t%d\t%s\t%d%n", offset, inputAudioFormat.sampleRate,
                inputAudioFormat.channelCount, inputAudioFormat.encoding, entry, mediaId, metadata.positionOffsetUs);
        boundaries.flush();
    }

    @Override
    public synchronized void queueInput(ByteBuffer input) {
        if (!input.hasRemaining()) {
            return;
        }

        if (pcm != null) {
            try {
                ByteBuffer samples = input.duplicate();
                while (samples.hasRemaining()) {
                    int count = Math.min(samples.remaining(), scratch.length);
                    samples.get(scratch, 0, count);
                    pcm.write(scratch, 0, count);
                    offset += count;
                }
            } catch (IOException failure) {
                Log.w("PocketMusic", "PCM capture write failed", failure);
                close();
            }
        }
        replaceOutputBuffer(input.remaining()).put(input).flip();
    }

    @Override
    protected synchronized void onQueueEndOfStream() {
        if (pcm != null) {
            try {
                pcm.flush();
                boundaries.printf("end\t%d%n", offset);
                boundaries.flush();
            } catch (IOException failure) {
                Log.w("PocketMusic", "PCM capture flush failed", failure);
                close();
            }
        }
    }
}
