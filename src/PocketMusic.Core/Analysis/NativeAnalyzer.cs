using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Owns the native measurement state for a single PCM stream on its decoding thread.
/// </summary>
internal sealed unsafe partial class NativeAnalyzer : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly int _channels;
    private readonly int _rate;
    private long _frames;

    internal NativeAnalyzer(int rate, int channels, bool compare = false, bool transitionsOnly = false) : base(true)
    {
        if (rate is < 8000 or > 384000 || channels is < 1 or > 8)
            throw new NotSupportedException("Unsupported PCM geometry.");
        SetHandle(transitionsOnly ? pm_transition_new((uint)rate, (uint)channels) :
            compare ? pm_comparison_new((uint)rate, (uint)channels) : pm_analyzer_new((uint)rate, (uint)channels));
        if (IsInvalid) throw new InvalidOperationException("The native analyzer could not start.");
        _channels = channels;
        _rate = rate;
    }

    internal void Feed(ReadOnlySpan<float> pcm)
    {
        if (pcm.Length % _channels != 0) throw new InvalidDataException("Incomplete PCM frame.");
        var frames = pcm.Length / _channels;
        fixed (float* samples = pcm)
            if (pm_feed(this, samples, (nuint)frames) != 0) throw new InvalidOperationException("Analyzer feed failed.");
        _frames += frames;
    }

    internal double DecodedMilliseconds => _frames * 1000d / _rate;

    internal AudioMeasurements Finish()
    {
        if (_frames == 0) throw new InvalidDataException("Empty PCM stream.");
        if (pm_finish(this, out var output) != 0 || output.Version != AnalysisTuning.ResultVersion
            || output.Length > 65536 || output.Histogram == null)
            throw new InvalidOperationException("Incomplete analyzer result.");
        var encoded = new ReadOnlySpan<byte>(output.Fingerprint, (int)output.Length);
        return new(double.IsFinite(output.Lufs) ? output.Lufs : null, output.Peak,
            double.IsFinite(output.BandHz) ? (int)Math.Round(output.BandHz) : null,
            encoded.IsEmpty ? null : System.Buffers.Text.Base64Url.EncodeToString(encoded),
            (long)Math.Round(DecodedMilliseconds),
            new ReadOnlySpan<uint>(output.Histogram, AnalysisTuning.HistogramBins).ToArray())
        {
            AnalyzerVersion = (int)output.Version, Channels = _channels, SampleRate = _rate,
            Transition = new(output.Key, output.Mode == 1, output.KeyConfidence,
                output.AudibleStartMs, output.AudibleEndMs, output.OutroStartMs),
        };
    }

    internal static CopyAlignment Compare(NativeAnalyzer current, NativeAnalyzer candidate)
    {
        if (pm_compare(current, candidate, out var output) != 0)
            throw new InvalidOperationException("Native comparison failed.");
        static int? Shift(int value) => value == int.MinValue ? null : value;
        static BandObservation Band(int hz, int confidence) => new(hz > 0 ? hz : null, (TranscodeConfidence)confidence);
        return new(Shift(output.Start), Shift(output.Middle), Shift(output.End), Shift(output.OffsetMs),
            output.Coverage, output.GapSeconds, output.StartCovered != 0, output.EndCovered != 0, output.Score,
            output.ExtraActiveSeconds, Band(output.CurrentBand, output.CurrentConfidence),
            Band(output.CandidateBand, output.CandidateConfidence));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Comparison
    {
        public int Start, Middle, End, OffsetMs;
        public double Coverage, GapSeconds, Score, ExtraActiveSeconds;
        public int StartCovered, EndCovered, CurrentBand, CandidateBand, CurrentConfidence, CandidateConfidence;
    }

    [LibraryImport("pmaudio")]
    private static partial nint pm_comparison_new(uint rate, uint channels);
    [LibraryImport("pmaudio")]
    private static partial int pm_compare(NativeAnalyzer current, NativeAnalyzer candidate, out Comparison output);

    protected override bool ReleaseHandle() => pm_free(handle) == 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Output
    {
        public uint Version;
        public double Lufs, Peak, BandHz;
        public byte* Fingerprint;
        public nuint Length;
        public uint* Histogram;
        public int Key, Mode;
        public double KeyConfidence;
        public long AudibleStartMs, AudibleEndMs, OutroStartMs;
    }

    [LibraryImport("pmaudio")]
    private static partial nint pm_transition_new(uint rate, uint channels);
    [LibraryImport("pmaudio")]
    private static partial nint pm_analyzer_new(uint rate, uint channels);
    [LibraryImport("pmaudio")]
    private static partial int pm_feed(NativeAnalyzer handle, float* pcm, nuint frames);
    [LibraryImport("pmaudio")]
    private static partial int pm_finish(NativeAnalyzer handle, out Output output);
    [LibraryImport("pmaudio")]
    private static partial int pm_free(nint handle);
}
