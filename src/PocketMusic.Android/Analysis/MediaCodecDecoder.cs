using System.Diagnostics;
using Android.Media;
using Microsoft.Win32.SafeHandles;
using PocketMusic.Android.Storage;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Recommendations.Fragments;

namespace PocketMusic.Android.Analysis;

/// <summary>
/// Decodes one file on the background analysis thread and streams PCM to the native analyzer.
/// </summary>
/// <remarks>
/// Every decode marks its own file in the <see cref="DecodeGuard"/> while it runs, so a crash holds back only the file that
/// was open, also inside a comparison of two copies.
/// </remarks>
internal sealed class MediaCodecDecoder(AndroidPublishFileSystem files, DecodeGuard guard) : IAudioAnalyzer, ICopyAudioAnalyzer, ISoundDecoder, IFragmentDecoder
{
    /// <inheritdoc />
    public AudioMeasurements Analyze(string path, CancellationToken token) =>
        Background(() => Decode("analysis", path, token).Measurements!);

    /// <inheritdoc />
    public AudioMeasurements AnalyzeTransitions(string path, CancellationToken token) =>
        Background(() => Decode("analysis", path, token, plan: new(SoundMeasurements.Transitions, [])).Measurements!);

    /// <inheritdoc />
    public SoundPass Decode(string path, IReadOnlyList<SpectrogramRecipe> inputs, SoundMeasurements measure, CancellationToken token) =>
        Background(() =>
        {
            var decoded = Decode(measure == SoundMeasurements.None ? "sound" : "analysis", path, token, plan: new(measure, inputs));
            return new SoundPass(decoded.Measurements, decoded.DurationMs, decoded.Spectrograms);
        });

    /// <inheritdoc />
    public SoundPass Decode(FragmentMedia media, IReadOnlyList<SpectrogramRecipe> inputs, CancellationToken token) =>
        Background(() =>
        {
            using var source = new FragmentDataSource(media);
            using var extractor = new MediaExtractor();
            try
            {
                try { extractor.SetDataSource(source); }
                catch (Java.IO.IOException ex)
                {
                    throw new InvalidDataException("Extractor could not open the fragment.", ex);
                }
                var decoded = DecodeTrack(extractor, new(SniffStatus.Supported, null, string.Empty), default, 0, token, null, FragmentTuning.Seconds * 1000, new(SoundMeasurements.None, inputs), media);
                return new SoundPass(null, decoded.DurationMs, decoded.Spectrograms);
            }
            finally { extractor.Release(); }
        });

    // The middle of the track. A stream without an index, which would have to be read from its start, gives no fragment.
    private static void SeekToFragment(MediaExtractor extractor, MediaFormat format, FragmentMedia media)
    {
        var start = media.StartMs(format.GetLong(MediaFormat.KeyDuration, 0) / 1000) * 1000;
        if (start <= 0) return;
        extractor.SeekTo(start, MediaExtractorSeekTo.ClosestSync);
        var at = extractor.SampleTime;
        if (at < 0) throw new InvalidDataException("The stream ends before its middle.");
        if (Math.Abs(at - start) > FragmentTuning.SeekSeconds * 1_000_000L) throw new NotSupportedException("The stream cannot be sought in.");
    }

    /// <summary>
    /// Hands the bytes of a fragment to the extractor, which asks for them on a thread of its own.
    /// </summary>
    private sealed class FragmentDataSource(FragmentMedia media) : MediaDataSource
    {
        public override long Size => media.Length;

        public override int ReadAt(long position, byte[]? buffer, int offset, int size)
        {
            if (buffer is null || size == 0) return 0;
            var read = media.Read(position, buffer.AsSpan(offset, size));
            return read > 0 ? read : -1;
        }

        public override void Close()
        {
        }
    }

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
            return new ComparedCopies(first.Measurements!, second.Measurements!, NativeAnalyzer.Compare(a!, b!));
        });

    /// <summary>
    /// Runs work at the priority of background threads. The threads a native library starts meanwhile inherit it.
    /// </summary>
    internal static T Background<T>(Func<T> work)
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

    private sealed record Decoded(AudioMeasurements? Measurements, NativeAnalyzer? Comparison, long DurationMs, IReadOnlyList<Spectrogram> Spectrograms);

    /// <summary>
    /// What a pass makes of the PCM.
    /// </summary>
    private sealed record Plan(SoundMeasurements Measure, IReadOnlyList<SpectrogramRecipe> Spectrograms)
    {
        public static readonly Plan Measurements = new(SoundMeasurements.Full, []);
    }

    private Decoded Decode(string kind, string path, CancellationToken token, Action? checkpoint = null, int? limitMs = null, Plan? plan = null)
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
            var lame = sniff.Container == ContainerKind.Mp3 ? Mp3Header.Read(source) : default;
            return DecodeTrack(extractor, sniff, lame.Mode, lame.HeaderBytes, token, checkpoint, limitMs, plan ?? Plan.Measurements);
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
        int headerBytes, CancellationToken token, Action? checkpoint, int? limitMs, Plan plan, FragmentMedia? fragment = null)
    {
        for (var index = 0; index < extractor.TrackCount; index++)
        {
            using var format = extractor.GetTrackFormat(index);
            var mime = format.GetString(MediaFormat.KeyMime);
            if (mime?.StartsWith("audio/", StringComparison.Ordinal) != true) continue;
            extractor.SelectTrack(index);
            if (fragment is not null) SeekToFragment(extractor, format, fragment);
            using var codecs = new MediaCodecList(MediaCodecListKind.RegularCodecs);
            var name = codecs.FindDecoderForFormat(format) ?? throw new NotSupportedException();
            using var codec = MediaCodec.CreateByCodecName(name) ?? throw new IOException("Decoder unavailable.");
            try { return DecodeWithCodec(codec, extractor, format, index, mime, sniff, mode, headerBytes, token, checkpoint, limitMs, plan); }
            finally { codec.Release(); }
        }
        throw new InvalidDataException("No audio track.");
    }

    private static Decoded DecodeWithCodec(MediaCodec codec, MediaExtractor extractor, MediaFormat format,
        int index, string mime, SniffResult sniff, AudioBitrateMode mode, int headerBytes,
        CancellationToken token, Action? checkpoint, int? limitMs, Plan plan)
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
            nominal, headerBytes, token, checkpoint, limitMs, plan);
    }

    private static Decoded ReadOutput(MediaCodec codec, MediaExtractor extractor, ContainerKind? container, long expectedMs,
        NominalAudioProfile nominal, int headerBytes, CancellationToken token, Action? checkpoint, int? limitMs, Plan plan)
    {
        using var info = new MediaCodec.BufferInfo();
        var stalled = Stopwatch.StartNew();
        var inputDone = false;
        long audioBytes = 0;
        var firstPacket = true;
        var thermal = Stopwatch.StartNew();
        PcmReaders? readers = null;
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
                    if (readers != null && (newRate != rate || newChannels != channels))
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
                            readers ??= new PcmReaders(plan, rate, channels, checkpoint is not null, limitMs);
                            Feed(readers, buffer.GetDirectBufferAddress() + info.Offset, info.Size, encoding, ref scratch);
                        }
                    }
                    finally { codec.ReleaseOutputBuffer(output, false); }
                    var ended = info.Flags.HasFlag(MediaCodecBufferFlags.EndOfStream);
                    var prefixComplete = readers is not null && limitMs is { } limit && (readers.DecodedMilliseconds >= limit || readers.IsAtLimit);
                    if (ended || prefixComplete || readers?.IsFull == true)
                    {
                        if (readers is null) throw new InvalidDataException("Empty audio track.");
                        var duration = (long)Math.Round(readers.DecodedMilliseconds);
                        if (ended && limitMs is null) AnalysisTuning.CheckDuration(container, expectedMs, duration);
                        return new(readers.Measure(audioBytes, nominal), checkpoint is null ? null : readers.TakeAnalyzer(), duration, readers.Spectrograms());
                    }
                    stalled.Restart();
                }
                else if (stalled.Elapsed > TimeSpan.FromSeconds(30)) throw new IOException("Decoder stalled.");
            }
        }
        finally { readers?.Dispose(); }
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

    private static unsafe void Feed(PcmReaders readers, nint address, int size, int encoding, ref float[] scratch)
    {
        if (encoding == (int)Encoding.PcmFloat && size % 4 == 0)
        {
            readers.Feed(new ReadOnlySpan<float>((void*)address, size / 4));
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
        readers.Feed(scratch.AsSpan(0, length));
    }

    /// <summary>
    /// Everything that reads the PCM of one pass.
    /// </summary>
    private sealed class PcmReaders : IDisposable
    {
        private readonly int _rate, _channels;
        private readonly List<NativeSpectrogram> _spectrograms = [];
        private NativeAnalyzer? _analyzer;
        private readonly long _mostFrames = long.MaxValue;
        private long _frames;

        internal PcmReaders(Plan plan, int rate, int channels, bool compare, int? limitMs)
        {
            // A comparison may run over its limit by a packet; a fragment is never longer than it may be.
            if (limitMs is { } most && plan.Measure == SoundMeasurements.None) _mostFrames = (long)most * rate / 1000;
            _rate = rate;
            _channels = channels;
            try
            {
                if (plan.Measure != SoundMeasurements.None)
                    _analyzer = new(rate, channels, compare, plan.Measure == SoundMeasurements.Transitions);
                foreach (var recipe in plan.Spectrograms) _spectrograms.Add(new(recipe, rate, channels));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal double DecodedMilliseconds => _frames * 1000d / _rate;

        internal bool IsAtLimit => _frames >= _mostFrames;

        /// <summary>
        /// Whether nobody needs more of the track. The measurements need all of it.
        /// </summary>
        internal bool IsFull => _analyzer is null && _spectrograms.All(s => s.IsFull);

        internal void Feed(ReadOnlySpan<float> pcm)
        {
            pcm = pcm[..(int)Math.Min(pcm.Length, _mostFrames == long.MaxValue ? pcm.Length : (_mostFrames - _frames) * _channels)];
            if (pcm.IsEmpty) return;
            _analyzer?.Feed(pcm);
            foreach (var spectrogram in _spectrograms) spectrogram.Feed(pcm);
            _frames += pcm.Length / _channels;
        }

        internal AudioMeasurements? Measure(long audioBytes, NominalAudioProfile nominal) => _analyzer is null ? null
            : _analyzer.Finish() with { Profile = AudioFileProfile.FromPackets(audioBytes, DecodedMilliseconds, nominal) };

        internal IReadOnlyList<Spectrogram> Spectrograms() => [.. _spectrograms.Select(s => s.Finish())];

        internal NativeAnalyzer? TakeAnalyzer()
        {
            var analyzer = _analyzer;
            _analyzer = null;
            return analyzer;
        }

        public void Dispose()
        {
            _analyzer?.Dispose();
            foreach (var spectrogram in _spectrograms) spectrogram.Dispose();
        }
    }
}
