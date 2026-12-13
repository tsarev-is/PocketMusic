package com.pocketmusic.playback;

import android.os.Bundle;
import androidx.media3.common.C;
import androidx.media3.common.Timeline;
import androidx.media3.common.audio.BaseAudioProcessor;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.concurrent.ConcurrentHashMap;

public final class ReplayGainAudioProcessor extends BaseAudioProcessor {
    public static final String ENTRY = "pm.entry";
    private static final float CEILING = (float) Math.pow(10, -0.1 / 20);
    private static final Gain UNITY = new Gain(1, false);

    private static final class Gain {
        final float multiplier;
        final boolean limit;

        Gain(float multiplier, boolean limit) {
            this.multiplier = multiplier;
            this.limit = limit;
        }
    }

    private volatile ConcurrentHashMap<Long, Gain> gains = new ConcurrentHashMap<>();
    private volatile boolean available = true;
    // The sample-peak ceiling the equalizer asks for (linear), 0 while it is off.
    private volatile float sourceCeiling;
    private long entryId;
    private float[] frames = new float[0];
    private float[] peaks = new float[0];
    private long[] peakIndices = new long[0];
    private int peakHead;
    private int peakCount;
    private long written;
    private long emitted;
    private int delay;
    private int capacity;
    private float envelope;
    private float release;

    public void setGains(long[] entries, double[] gainDb, boolean[] limit) {
        ConcurrentHashMap<Long, Gain> next = new ConcurrentHashMap<>();
        for (int i = 0; i < entries.length; i++) {
            double multiplier = Math.pow(10, gainDb[i] / 20);
            if (multiplier <= Float.MAX_VALUE && Double.isFinite(multiplier) && multiplier != 1) {
                next.put(entries[i], new Gain((float) multiplier, limit[i]));
            }
        }
        gains = next;
    }

    /**
     * Limits every track to a sample-peak ceiling while the equalizer is on, so the equalized signal keeps its headroom.
     * NaN switches the ceiling off; the gain reduction then releases smoothly.
     */
    public void setSourceCeiling(double ceilingDb) {
        sourceCeiling = Double.isNaN(ceilingDb) ? 0 : (float) Math.min(1, Math.pow(10, ceilingDb / 20));
    }

    public boolean isAvailable() {
        return available;
    }

    @Override
    protected AudioFormat onConfigure(AudioFormat format) {
        boolean supported = format.channelCount > 0 && format.sampleRate > 0
                && (format.encoding == C.ENCODING_PCM_16BIT || format.encoding == C.ENCODING_PCM_FLOAT);
        available = supported;
        return supported ? format : AudioFormat.NOT_SET;
    }

    @Override
    protected void onFlush(StreamMetadata metadata) {
        entryId = 0;
        if (metadata.periodUid != null) {
            int periodIndex = metadata.timeline.getIndexOfPeriod(metadata.periodUid);
            if (periodIndex != C.INDEX_UNSET) {
                Timeline.Period period = metadata.timeline.getPeriod(periodIndex, new Timeline.Period());
                Timeline.Window window = metadata.timeline.getWindow(period.windowIndex, new Timeline.Window());
                Bundle extras = window.mediaItem.mediaMetadata.extras;
                if (extras != null) {
                    entryId = extras.getLong(ENTRY);
                }
            }
        }

        written = 0;
        emitted = 0;
        peakHead = 0;
        peakCount = 0;
        envelope = 1;
        if (inputAudioFormat == AudioFormat.NOT_SET || !available) {
            return;
        }

        delay = Math.max(1, inputAudioFormat.sampleRate / 200);
        capacity = delay + 2;
        int samples = capacity * inputAudioFormat.channelCount;
        if (frames.length != samples) {
            frames = new float[samples];
        }
        if (peaks.length != capacity) {
            peaks = new float[capacity];
            peakIndices = new long[capacity];
        }
        release = (float) Math.exp(-1 / (0.05 * inputAudioFormat.sampleRate));
    }

    @Override
    public void queueInput(ByteBuffer input) {
        if (!input.hasRemaining()) {
            return;
        }

        int initialPosition = input.position();
        try {
            if (!available) {
                replaceOutputBuffer(input.remaining()).put(input).flip();
                return;
            }

            int frameSize = inputAudioFormat.bytesPerFrame;
            int inputFrames = input.remaining() / frameSize;
            int outputFrames = Math.max(0, (int) (written - emitted) + inputFrames - delay);
            ByteBuffer output = replaceOutputBuffer(outputFrames * frameSize).order(ByteOrder.nativeOrder());
            float ceiling = ceiling();
            Gain gain = effective(gains.getOrDefault(entryId, UNITY), ceiling);
            boolean floating = inputAudioFormat.encoding == C.ENCODING_PCM_FLOAT;
            input.order(ByteOrder.nativeOrder());
            for (int i = 0; i < inputFrames; i++) {
                readFrame(input, floating);
                if (written - emitted > delay) {
                    emitFrame(output, floating, gain, ceiling);
                }
            }
            output.flip();
        } catch (RuntimeException failure) {
            available = false;
            emitted = written;
            input.position(initialPosition);
            replaceOutputBuffer(input.remaining()).put(input).flip();
        }
    }

    @Override
    protected void onQueueEndOfStream() {
        if (written == emitted) {
            return;
        }

        ByteBuffer output = replaceOutputBuffer((int) (written - emitted) * inputAudioFormat.bytesPerFrame)
                .order(ByteOrder.nativeOrder());
        float ceiling = ceiling();
        Gain gain = effective(gains.getOrDefault(entryId, UNITY), ceiling);
        boolean floating = inputAudioFormat.encoding == C.ENCODING_PCM_FLOAT;
        while (emitted < written) {
            emitFrame(output, floating, gain, ceiling);
        }
        output.flip();
    }

    private float ceiling() {
        float forced = sourceCeiling;
        return forced > 0 ? Math.min(CEILING, forced) : CEILING;
    }

    private Gain effective(Gain gain, float ceiling) {
        return ceiling < CEILING && !gain.limit ? new Gain(gain.multiplier, true) : gain;
    }

    private void readFrame(ByteBuffer input, boolean floating) {
        int channels = inputAudioFormat.channelCount;
        int frame = (int) (written % capacity) * channels;
        float peak = 0;
        for (int channel = 0; channel < channels; channel++) {
            float sample = floating ? input.getFloat() : input.getShort() / 32768f;
            if (!Float.isFinite(sample)) {
                sample = 0;
            }
            frames[frame + channel] = sample;
            peak = Math.max(peak, Math.abs(sample));
        }

        // A monotonic deque gives the maximum across the look-ahead window in amortized constant time.
        while (peakCount > 0 && peaks[(peakHead + peakCount - 1) % capacity] <= peak) {
            peakCount--;
        }
        int tail = (peakHead + peakCount) % capacity;
        peaks[tail] = peak;
        peakIndices[tail] = written++;
        peakCount++;
    }

    private void emitFrame(ByteBuffer output, boolean floating, Gain gain, float ceiling) {
        float peak = peaks[peakHead];
        float desired = gain.limit && peak > 0 ? Math.min(1, ceiling / peak / gain.multiplier) : 1;
        int channels = inputAudioFormat.channelCount;
        int frame = (int) (emitted % capacity) * channels;
        if (!gain.limit) {
            // A ceiling that was switched off lets the gain back up gradually, not in one step.
            envelope = 1 - (1 - envelope) * release;
        } else if (desired < envelope) {
            long untilPeak = peakIndices[peakHead] - emitted;
            envelope += (desired - envelope) / (untilPeak + 1);
        } else {
            envelope = Math.min(desired, 1 - (1 - envelope) * release);
        }

        float factor = gain.multiplier * envelope;
        if (gain.limit) {
            // A smaller, earlier peak can arrive before the attack reaches the look-ahead maximum.
            float currentPeak = 0;
            for (int channel = 0; channel < channels; channel++) {
                currentPeak = Math.max(currentPeak, Math.abs(frames[frame + channel]));
            }
            if (currentPeak > 0) {
                factor = Math.min(factor, ceiling / currentPeak);
                envelope = Math.min(envelope, factor / gain.multiplier);
            }
        }
        for (int channel = 0; channel < channels; channel++) {
            float sample = frames[frame + channel] * factor;
            if (floating) {
                output.putFloat(sample);
            } else {
                output.putShort((short) Math.max(Short.MIN_VALUE, Math.min(Short.MAX_VALUE, Math.round(sample * 32768))));
            }
        }
        if (peakIndices[peakHead] == emitted++) {
            peakHead = (peakHead + 1) % capacity;
            peakCount--;
        }
    }

    public static String selfTest() throws UnhandledAudioFormatException {
        float limited = measuredPeak(0.9f, 6, true);
        float linear = measuredPeak(0.5f, 3, false);
        float expected = (float) (0.5 * Math.pow(10, 3.0 / 20));
        // The ceiling of the equalizer (-1.5 dBFS) on full-scale signals of a track without ReplayGain.
        float equalizerCeiling = (float) Math.pow(10, -1.5 / 20);
        float sine = measuredPeak(1f, 0, false, -1.5, 0);
        float impulse = measuredPeak(1f, 0, false, -1.5, 1);
        float mixed = measuredPeak(1f, 0, false, -1.5, 2);
        return "max=" + limited + " linear=" + linear + " expected=" + expected
                + " eqSine=" + sine + " eqImpulse=" + impulse + " eqMixed=" + mixed
                + " pass=" + (limited <= CEILING + 1e-6f && Math.abs(linear - expected) < 1e-6f
                        && Math.max(sine, Math.max(impulse, mixed)) <= equalizerCeiling + 1e-6f);
    }

    private static float measuredPeak(float amplitude, double gain, boolean limit) throws UnhandledAudioFormatException {
        return measuredPeak(amplitude, gain, limit, Double.NaN, 0);
    }

    // Signal 0: a sine of 1 kHz; 1: full-scale impulses every 10 ms; 2: 60 Hz and 3 kHz mixed, peaks at full scale.
    private static float measuredPeak(float amplitude, double gain, boolean limit, double ceilingDb, int signal)
            throws UnhandledAudioFormatException {
        ReplayGainAudioProcessor processor = new ReplayGainAudioProcessor();
        processor.setGains(new long[]{1}, new double[]{gain}, new boolean[]{limit});
        processor.setSourceCeiling(ceilingDb);
        processor.configure(new AudioFormat(48_000, 1, C.ENCODING_PCM_FLOAT));
        processor.flush(StreamMetadata.DEFAULT);
        processor.entryId = 1;
        ByteBuffer input = ByteBuffer.allocateDirect(4800 * Float.BYTES).order(ByteOrder.nativeOrder());
        for (int frame = 0; frame < 4800; frame++) {
            float sample;
            if (signal == 1) {
                sample = frame % 480 == 0 ? amplitude : 0;
            } else if (signal == 2) {
                sample = amplitude * (float) (0.5 * Math.sin(2 * Math.PI * frame * 60 / 48_000.0) + 0.5 * Math.sin(2 * Math.PI * frame * 3000 / 48_000.0));
            } else {
                sample = amplitude * (float) Math.sin(2 * Math.PI * frame / 48);
            }
            input.putFloat(sample);
        }
        input.flip();
        processor.queueInput(input);
        float max = peakOf(processor.getOutput());
        processor.queueEndOfStream();
        return Math.max(max, peakOf(processor.getOutput()));
    }

    private static float peakOf(ByteBuffer output) {
        float max = 0;
        while (output.hasRemaining()) {
            max = Math.max(max, Math.abs(output.getFloat()));
        }
        return max;
    }
}
