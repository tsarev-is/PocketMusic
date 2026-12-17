using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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

    internal NativeAnalyzer(int rate, int channels, CopyComparison? comparison = null, bool transitionsOnly = false) : base(true)
    {
        if (rate is < 8000 or > 384000 || channels is < 1 or > 8)
            throw new NotSupportedException("Unsupported PCM geometry.");
        SetHandle(transitionsOnly ? pm_transition_new((uint)rate, (uint)channels) :
            comparison is { } kind ? pm_comparison_new((uint)rate, (uint)channels, kind == CopyComparison.WholeTrack ? 1 : 0)
                : pm_analyzer_new((uint)rate, (uint)channels));
        if (IsInvalid) throw new InvalidOperationException("The native analyzer could not start.");
        _channels = channels;
        _rate = rate;
    }

    /// <summary>
    /// Whether the stream no longer fits what a comparison may take: it is measured further but cannot be compared.
    /// </summary>
    internal bool OverBudget { get; private set; }

    internal void Feed(ReadOnlySpan<float> pcm)
    {
        if (pcm.Length % _channels != 0) throw new InvalidDataException("Incomplete PCM frame.");
        var frames = pcm.Length / _channels;
        fixed (float* samples = pcm)
        {
            var code = pm_feed(this, samples, (nuint)frames);
            if (code < 0) throw new InvalidOperationException("Analyzer feed failed.");
            OverBudget = code > 0;
        }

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

    /// <summary>
    /// Compares two finished streams.
    /// </summary>
    /// <param name="current">
    /// The file of the library.
    /// </param>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <param name="checkpoint">
    /// Called all through the native work; what it throws stops the comparison and leaves this method.
    /// </param>
    /// <returns>
    /// How the streams align. A stream over the budget gives no alignment.
    /// </returns>
    internal static CopyAlignment Compare(NativeAnalyzer current, NativeAnalyzer candidate, Action? checkpoint = null)
    {
        var asked = new Checkpoint(checkpoint);
        var context = GCHandle.Alloc(asked);
        Comparison output;
        int code;
        try
        {
            code = pm_compare(current, candidate, checkpoint is null ? null : &Ask, GCHandle.ToIntPtr(context), out output);
        }
        finally
        {
            context.Free();
        }

        asked.Stopped?.Throw();
        if (code != 0)
            throw new InvalidOperationException("Native comparison failed.");
        static int? Shift(int value) => value == int.MinValue ? null : value;
        static BandObservation Band(int hz, int confidence) => new(hz > 0 ? hz : null, (TranscodeConfidence)confidence);
        static double? Finite(double value) => double.IsFinite(value) ? value : null;
        var whole = output.Whole;
        return new(Shift(output.Start), Shift(output.Middle), Shift(output.End), Shift(output.OffsetMs),
            output.Coverage, output.GapSeconds, output.StartCovered != 0, output.EndCovered != 0, output.Score,
            output.ExtraActiveSeconds, Band(output.CurrentBand, output.CurrentConfidence),
            Band(output.CandidateBand, output.CandidateConfidence))
        {
            // A comparison without the waveforms of the whole track measured nothing of it.
            Whole = double.IsNaN(whole.OffsetMargin) ? null : new()
            {
                OffsetMs = Finite(whole.OffsetMs), OffsetMargin = whole.OffsetMargin, OffsetCorrelation = whole.OffsetCorrelation,
                DriftMs = Finite(whole.DriftMs), CurrentActiveSeconds = whole.CurrentActiveSeconds,
                CandidateActiveSeconds = whole.CandidateActiveSeconds, AlignedSeconds = whole.AlignedSeconds,
                CurrentOverlap = whole.CurrentOverlap, CandidateOverlap = whole.CandidateOverlap, MismatchSeconds = whole.MismatchSeconds,
                MeanAgreement = whole.MeanAgreement, MinWindowAgreement = whole.MinWindowAgreement, WorstWave = whole.WorstWave,
                WorstLevelDb = whole.WorstLevelDb, SideCorrelation = Finite(whole.SideCorrelation), SideLow = Finite(whole.SideLow),
                LevelSpreadDb = whole.LevelSpreadDb, CrestLowDb = Finite(whole.CrestLowDb), CrestHighDb = Finite(whole.CrestHighDb),
                TiltDb = whole.TiltDb, StereoDb = whole.StereoDb, BalanceDb = whole.BalanceDb, SideChangeDb = Finite(whole.SideChangeDb),
                SectionMidDb = whole.SectionMidDb, SectionSideDb = whole.SectionSideDb,
                PeakLowDb = Finite(whole.PeakLowDb), PeakHighDb = Finite(whole.PeakHighDb),
                Inapplicable = (WholeTrackChecks)whole.Inapplicable,
            },
        };
    }

    private sealed class Checkpoint(Action? check)
    {
        internal ExceptionDispatchInfo? Stopped { get; private set; }

        internal int Check()
        {
            try
            {
                check?.Invoke();
                return 0;
            }
            catch (Exception exception)
            {
                // No exception may cross the native frames: the comparison returns first.
                Stopped = ExceptionDispatchInfo.Capture(exception);
                return 1;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Ask(nint context) => GCHandle.FromIntPtr(context).Target is Checkpoint asked ? asked.Check() : 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Comparison
    {
        public int Start, Middle, End, OffsetMs;
        public double Coverage, GapSeconds, Score, ExtraActiveSeconds;
        public int StartCovered, EndCovered, CurrentBand, CandidateBand, CurrentConfidence, CandidateConfidence;
        public WholeOutput Whole;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WholeOutput
    {
        public double OffsetMs, OffsetMargin, OffsetCorrelation, DriftMs, CurrentActiveSeconds, CandidateActiveSeconds, AlignedSeconds,
            CurrentOverlap, CandidateOverlap, MismatchSeconds, MeanAgreement, MinWindowAgreement, WorstWave, WorstLevelDb, SideCorrelation,
            SideLow, LevelSpreadDb, CrestLowDb, CrestHighDb, TiltDb, StereoDb, BalanceDb,
            SideChangeDb, SectionMidDb, SectionSideDb, PeakLowDb, PeakHighDb;
        public int Inapplicable;
    }

    [LibraryImport("pmaudio")]
    private static partial nint pm_comparison_new(uint rate, uint channels, int whole);
    [LibraryImport("pmaudio")]
    private static partial int pm_compare(NativeAnalyzer current, NativeAnalyzer candidate, delegate* unmanaged[Cdecl]<nint, int> checkpoint,
        nint context, out Comparison output);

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
