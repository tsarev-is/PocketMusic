using System.Diagnostics;
using Android.Media;
using Microsoft.Win32.SafeHandles;
using PocketMusic.Android.Storage;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Android.Analysis;

/// <summary>
/// Decodes one file on the background analysis thread and streams PCM to the native analyzer.
/// </summary>
/// <remarks>
/// Every decode marks its own file in the <see cref="DecodeGuard"/> while it runs, so a crash holds back only the file that
/// was open, also inside a comparison of two copies.
/// </remarks>
internal sealed class MediaCodecDecoder(AndroidPublishFileSystem files, DecodeGuard guard) : IAudioAnalyzer, ICopyAudioAnalyzer
{
    /// <inheritdoc />
    public AudioMeasurements Analyze(string path, CancellationToken token) =>
        Background(() => Decode("analysis", path, token).Measurements);

    public ComparedCopies Compare(string current, string candidate, Action checkpoint, CancellationToken token) =>
        Compare(current, candidate, checkpoint, token, null);

    public ComparedCopies CompareOpening(string current, string candidate, Action checkpoint, CancellationToken token) =>
        Compare(current, candidate, checkpoint, token, 40000);

    private ComparedCopies Compare(string current, string candidate, Action checkpoint, CancellationToken token, int? limitMs) =>
        Background(() =>
        {
            // A held copy stops the comparison before either file is decoded.
            guard.ThrowIfHeld(current, candidate);
            var first = Decode("copy", current, token, checkpoint, limitMs);
            using var a = first.Comparison;
            var second = Decode("copy", candidate, token, checkpoint, limitMs);
            using var b = second.Comparison;
            checkpoint();
            return new ComparedCopies(first.Measurements, second.Measurements, NativeAnalyzer.Compare(a!, b!));
        });

    private static T Background<T>(Func<T> work)
    {
        var tid = global::Android.OS.Process.MyTid();
        var priority = global::Android.OS.Process.GetThreadPriority(tid);
        try
        {
            global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.Background);
            return work();
        }
        finally
        {
            global::Android.OS.Process.SetThreadPriority(tid, priority);
        }
    }

    private sealed record Decoded(AudioMeasurements Measurements, NativeAnalyzer? Comparison);

    private Decoded Decode(string kind, string path, CancellationToken token, Action? checkpoint = null, int? limitMs = null)
    {
        using var mark = guard.Enter(kind, path);
        using var document = files.OpenAudioDocument(path);
        // Borrow the same seekable descriptor for sniffing. The document owns it through extractor release.
        using var source = new FileStream(new SafeFileHandle(document.Fd, ownsHandle: false), FileAccess.Read);
        var sniff = ContainerSniffer.Sniff(source);
        if (sniff.Status == SniffStatus.Unsupported) throw new NotSupportedException();
        if (sniff.Status != SniffStatus.Supported) throw new InvalidDataException();
        using var extractor = new MediaExtractor();
        try
        {
            try { extractor.SetDataSource(document.FileDescriptor!, 0, source.Length); }
            catch (Java.IO.IOException ex)
            {
                throw new InvalidDataException("Extractor could not open the encoded stream.", ex);
            }
            var lame = sniff.Container == ContainerKind.Mp3 ? LameProfile.Read(source) : default;
            return DecodeTrack(extractor, sniff, lame.Mode, lame.HeaderBytes, token, checkpoint, limitMs);
        }
        catch (MediaCodec.CodecException ex) when (ex.ErrorCode is MediaCodecErrorCode.InsufficientResource or MediaCodecErrorCode.Reclaimed)
        {
            throw new AnalysisEnvironmentException("Codec resources unavailable.", ex);
        }
        catch (MediaCodec.CodecException ex) when (!ex.IsRecoverable && !ex.IsTransient)
        {
            throw new InvalidDataException("Malformed encoded stream.", ex);
        }
        finally { extractor.Release(); }
    }

    private static Decoded DecodeTrack(MediaExtractor extractor, SniffResult sniff, AudioBitrateMode mode,
        int headerBytes, CancellationToken token, Action? checkpoint, int? limitMs)
    {
        for (var index = 0; index < extractor.TrackCount; index++)
        {
            using var format = extractor.GetTrackFormat(index);
            var mime = format.GetString(MediaFormat.KeyMime);
            if (mime?.StartsWith("audio/", StringComparison.Ordinal) != true) continue;
            extractor.SelectTrack(index);
            using var codecs = new MediaCodecList(MediaCodecListKind.RegularCodecs);
            var name = codecs.FindDecoderForFormat(format) ?? throw new NotSupportedException();
            using var codec = MediaCodec.CreateByCodecName(name) ?? throw new IOException("Decoder unavailable.");
            try { return DecodeWithCodec(codec, extractor, format, index, mime, sniff, mode, headerBytes, token, checkpoint, limitMs); }
            finally { codec.Release(); }
        }
        throw new InvalidDataException("No audio track.");
    }

    private static Decoded DecodeWithCodec(MediaCodec codec, MediaExtractor extractor, MediaFormat format,
        int index, string mime, SniffResult sniff, AudioBitrateMode mode, int headerBytes,
        CancellationToken token, Action? checkpoint, int? limitMs)
    {
        // The raw extractor already declares its sample encoding. Compressed streams
        // can preserve peak headroom on decoders that support floating-point output.
        if (mime != "audio/raw") format.SetInteger(MediaFormat.KeyPcmEncoding, (int)Encoding.PcmFloat);
        try
        {
            codec.Configure(format, null, null, 0);
        }
        catch (Exception ex) when (mime != "audio/raw" && ex is (MediaCodec.CodecException { IsRecoverable: false, IsTransient: false, ErrorCode: not (MediaCodecErrorCode.InsufficientResource or MediaCodecErrorCode.Reclaimed) } or Java.Lang.IllegalArgumentException))
        {
            codec.Reset();
            using var original = extractor.GetTrackFormat(index);
            codec.Configure(original, null, null, 0);
        }
        codec.Start();
        // Release works from both the executing and error states. Stop can mask a fatal decode error.
        var declared = format.GetInteger(MediaFormat.KeyBitRate, 0);
        var nominal = new NominalAudioProfile(sniff.Codec, declared > 0 ? (int)Math.Round(declared / 1000d) : null, mode);
        return ReadOutput(codec, extractor, sniff.Container, format.GetLong(MediaFormat.KeyDuration, 0) / 1000,
            nominal, headerBytes, token, checkpoint, limitMs);
    }

    private static Decoded ReadOutput(MediaCodec codec, MediaExtractor extractor, ContainerKind? container, long expectedMs,
        NominalAudioProfile nominal, int headerBytes, CancellationToken token, Action? checkpoint, int? limitMs)
    {
        using var info = new MediaCodec.BufferInfo();
        var stalled = Stopwatch.StartNew();
        var inputDone = false;
        long audioBytes = 0;
        var firstPacket = true;
        var thermal = Stopwatch.StartNew();
        NativeAnalyzer? analyzer = null;
        int rate = 0, channels = 0, encoding = 0;
        float[] scratch = [];
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (checkpoint is not null && thermal.ElapsedMilliseconds >= 250)
                {
                    checkpoint();
                    thermal.Restart();
                }
                while (!inputDone)
                {
                    int input = codec.DequeueInputBuffer(0);
                    if (input < 0) break;
                    using var buffer = codec.GetInputBuffer(input)!;
                    int count = extractor.ReadSampleData(buffer, 0);
                    inputDone = count < 0;
                    // Read the packet before it is queued: from then on the buffer belongs to the codec, which can unmap or
                    // reuse its memory (a read after the queue crashed the process).
                    // Extractors generally skip the Xing/Info frame. Exclude it if it is returned.
                    var header = !inputDone && firstPacket && count == headerBytes && IsEncoderHeader(buffer, count);
                    var sampleTime = inputDone ? 0 : extractor.SampleTime;
                    codec.QueueInputBuffer(input, 0, Math.Max(0, count), sampleTime,
                        inputDone ? MediaCodecBufferFlags.EndOfStream : 0);
                    if (!inputDone)
                    {
                        if (!header) audioBytes += count;
                        firstPacket = false;
                        extractor.Advance();
                    }
                    stalled.Restart();
                }

                int output = codec.DequeueOutputBuffer(info, 1000);
                if (output == (int)MediaCodecInfoState.OutputFormatChanged)
                {
                    using var format = codec.OutputFormat;
                    var newRate = format.GetInteger(MediaFormat.KeySampleRate);
                    var newChannels = format.GetInteger(MediaFormat.KeyChannelCount);
                    if (analyzer != null && (newRate != rate || newChannels != channels))
                        throw new InvalidDataException("PCM geometry changed.");
                    rate = newRate;
                    channels = newChannels;
                    encoding = format.GetInteger(MediaFormat.KeyPcmEncoding, (int)Encoding.Pcm16bit);
                }
                else if (output >= 0)
                {
                    try
                    {
                        if (info.Size > 0)
                        {
                            using var buffer = codec.GetOutputBuffer(output)!;
                            if (rate <= 0 || channels <= 0 || info.Offset < 0 || info.Size > buffer.Capacity() - info.Offset)
                                throw new InvalidDataException("Invalid codec buffer.");
                            analyzer ??= new NativeAnalyzer(rate, channels, checkpoint is not null);
                            Feed(analyzer, buffer.GetDirectBufferAddress() + info.Offset, info.Size, encoding, ref scratch);
                        }
                    }
                    finally { codec.ReleaseOutputBuffer(output, false); }
                    var prefixComplete = limitMs is { } limit && analyzer?.DecodedMilliseconds >= limit;
                    if (prefixComplete || info.Flags.HasFlag(MediaCodecBufferFlags.EndOfStream))
                    {
                        var result = analyzer?.Finish() ?? throw new InvalidDataException("Empty audio track.");
                        if (limitMs is null) AnalysisTuning.CheckDuration(container, expectedMs, result.DurationMs);
                        result = result with { Profile = AudioFileProfile.FromPackets(audioBytes, analyzer!.DecodedMilliseconds, nominal) };
                        var retained = checkpoint is null ? null : analyzer;
                        if (retained is not null) analyzer = null;
                        return new(result, retained);
                    }
                    stalled.Restart();
                }
                else if (stalled.Elapsed > TimeSpan.FromSeconds(30)) throw new IOException("Decoder stalled.");
            }
        }
        finally { analyzer?.Dispose(); }
    }

    /// <summary>
    /// Whether an input packet is the Xing/Info frame. Call it only while the buffer is still the caller's, before it is queued.
    /// </summary>
    private static unsafe bool IsEncoderHeader(Java.Nio.ByteBuffer buffer, int length)
    {
        var address = buffer.GetDirectBufferAddress();
        if (address == 0 || length > buffer.Capacity()) return false;
        var bytes = new ReadOnlySpan<byte>((void*)address, length);
        foreach (var offset in new[] { 13, 21, 36 })
            if (length >= offset + 4 && (bytes.Slice(offset, 4).SequenceEqual("Xing"u8)
                || bytes.Slice(offset, 4).SequenceEqual("Info"u8))) return true;
        return false;
    }

    private static unsafe void Feed(NativeAnalyzer analyzer, nint address, int size, int encoding, ref float[] scratch)
    {
        if (encoding == (int)Encoding.PcmFloat && size % 4 == 0)
        {
            analyzer.Feed(new ReadOnlySpan<float>((void*)address, size / 4));
            return;
        }
        var width = (Encoding)encoding switch
        {
            Encoding.Pcm16bit => 2,
            Encoding.Pcm24bitPacked => 3,
            Encoding.Pcm32bit => 4,
            Encoding.Pcm8bit => 1,
            _ => throw new NotSupportedException("Unsupported PCM encoding."),
        };
        if (size % width != 0) throw new InvalidDataException("Partial PCM sample.");
        var length = size / width;
        if (scratch.Length < length) scratch = new float[length];
        var bytes = (byte*)address;
        for (var i = 0; i < length; i++, bytes += width)
            scratch[i] = width switch
            {
                1 => (bytes[0] - 128) / 128f,
                2 => *(short*)bytes / 32768f,
                3 => (bytes[0] << 8 | bytes[1] << 16 | bytes[2] << 24) / 2147483648f,
                _ => *(int*)bytes / 2147483648f,
            };
        analyzer.Feed(scratch.AsSpan(0, length));
    }
}
