package com.pocketmusic.playback;

import android.content.Context;
import android.media.MediaFormat;
import android.os.Handler;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.exoplayer.DefaultRenderersFactory;
import androidx.media3.exoplayer.ExoPlaybackException;
import androidx.media3.exoplayer.Renderer;
import androidx.media3.exoplayer.audio.AudioRendererEventListener;
import androidx.media3.exoplayer.audio.AudioSink;
import androidx.media3.exoplayer.audio.DefaultAudioSink;
import androidx.media3.exoplayer.audio.MediaCodecAudioRenderer;
import androidx.media3.exoplayer.mediacodec.MediaCodecAdapter;
import androidx.media3.exoplayer.mediacodec.MediaCodecInfo;
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector;
import java.util.ArrayList;

public final class PlaybackRenderersFactory extends DefaultRenderersFactory {
    private final AudioProcessor[] processors;

    public PlaybackRenderersFactory(Context context, ReplayGainAudioProcessor replayGain, AudioProcessor capture) {
        super(context);
        processors = capture == null ? new AudioProcessor[]{replayGain} : new AudioProcessor[]{replayGain, capture};
    }

    @Override
    protected AudioSink buildAudioSink(Context context, boolean enableFloatOutput, boolean enablePlaybackParams) {
        // The high-resolution float output path in DefaultAudioSink bypasses custom processors.
        return new DefaultAudioSink.Builder(context)
                .setEnableFloatOutput(false)
                .setEnableAudioOutputPlaybackParameters(enablePlaybackParams)
                .setAudioProcessors(processors)
                .build();
    }

    @Override
    protected void buildAudioRenderers(Context context, int extensionRendererMode, MediaCodecSelector selector,
            boolean enableDecoderFallback, AudioSink sink, Handler handler,
            AudioRendererEventListener listener, ArrayList<Renderer> output) {
        output.add(new PlatformAudioRenderer(context, getCodecAdapterFactory(), selector,
                enableDecoderFallback, handler, listener, sink));
    }

    private static final class PlatformAudioRenderer extends MediaCodecAudioRenderer {
        private static final int PLATFORM_MP3_DELAY = 529;

        PlatformAudioRenderer(Context context, MediaCodecAdapter.Factory factory, MediaCodecSelector selector,
                boolean enableDecoderFallback, Handler handler, AudioRendererEventListener listener, AudioSink sink) {
            super(context, factory, selector, enableDecoderFallback, handler, listener, sink);
        }

        @Override
        protected void onOutputFormatChanged(Format format, MediaFormat outputFormat) throws ExoPlaybackException {
            MediaCodecInfo decoder = getCodecInfo();
            if (decoder != null && MimeTypes.AUDIO_MPEG.equals(format.sampleMimeType)
                    && format.encoderDelay >= PLATFORM_MP3_DELAY
                    && ("c2.android.mp3.decoder".equals(decoder.name) || "OMX.google.mp3.decoder".equals(decoder.name))) {
                // Media3 1.11 applies the decoder delay to Xing/LAME metadata. These AOSP codecs already
                // remove those frames from the start and append them at EOS. Undo only the duplicate trim.
                format = format.buildUpon()
                        .setEncoderDelay(format.encoderDelay - PLATFORM_MP3_DELAY)
                        .setEncoderPadding(format.encoderPadding + PLATFORM_MP3_DELAY)
                        .build();
            }
            super.onOutputFormatChanged(format, outputFormat);
        }
    }
}
