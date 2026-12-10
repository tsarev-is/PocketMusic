using Android.Media;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Downloads;

/// <summary>
/// Checks a downloaded file with <c>MediaExtractor</c> and <c>MediaCodec</c>: the audio track opens, the first and the last
/// seconds decode, and the container tells the length. A codec without a decoder on the phone fails.
/// </summary>
internal sealed class AndroidMediaVerifier(ILogger<AndroidMediaVerifier> logger) : IMediaVerifier
{
    private const long ProbeSpanUs = 2_000_000;
    private const long TimeoutUs = 10_000;
    private const int MaxIdleRounds = 500;

    /// <inheritdoc />
    public Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(() => Probe(path, cancellationToken), cancellationToken);

    private MediaProbe Probe(string path, CancellationToken cancellationToken)
    {
        using var extractor = new MediaExtractor();
        try
        {
            extractor.SetDataSource(path);
        }
        catch (Exception exception) when (exception is Java.IO.IOException or Java.Lang.IllegalArgumentException)
        {
            logger.LogInformation(exception, "The downloaded file does not open.");
            return new MediaProbe(false, null, "open");
        }

        var track = -1;
        MediaFormat? format = null;
        for (var i = 0; i < extractor.TrackCount; i++)
        {
            var candidate = extractor.GetTrackFormat(i);
            if (candidate.GetString(MediaFormat.KeyMime)?.StartsWith("audio/", StringComparison.Ordinal) == true)
            {
                track = i;
                format = candidate;
                break;
            }

            candidate.Dispose();
        }

        if (format is null)
        {
            return new MediaProbe(false, null, "no_audio");
        }

        using (format)
        {
            long? durationMs = format.ContainsKey(MediaFormat.KeyDuration) ? format.GetLong(MediaFormat.KeyDuration) / 1000 : null;
            var mime = format.GetString(MediaFormat.KeyMime)!;
            extractor.SelectTrack(track);
            MediaCodec codec;
            try
            {
                codec = MediaCodec.CreateDecoderByType(mime);
            }
            catch (Exception exception) when (exception is Java.IO.IOException or Java.Lang.IllegalArgumentException)
            {
                logger.LogInformation("No decoder for {Mime}.", mime);
                return new MediaProbe(false, durationMs, "codec");
            }

            using (codec)
            {
                try
                {
                    codec.Configure(format, null, null, MediaCodecConfigFlags.None);
                    codec.Start();
                    var start = Decode(codec, extractor, 0, cancellationToken);
                    var endStart = Math.Max(0, (durationMs ?? 0) * 1000 - ProbeSpanUs);
                    var end = endStart > ProbeSpanUs ? DecodeAfterSeek(codec, extractor, endStart, cancellationToken) : start;
                    codec.Stop();
                    return start && end ? new MediaProbe(true, durationMs) : new MediaProbe(false, durationMs, "decode");
                }
                catch (Java.Lang.IllegalStateException exception)
                {
                    logger.LogInformation(exception, "The downloaded file does not decode.");
                    return new MediaProbe(false, durationMs, "decode");
                }
                finally
                {
                    codec.Release();
                }
            }
        }
    }

    private static bool DecodeAfterSeek(MediaCodec codec, MediaExtractor extractor, long fromUs, CancellationToken cancellationToken)
    {
        codec.Flush();
        extractor.SeekTo(fromUs, MediaExtractorSeekTo.PreviousSync);
        return Decode(codec, extractor, extractor.SampleTime, cancellationToken);
    }

    /// <summary>
    /// Feeds two seconds of samples from the current position and tells whether decoded audio came out.
    /// </summary>
    private static bool Decode(MediaCodec codec, MediaExtractor extractor, long fromUs, CancellationToken cancellationToken)
    {
        using var info = new MediaCodec.BufferInfo();
        var input = true;
        var decoded = 0L;
        for (var round = 0; round < MaxIdleRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (input)
            {
                var index = codec.DequeueInputBuffer(TimeoutUs);
                if (index >= 0)
                {
                    var buffer = codec.GetInputBuffer(index)!;
                    var size = extractor.ReadSampleData(buffer, 0);
                    if (size < 0 || extractor.SampleTime - fromUs > ProbeSpanUs)
                    {
                        codec.QueueInputBuffer(index, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                        input = false;
                    }
                    else
                    {
                        codec.QueueInputBuffer(index, 0, size, extractor.SampleTime, MediaCodecBufferFlags.None);
                        extractor.Advance();
                    }
                }
            }

            var output = codec.DequeueOutputBuffer(info, TimeoutUs);
            if (output >= 0)
            {
                decoded += info.Size;
                var end = (info.Flags & MediaCodecBufferFlags.EndOfStream) != 0;
                codec.ReleaseOutputBuffer(output, false);
                if (end)
                {
                    break;
                }

                round = 0;
            }
        }

        return decoded > 0;
    }
}
