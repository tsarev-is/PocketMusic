using System.Diagnostics;
using Android.Media;
using Microsoft.Extensions.Logging;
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
internal sealed class MediaCodecDecoder(AndroidPublishFileSystem files, DecodeGuard guard, ILogger<MediaCodecDecoder> logger) : IAudioAnalyzer, ICopyAudioAnalyzer, ISoundDecoder, IFragmentDecoder
{
    /// <inheritdoc />
    public AudioMeasurements Analyze(string path, CancellationToken token) =>
        Background(() => Decode("analysis", path, token).Measurements!);

    /// <inheritdoc />
    public AudioMeasurements AnalyzeTransitions(string path, CancellationToken token) =>
        Background(() => Decode("analysis", path, token, plan: new(SoundMeasurements.Transitions, [])).Measurements!);

    /// <inheritdoc />
    public SoundPass Decode(string path, IReadOnlyList<SpectrogramRecipe> inputs, SoundMeasurements measure, SoundWindows? windows, CancellationToken token) =>
        Background(() =>
        {
            var kind = measure == SoundMeasurements.None ? "sound" : "analysis";
            var parts = measure == SoundMeasurements.None && windows is not null ? DecodeWindows(kind, path, inputs, windows, token) : null;
            var decoded = parts ?? Decode(kind, path, token, plan: new(measure, inputs));
            return new SoundPass(decoded.Measurements, decoded.DurationMs, decoded.Spectrograms) { FrontEnd = decoded.FrontEnd, Windowed = parts is not null };
        });

    // Nothing is said of a file by a pass that jumps through it: whatever goes wrong there, the pass over the whole file decides.
    private Decoded? DecodeWindows(string kind, string path, IReadOnlyList<SpectrogramRecipe> inputs, SoundWindows windows, CancellationToken token)
    {
        try
        {
            return Decode(kind, path, token, plan: new(SoundMeasurements.None, inputs) { Windows = windows });
        }
        catch (Exception exception) when (exception is WindowsMissedException or Java.Lang.IllegalStateException or Java.Lang.IllegalArgumentException
            or InvalidDataException and not { InnerException: DecodeInterruptedException }
            or IOException and not (FileNotFoundException or DirectoryNotFoundException))
        {
            token.ThrowIfCancellationRequested();
            logger.LogInformation("The windows of a track could not be read ({ErrorType}); it is decoded whole.", exception.GetType().Name);
            return null;
        }
    }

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
                return new SoundPass(null, decoded.DurationMs, decoded.Spectrograms) { FrontEnd = decoded.FrontEnd };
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

    /// <inheritdoc />
    public ComparedCopies Compare(string current, string candidate, CopyComparison comparison, DecodedCopy? decoded, Action checkpoint, CancellationToken token) =>
        Compare(current, candidate, comparison, decoded, checkpoint, token, null);

    /// <inheritdoc />
    public ComparedCopies CompareOpening(string current, string candidate, Action checkpoint, CancellationToken token) =>
        Compare(current, candidate, CopyComparison.Alignment, null, checkpoint, token, 40000);

    /// <inheritdoc />
    public DecodedCopy Decode(string path, CopyComparison comparison, CancellationToken token) =>
        Background(() =>
        {
            // The quality is needed of a file of any length: one that is too long to compare is still measured to its end.
            var decoded = Decode("copy", path, token, plan: Plan.Measurements with { Comparison = comparison });
            return new DecodedCopy(decoded.Measurements!, decoded.Comparison, comparison);
        });

    private ComparedCopies Compare(string current, string candidate, CopyComparison comparison, DecodedCopy? decoded, Action checkpoint,
        CancellationToken token, int? limitMs) =>
        Background(() =>
        {
            // A held copy stops the comparison before either file is decoded.
            guard.ThrowIfHeld(current, candidate);
            if (decoded?.Stream is { OverBudget: true }) throw new CopyTooLongException();
            var plan = Plan.Measurements with { Comparison = comparison, StopsOverBudget = true };
            var first = Decode("copy", current, token, checkpoint, limitMs, plan);
            using var a = first.Comparison;
            var second = decoded?.Stream is null ? Decode("copy", candidate, token, checkpoint, limitMs, plan) : null;
            using var b = second?.Comparison;
            checkpoint();
            return new ComparedCopies(first.Measurements!, second?.Measurements ?? decoded!.Measurements,
                NativeAnalyzer.Compare(a!, b ?? decoded!.Stream!, checkpoint));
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

    private sealed record Decoded(AudioMeasurements? Measurements, NativeAnalyzer? Comparison, long DurationMs, IReadOnlyList<Spectrogram> Spectrograms, TimeSpan FrontEnd);

    /// <summary>
    /// What a pass makes of the PCM.
    /// </summary>
    private sealed record Plan(SoundMeasurements Measure, IReadOnlyList<SpectrogramRecipe> Spectrograms)
    {
        public static readonly Plan Measurements = new(SoundMeasurements.Full, []);

        /// <summary>
        /// The only parts to decode.
        /// </summary>
        public SoundWindows? Windows { get; init; }

        /// <summary>
        /// What a comparison of the decoded stream will measure, or <see langword="null"/> when there is none.
        /// </summary>
        public CopyComparison? Comparison { get; init; }

        /// <summary>
        /// Whether a stream that no longer fits a comparison ends the pass.
        /// </summary>
        public bool StopsOverBudget { get; init; }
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
            var declared = format.GetInteger(MediaFormat.KeyBitRate, 0);
            var nominal = new NominalAudioProfile(sniff.Codec, declared > 0 ? (int)Math.Round(declared / 1000d) : null, mode);
            if (mime == "audio/raw")
            {
                using var samples = new RawPcmStream(extractor, format, token);
                return ReadOutput(samples, sniff.Container, DeclaredMs(format), nominal, token, checkpoint, limitMs, plan);
            }
            using var codecs = new MediaCodecList(MediaCodecListKind.RegularCodecs);
            var name = codecs.FindDecoderForFormat(format) ?? throw new NotSupportedException();
            using var codec = MediaCodec.CreateByCodecName(name) ?? throw new IOException("Decoder unavailable.");
            try { return DecodeWithCodec(codec, extractor, format, index, sniff, nominal, headerBytes, token, checkpoint, limitMs, plan); }
            finally { codec.Release(); }
        }
        throw new InvalidDataException("No audio track.");
    }

    private static Decoded DecodeWithCodec(MediaCodec codec, MediaExtractor extractor, MediaFormat format,
        int index, SniffResult sniff, NominalAudioProfile nominal, int headerBytes,
        CancellationToken token, Action? checkpoint, int? limitMs, Plan plan)
    {
        // Compressed streams can preserve peak headroom on decoders that support floating-point output.
        format.SetInteger(MediaFormat.KeyPcmEncoding, (int)Encoding.PcmFloat);
        try
        {
            codec.Configure(format, null, null, 0);
        }
        catch (Exception ex) when (ex is (MediaCodec.CodecException { IsRecoverable: false, IsTransient: false, ErrorCode: not (MediaCodecErrorCode.InsufficientResource or MediaCodecErrorCode.Reclaimed) } or Java.Lang.IllegalArgumentException))
        {
            codec.Reset();
            using var original = extractor.GetTrackFormat(index);
            codec.Configure(original, null, null, 0);
        }
        codec.Start();
        // Release works from both the executing and error states. Stop can mask a fatal decode error.
        // The MP3 extractor takes the place of a time from a table of a hundred entries, up to a second off, and does not say so.
        using var stream = new CodecPcmStream(codec, extractor, seekable: sniff.Container != ContainerKind.Mp3, headerBytes, token);
        return ReadOutput(stream, sniff.Container, DeclaredMs(format), nominal, token, checkpoint, limitMs, plan);
    }

    private static long DeclaredMs(MediaFormat format) => format.GetLong(MediaFormat.KeyDuration, 0) / 1000;

    private static Decoded ReadOutput(PcmStream stream, ContainerKind? container, long expectedMs,
        NominalAudioProfile nominal, CancellationToken token, Action? checkpoint, int? limitMs, Plan plan)
    {
        if (plan.Windows is { } windows)
        {
            var (inputs, frontEnd) = WindowedDecode.Run(stream, windows, token) ?? throw new WindowsMissedException();
            return new(null, null, windows.DurationMs, inputs, frontEnd);
        }

        var thermal = Stopwatch.StartNew();
        PcmReaders? readers = null;
        PcmSink feed = (_, pcm) => (readers ??= new PcmReaders(plan, stream.Rate, stream.Channels, limitMs)).Feed(pcm);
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
                var ended = !stream.Read(feed);
                if (plan.StopsOverBudget && readers?.OverBudget == true) throw new CopyTooLongException();
                var prefixComplete = readers is not null && limitMs is { } limit && (readers.DecodedMilliseconds >= limit || readers.IsAtLimit);
                if (!ended && !prefixComplete && readers?.IsFull != true) continue;
                if (readers is null) throw new InvalidDataException("Empty audio track.");
                var duration = (long)Math.Round(readers.DecodedMilliseconds);
                if (ended && limitMs is null) AnalysisTuning.CheckDuration(container, expectedMs, duration);
                var measurements = readers.Measure(stream.AudioBytes, nominal);
                var spectrograms = readers.Spectrograms();
                return new(measurements, plan.Comparison is null ? null : readers.TakeAnalyzer(), duration, spectrograms, readers.FrontEnd);
            }
        }
        finally { readers?.Dispose(); }
    }

    /// <summary>
    /// The stream does not give the windows of the models; the file is decoded whole instead.
    /// </summary>
    private sealed class WindowsMissedException() : Exception("The windows could not be read.");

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

        internal PcmReaders(Plan plan, int rate, int channels, int? limitMs)
        {
            // A comparison may run over its limit by a packet; a fragment is never longer than it may be.
            if (limitMs is { } most && plan.Measure == SoundMeasurements.None) _mostFrames = (long)most * rate / 1000;
            _rate = rate;
            _channels = channels;
            try
            {
                if (plan.Measure != SoundMeasurements.None)
                    _analyzer = new(rate, channels, plan.Comparison, plan.Measure == SoundMeasurements.Transitions);
                foreach (var recipe in plan.Spectrograms) _spectrograms.Add(new(recipe, rate, channels));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal double DecodedMilliseconds => _frames * 1000d / _rate;

        /// <summary>
        /// The time the spectrograms took.
        /// </summary>
        internal TimeSpan FrontEnd { get; private set; }

        internal bool OverBudget => _analyzer?.OverBudget == true;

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
            var clock = Stopwatch.GetTimestamp();
            foreach (var spectrogram in _spectrograms) spectrogram.Feed(pcm);
            FrontEnd += Stopwatch.GetElapsedTime(clock);
            _frames += pcm.Length / _channels;
        }

        internal AudioMeasurements? Measure(long audioBytes, NominalAudioProfile nominal) => _analyzer is null ? null
            : _analyzer.Finish() with { Profile = AudioFileProfile.FromPackets(audioBytes, DecodedMilliseconds, nominal) };

        internal IReadOnlyList<Spectrogram> Spectrograms()
        {
            var clock = Stopwatch.GetTimestamp();
            IReadOnlyList<Spectrogram> made = [.. _spectrograms.Select(s => s.Finish())];
            FrontEnd += Stopwatch.GetElapsedTime(clock);
            return made;
        }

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
