namespace PocketMusic.Core.Analysis;

/// <summary>
/// Checks of the whole track that say nothing of a pair. Every other check needs its measurement.
/// </summary>
[Flags]
public enum WholeTrackChecks
{
    /// <summary>
    /// Every check applies.
    /// </summary>
    None = 0,

    /// <summary>
    /// Neither copy has a side signal: there is no side to correlate or to weigh against the mid.
    /// </summary>
    Side = 1,

    /// <summary>
    /// Neither copy has enough windows with a strong side.
    /// </summary>
    WideSide = 2,

    /// <summary>
    /// Both files are mono: there is no stereo image or balance.
    /// </summary>
    Stereo = 4,

    /// <summary>
    /// No section of the track has a band with a strong side in either copy.
    /// </summary>
    SectionSide = 8,
}

/// <summary>
/// How two copies agree over the whole track at one fixed alignment found within two seconds: the fingerprint, the low-band
/// waveform, the level, the long-term spectrum and the stereo image, with every active second of both sides accounted for.
/// </summary>
/// <remarks>
/// What could not be measured is <see langword="null"/> or not a finite number, and never passes a check unless <see cref="Inapplicable"/>
/// says that the check means nothing for this pair.
/// </remarks>
public sealed record WholeTrack
{
    /// <summary>
    /// The checks that do not apply to this pair.
    /// </summary>
    public WholeTrackChecks Inapplicable { get; init; }

    /// <summary>
    /// The delay of the candidate against the current file in milliseconds, or <see langword="null"/> when no single alignment
    /// within the bound was found.
    /// </summary>
    public double? OffsetMs { get; init; }

    /// <summary>
    /// How much better the chosen fingerprint shift agrees than any other shift within the bound (0 to 1).
    /// </summary>
    public double OffsetMargin { get; init; }

    /// <summary>
    /// The waveform correlation at the chosen offset.
    /// </summary>
    public double OffsetCorrelation { get; init; }

    /// <summary>
    /// The largest difference of the local offsets at the start, the middle and the end from each other and from <see cref="OffsetMs"/>, in
    /// milliseconds, or <see langword="null"/> unless all three were measured reliably.
    /// </summary>
    public double? DriftMs { get; init; }

    /// <summary>
    /// The active audio of the current file in seconds.
    /// </summary>
    public double CurrentActiveSeconds { get; init; }

    /// <summary>
    /// The active audio of the candidate in seconds.
    /// </summary>
    public double CandidateActiveSeconds { get; init; }

    /// <summary>
    /// The active audio of the current file the candidate matches at the fixed offset, in seconds.
    /// </summary>
    public double AlignedSeconds { get; init; }

    /// <summary>
    /// The share of the current file's active audio the candidate matches.
    /// </summary>
    public double CurrentOverlap { get; init; }

    /// <summary>
    /// The share of the candidate's active audio the current file matches.
    /// </summary>
    public double CandidateOverlap { get; init; }

    /// <summary>
    /// The longest run of active audio on either side without a match, in seconds.
    /// </summary>
    public double MismatchSeconds { get; init; }

    /// <summary>
    /// The mean fingerprint bit agreement over the active audio of the side that agrees less (0 to 1): active audio the other copy does not
    /// have agrees in nothing.
    /// </summary>
    public double MeanAgreement { get; init; }

    /// <summary>
    /// The lowest agreement of the overlapping windows of 10 s of the track and of 10 s of active audio, and of the first and last five active
    /// seconds of each side.
    /// </summary>
    public double MinWindowAgreement { get; init; }

    /// <summary>
    /// The waveform correlation of the worst 150 ms of loud audio.
    /// </summary>
    public double WorstWave { get; init; }

    /// <summary>
    /// The level difference of the worst 150 ms of loud audio after the overall gain, in dB.
    /// </summary>
    public double WorstLevelDb { get; init; }

    /// <summary>
    /// The correlation of the side signals over the whole track, weighted by their energy, or <see langword="null"/> when neither
    /// copy has stereo content.
    /// </summary>
    public double? SideCorrelation { get; init; }

    /// <summary>
    /// The tenth percentile of the side correlation of the windows with a strong side, or <see langword="null"/> without them.
    /// </summary>
    public double? SideLow { get; init; }

    /// <summary>
    /// The spread of the 100 ms level differences after the overall gain (2.5th to 97.5th percentile), in dB.
    /// </summary>
    public double LevelSpreadDb { get; init; }

    /// <summary>
    /// The 2nd percentile of the change of the crest factor in loud audio (candidate minus current), in dB: a clipped or limited
    /// candidate lowers it.
    /// </summary>
    public double? CrestLowDb { get; init; }

    /// <summary>
    /// The 98th percentile of the change of the crest factor in loud audio (candidate minus current), in dB: a clipped or limited
    /// current file raises it.
    /// </summary>
    public double? CrestHighDb { get; init; }

    /// <summary>
    /// The largest deviation of a band's long-term level difference from the median difference, in dB.
    /// </summary>
    public double TiltDb { get; init; }

    /// <summary>
    /// The largest change of a band's side-to-mid ratio, in dB.
    /// </summary>
    public double StereoDb { get; init; }

    /// <summary>
    /// The largest change of a band's left-to-right balance, in dB.
    /// </summary>
    public double BalanceDb { get; init; }

    /// <summary>
    /// The change of the side's level against the mid over the whole track, in dB, or <see langword="null"/> when neither copy has
    /// stereo content.
    /// </summary>
    public double? SideChangeDb { get; init; }

    /// <summary>
    /// The largest change of a 3 s section's mid spectrum against the change over the whole track, in dB.
    /// </summary>
    public double SectionMidDb { get; init; }

    /// <summary>
    /// The largest change of a 3 s section's side spectrum against the change over the whole track, in dB.
    /// </summary>
    public double SectionSideDb { get; init; }

    /// <summary>
    /// What the highest peaks of the current file lose in the candidate after the overall gain, in dB: a clipped candidate lowers it.
    /// </summary>
    public double? PeakLowDb { get; init; }

    /// <summary>
    /// What the highest peaks of the candidate gain over the current file after the overall gain, in dB: a clipped current file raises it.
    /// </summary>
    public double? PeakHighDb { get; init; }
}

/// <summary>
/// The limits a pair must keep for the sound to count as the same master across the whole track, tuned on public recordings with
/// generated edits. They are necessary, not sufficient: edits that are nearly inaudible can pass them, see
/// <see cref="CopyCalibration.Shipped"/>. Raise the verifier version when they change.
/// </summary>
internal sealed record WholeTrackGate
{
    /// <summary>
    /// The limits the app ships with.
    /// </summary>
    internal static WholeTrackGate Shipped { get; } = new();

    /// <summary>
    /// The limits for a recording cut up to a second earlier or later, as a track of a continuous album is in another edition: the edges may
    /// carry sound the other copy does not have, everything between them is held to the shipped limits.
    /// </summary>
    internal static WholeTrackGate OtherCut { get; } = new() { Overlap = 0.99, MismatchSeconds = 1, MeanAgreement = 0.94, MinWindowAgreement = 0.85 };

    internal long DecodedMs { get; init; } = 60_000;
    internal double AlignedSeconds { get; init; } = 45;
    internal long DurationDeltaMs { get; init; } = 1000;
    internal double OffsetMargin { get; init; } = 0.05;
    internal double DriftMs { get; init; } = 0.5;
    internal double Overlap { get; init; } = 0.995;
    internal double MismatchSeconds { get; init; } = 0.19;
    internal double MeanAgreement { get; init; } = 0.95;
    internal double MinWindowAgreement { get; init; } = 0.94;
    internal double WorstWave { get; init; } = 0.95;
    internal double WorstLevelDb { get; init; } = 2;
    internal double SideCorrelation { get; init; } = 0.85;
    internal double SideLow { get; init; } = 0.7;
    internal double LevelSpreadDb { get; init; } = 0.75;
    internal double CrestDb { get; init; } = 1.5;
    internal double TiltDb { get; init; } = 0.75;
    internal double StereoDb { get; init; } = 3;
    internal double BalanceDb { get; init; } = 1.5;
    internal double LoudnessLu { get; init; } = 0.7;
    internal double SideChangeDb { get; init; } = 1.5;
    internal double SectionMidDb { get; init; } = 0.9;
    internal double SectionSideDb { get; init; } = 2.5;
    internal double PeakDb { get; init; } = 0.85;

    /// <summary>
    /// How far the highest peaks of both sides may shift the same way: the noise of an encoder moves them apart, clipping moves them together.
    /// </summary>
    internal double PeakShiftDb { get; init; } = 1;

    /// <summary>
    /// Checks a measured pair against the limits.
    /// </summary>
    /// <param name="copies">
    /// The measurements of both files and how they align.
    /// </param>
    /// <returns>
    /// <see langword="null"/> when the whole track agrees; <see cref="CopyReason.Inconclusive"/> when the measurement cannot decide
    /// (no single alignment, too little audio, a measurement that is needed and missing); <see cref="CopyReason.Sound"/> when it found a difference.
    /// </returns>
    internal CopyReason? Check(ComparedCopies copies)
    {
        var (a, b) = (copies.Current, copies.Candidate);
        // Positive comparisons only: no limit is kept by a value that is not a number.
        if (copies.Alignment.Whole is not { OffsetMs: { } offset } whole || !double.IsFinite(offset)
            || !double.IsFinite(whole.AlignedSeconds) || !double.IsFinite(whole.OffsetMargin)
            || !(Math.Min(a.DurationMs, b.DurationMs) >= DecodedMs) || !(whole.AlignedSeconds >= AlignedSeconds) || !(whole.OffsetMargin >= OffsetMargin))
            return CopyReason.Inconclusive;

        var mono = a.Channels == 1 && b.Channels == 1;
        if (whole.Inapplicable.HasFlag(WholeTrackChecks.Stereo) && !mono)
            return CopyReason.Inconclusive;

        var loudness = a.LoudnessLufs - b.LoudnessLufs;
        ReadOnlySpan<(double? Value, bool Kept, WholeTrackChecks Check)> checks =
        [
            (whole.DriftMs, whole.DriftMs <= DriftMs, default),
            (whole.CurrentOverlap, whole.CurrentOverlap >= Overlap, default),
            (whole.CandidateOverlap, whole.CandidateOverlap >= Overlap, default),
            (whole.MismatchSeconds, whole.MismatchSeconds <= MismatchSeconds, default),
            (whole.MeanAgreement, whole.MeanAgreement >= MeanAgreement, default),
            (whole.MinWindowAgreement, whole.MinWindowAgreement >= MinWindowAgreement, default),
            (whole.WorstWave, whole.WorstWave >= WorstWave, default),
            (whole.WorstLevelDb, whole.WorstLevelDb <= WorstLevelDb, default),
            (whole.SideCorrelation, whole.SideCorrelation >= SideCorrelation, WholeTrackChecks.Side),
            (whole.SideChangeDb, Within(whole.SideChangeDb, SideChangeDb), WholeTrackChecks.Side),
            (whole.SideLow, whole.SideLow >= SideLow, WholeTrackChecks.WideSide),
            (whole.LevelSpreadDb, whole.LevelSpreadDb <= LevelSpreadDb, default),
            (whole.CrestLowDb, whole.CrestLowDb >= -CrestDb, default),
            (whole.CrestHighDb, whole.CrestHighDb <= CrestDb, default),
            (whole.TiltDb, whole.TiltDb <= TiltDb, default),
            (whole.StereoDb, whole.StereoDb <= StereoDb, WholeTrackChecks.Stereo),
            (whole.BalanceDb, whole.BalanceDb <= BalanceDb, WholeTrackChecks.Stereo),
            (whole.SectionMidDb, whole.SectionMidDb <= SectionMidDb, default),
            (whole.SectionSideDb, whole.SectionSideDb <= SectionSideDb, WholeTrackChecks.SectionSide),
            (whole.PeakLowDb, whole.PeakLowDb >= -PeakDb, default),
            (whole.PeakHighDb, whole.PeakHighDb <= PeakDb, default),
            (whole.PeakLowDb + whole.PeakHighDb, Within(whole.PeakLowDb + whole.PeakHighDb, PeakShiftDb), default),
            (loudness, Within(loudness, LoudnessLu), default),
        ];
        var same = Math.Abs(a.DurationMs - b.DurationMs) <= DurationDeltaMs;
        foreach (var (value, kept, check) in checks)
        {
            if (value is { } measured && double.IsFinite(measured))
                same &= kept;
            else if (check == default || !whole.Inapplicable.HasFlag(check))
                return CopyReason.Inconclusive;
        }

        return same ? null : CopyReason.Sound;
    }

    private static bool Within(double? value, double limit) => value is { } measured && Math.Abs(measured) <= limit;
}
