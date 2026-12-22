using PocketMusic.Core.Text;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Version labels supplied by the source or file tags.
/// </summary>
[Flags]
public enum CopyVersionLabels
{
    /// <summary>
    /// No version labels were found.
    /// </summary>
    None = 0,
    /// <summary>
    /// A live recording.
    /// </summary>
    Live = 1,
    /// <summary>
    /// A remix.
    /// </summary>
    Remix = 2,
    /// <summary>
    /// A cover by another performer.
    /// </summary>
    Cover = 4,
    /// <summary>
    /// An instrumental recording.
    /// </summary>
    Instrumental = 8,
    /// <summary>
    /// Audio with altered speed.
    /// </summary>
    SpedUp = 16,
    /// <summary>
    /// A radio edit.
    /// </summary>
    RadioEdit = 32,
    /// <summary>
    /// An extended version.
    /// </summary>
    Extended = 64,
    /// <summary>
    /// A remaster.
    /// </summary>
    Remaster = 128,
    /// <summary>
    /// An edition label relevant to master evidence.
    /// </summary>
    Edition = 256,
    /// <summary>
    /// The artist recorded the song again.
    /// </summary>
    Rerecording = 512,
    /// <summary>
    /// A clean, censored or edited version.
    /// </summary>
    Edited = 1024,
    /// <summary>
    /// Another mix or take.
    /// </summary>
    AlternateMix = 2048,
}

/// <summary>
/// The declared lyric content rating.
/// </summary>
public enum LyricsContentRating
{
    /// <summary>
    /// The rating is missing.
    /// </summary>
    Unknown,
    /// <summary>
    /// The source identifies the copy as clean.
    /// </summary>
    Clean,
    /// <summary>
    /// The source identifies the copy as explicit.
    /// </summary>
    Explicit,
}
/// <summary>
/// The provenance of a disc and track position.
/// </summary>
public enum PositionSource
{
    /// <summary>
    /// The position has no supporting evidence.
    /// </summary>
    Unverified,
    /// <summary>
    /// The position came from the release tracklist.
    /// </summary>
    ReleaseTracklist,
    /// <summary>
    /// The position came from file tags and needs tracklist corroboration.
    /// </summary>
    FileTags,
}
/// <summary>
/// Evidence that supports the same version.
/// </summary>
public enum CopyEvidence
{
    /// <summary>
    /// Both copies match a verified position on the same release.
    /// </summary>
    SameEdition,
    /// <summary>
    /// YouTube links the copies, the audio meets the content rule, and the whole track agrees.
    /// </summary>
    YouTubeCounterpart,
    /// <summary>
    /// Reliable recording and release-group IDs agree and the master checks pass.
    /// </summary>
    SameMaster,
}
/// <summary>
/// The outcome of local copy verification.
/// </summary>
public enum CopyDecision
{
    /// <summary>
    /// The copies satisfy the active verification rules.
    /// </summary>
    SameVersion,
    /// <summary>
    /// The owner must review the candidate.
    /// </summary>
    NeedsReview,
    /// <summary>
    /// The copy does not satisfy the recording or version rules.
    /// </summary>
    DifferentRecording,
}

/// <summary>
/// The rule that determined the verification outcome.
/// </summary>
public enum CopyReason
{
    /// <summary>
    /// Verification succeeded.
    /// </summary>
    None,
    /// <summary>
    /// Version labels disagree.
    /// </summary>
    VersionLabels,
    /// <summary>
    /// The duration difference exceeds the acceptance limit.
    /// </summary>
    Duration,
    /// <summary>
    /// The aligned audio fails the matching rules.
    /// </summary>
    Sound,
    /// <summary>
    /// Trusted recording IDs disagree.
    /// </summary>
    RecordingConflict,
    /// <summary>
    /// Trusted ISRCs disagree.
    /// </summary>
    IsrcConflict,
    /// <summary>
    /// Content ratings are missing or disagree.
    /// </summary>
    ContentRating,
    /// <summary>
    /// Channel layouts are missing, unsupported or different.
    /// </summary>
    ChannelLayout,
    /// <summary>
    /// The track is too short for automatic verification.
    /// </summary>
    ShortTrack,
    /// <summary>
    /// The linked clip and album copy fail the content rule.
    /// </summary>
    CounterpartContent,
    /// <summary>
    /// The candidate has a suspiciously lower cutoff.
    /// </summary>
    CandidateTranscode,
    /// <summary>
    /// No evidence class supports acceptance.
    /// </summary>
    EvidenceMissing,
    /// <summary>
    /// The supporting evidence class is gated by calibration.
    /// </summary>
    Calibration,
    /// <summary>
    /// The files could not be compared.
    /// </summary>
    Unavailable,
    /// <summary>
    /// The comparison of the whole track cannot decide: no single alignment, too little audio, a measurement that is missing, or a
    /// track too long to measure.
    /// </summary>
    Inconclusive,
}

/// <summary>
/// A disc and track position with its supporting evidence.
/// </summary>
/// <param name="Disc">
/// The one-based disc number.
/// </param>
/// <param name="Track">
/// The one-based track number.
/// </param>
/// <param name="Source">
/// The source of the position.
/// </param>
/// <param name="TracklistTitle">
/// The title at the position in the release tracklist.
/// </param>
/// <param name="TracklistDurationMs">
/// The tracklist duration in milliseconds.
/// </param>
public sealed record ReleasePosition(int Disc, int Track, PositionSource Source,
    string? TracklistTitle = null, long? TracklistDurationMs = null)
{
    internal bool Proves(string? title, long durationMs) => Disc > 0 && Track > 0 &&
        (Source == PositionSource.ReleaseTracklist || Source == PositionSource.FileTags
            && !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(TracklistTitle)
            && NameNormalizer.Normalize(title) == NameNormalizer.Normalize(TracklistTitle)
            && TracklistDurationMs is { } expected && Math.Abs(expected - durationMs) <= 2000);
}

/// <summary>
/// Local identity and edition facts relevant to copy verification.
/// </summary>
public sealed record CopyIdentity
{
    /// <summary>
    /// The file or source track title.
    /// </summary>
    public string? Title { get; init; }
    /// <summary>
    /// The available recording identifier.
    /// </summary>
    public string? RecordingId { get; init; }
    /// <summary>
    /// Whether the recording ID comes from trusted tags or identification.
    /// </summary>
    public bool ReliableRecordingId { get; init; }
    internal bool RecordingFactsConflict { get; init; }
    internal bool IsrcFactsConflict { get; init; }
    /// <summary>
    /// The available trusted ISRC.
    /// </summary>
    public string? Isrc { get; init; }
    /// <summary>
    /// The MusicBrainz release ID.
    /// </summary>
    public string? ReleaseId { get; init; }
    /// <summary>
    /// The MusicBrainz release group ID.
    /// </summary>
    public string? ReleaseGroupId { get; init; }
    /// <summary>
    /// The provider that supplies the release ID.
    /// </summary>
    public string? Source { get; init; }
    /// <summary>
    /// The release identifier assigned by the provider.
    /// </summary>
    public string? SourceReleaseId { get; init; }
    /// <summary>
    /// The position of this track in its edition.
    /// </summary>
    public ReleasePosition? Position { get; init; }
    /// <summary>
    /// The entry of the verified edition's tracklist the copy was queued for: a position from the copy's own tags counts only with it.
    /// </summary>
    internal ReleasePosition? Tracklist { get; init; }
    /// <summary>
    /// Version labels read from tags or supplied by the provider.
    /// </summary>
    public CopyVersionLabels Labels { get; init; }
    /// <summary>
    /// The mixes and takes the title and the album name («club mix», «take 2»), as <see cref="PocketMusic.Core.Search.Matching.RecordingMatcher.MixesOf"/>
    /// writes them: <see cref="CopyVersionLabels.AlternateMix"/> says only that there is one.
    /// </summary>
    public string? Mixes { get; init; }
    /// <summary>
    /// The declared content rating of the copy.
    /// </summary>
    public LyricsContentRating ContentRating { get; init; }
}

/// <summary>
/// Confidence in an observed transcode cutoff.
/// </summary>
public enum TranscodeConfidence
{
    /// <summary>
    /// There is no usable cutoff observation.
    /// </summary>
    None,
    /// <summary>
    /// The cutoff is tentative.
    /// </summary>
    Low,
    /// <summary>
    /// The cutoff agrees across some aligned windows.
    /// </summary>
    Medium,
    /// <summary>
    /// A steep cutoff agrees across several aligned windows.
    /// </summary>
    High,
}

/// <summary>
/// An aligned-window cutoff observation.
/// </summary>
/// <param name="CutoffHz">
/// The estimated cutoff in hertz.
/// </param>
/// <param name="Confidence">
/// Confidence from cutoff agreement and steepness.
/// </param>
public sealed record BandObservation(int? CutoffHz, TranscodeConfidence Confidence)
{
    /// <summary>
    /// Checks whether a higher-band copy with same-version evidence confirms a high-confidence cutoff.
    /// </summary>
    /// <param name="verifiedCopy">
    /// The band observation for the higher-quality copy.
    /// </param>
    /// <param name="verified">
    /// The comparison verdict and its evidence.
    /// </param>
    public bool BelowTarget(BandObservation verifiedCopy, CopyVerification verified) =>
        Confidence == TranscodeConfidence.High && (verified.Decision == CopyDecision.SameVersion
            || verified is { Decision: CopyDecision.NeedsReview, Reason: CopyReason.Calibration, Evidence: not null })
        && verifiedCopy.CutoffHz - CutoffHz >= 2000;

    internal string ConfidenceName => Confidence.ToString().ToLowerInvariant();

    internal BandObservation ForProfile(AudioFileProfile? profile, int? rate)
    {
        if (profile is null || !AnalysisTuning.SuspectedUpscale(CutoffHz, profile.Nominal.Codec,
            profile.EffectiveBitrateKbps, rate))
            return this with { Confidence = CutoffHz is null ? TranscodeConfidence.None : TranscodeConfidence.Low };
        return this;
    }
}

/// <summary>
/// Measurements of how two copies align.
/// </summary>
/// <param name="StartShift">
/// The opening window shift in fingerprint items.
/// </param>
/// <param name="MiddleShift">
/// The middle window shift in fingerprint items.
/// </param>
/// <param name="EndShift">
/// The closing window shift in fingerprint items.
/// </param>
/// <param name="OffsetMs">
/// The signed candidate offset in milliseconds.
/// </param>
/// <param name="Coverage">
/// The fraction of the shorter copy's active audio that matches.
/// </param>
/// <param name="LongestGapSeconds">
/// The longest internal mismatch in seconds.
/// </param>
/// <param name="StartCovered">
/// Whether the first five active seconds are covered.
/// </param>
/// <param name="EndCovered">
/// Whether the last five active seconds are covered.
/// </param>
/// <param name="Score">
/// The mean fingerprint bit error.
/// </param>
/// <param name="ExtraActiveSeconds">
/// Active audio in the longer copy beyond the aligned interval.
/// </param>
/// <param name="CurrentBand">
/// The cutoff observation for the current file.
/// </param>
/// <param name="CandidateBand">
/// The cutoff observation for the candidate.
/// </param>
public sealed record CopyAlignment(int? StartShift, int? MiddleShift, int? EndShift, int? OffsetMs,
    double Coverage, double LongestGapSeconds, bool StartCovered, bool EndCovered, double Score,
    double ExtraActiveSeconds, BandObservation CurrentBand, BandObservation CandidateBand)
{
    /// <summary>
    /// How the copies agree over the whole track at one fixed alignment, or <see langword="null"/> when it was not measured.
    /// </summary>
    public WholeTrack? Whole { get; init; }

    private int[] KnownShifts => [.. new[] { StartShift, MiddleShift, EndShift }.OfType<int>()];

    /// <summary>
    /// Whether all three windows were found at one shift.
    /// </summary>
    internal bool WindowsAgree => KnownShifts is { Length: 3 } shifts && shifts.Max() - shifts.Min() <= 2;

    /// <summary>
    /// Whether two windows were found at different shifts. A window that was not found, or whose place is ambiguous, says nothing.
    /// </summary>
    internal bool WindowsContradict => KnownShifts is { Length: >= 2 } shifts && shifts.Max() - shifts.Min() > 2;

    /// <summary>
    /// Whether at least two windows share a shift, so that the coverage and the gaps were measured where the copies belong.
    /// </summary>
    internal bool IsAligned => KnownShifts.Length >= 2 && !WindowsContradict;
}

/// <summary>
/// The decision, its reason, and any supporting evidence.
/// </summary>
/// <param name="Decision">
/// The verdict for the candidate.
/// </param>
/// <param name="Reason">
/// The rule that determined the verdict.
/// </param>
/// <param name="Evidence">
/// The available proof class.
/// </param>
public sealed record CopyVerification(CopyDecision Decision, CopyReason Reason, CopyEvidence? Evidence = null)
{
    /// <summary>
    /// The verification rule version used for this verdict.
    /// </summary>
    public int VerifierVersion => CopyVerdict.VerifierVersion;
}

internal sealed record CopyCalibration(bool Passed, bool SameEdition, bool YouTubeCounterpart, bool SameMaster)
{
    // No class may confirm a copy by itself: on recordings kept aside from the tuning the limits of version 3 accepted 264 of 329 true
    // copies, but also 4 of 1647 edits (a quarter of a second muted in a near-silent pause, two of these; peaks clipped by 3 dB; a treble and bass
    // lift of a recording with almost neither). A class is enabled only after a run of the current version on other recordings accepts no edit.
    internal static CopyCalibration Shipped { get; } = new(false, false, false, false);

    internal bool Accepts(CopyEvidence evidence) => evidence switch
    {
        CopyEvidence.SameEdition => SameEdition,
        CopyEvidence.YouTubeCounterpart => YouTubeCounterpart,
        CopyEvidence.SameMaster => SameMaster,
        _ => false,
    };

    internal static CopyCalibration FromRun(int falseAccepts, double edition, double counterpart, double master) =>
        new(falseAccepts == 0, edition >= 0.8, counterpart >= 0.8, master >= 0.8);
}

/// <summary>
/// Combines local identity, audio measurements and calibration into a single verdict.
/// </summary>
public static class CopyVerdict
{
    /// <summary>
    /// The version of the comparison and verdict rules.
    /// </summary>
    public const int VerifierVersion = 4;
    /// <summary>
    /// Whether the shipped thresholds passed the calibration gate.
    /// </summary>
    public static bool CalibrationPassed => CopyCalibration.Shipped.Passed;
    internal const double MasterScore = 4;

    /// <summary>
    /// Evaluates a measured pair with the shipped rule and calibration settings.
    /// </summary>
    /// <param name="copies">
    /// The two measurements and their alignment.
    /// </param>
    /// <param name="current">
    /// Trusted facts about the installed file.
    /// </param>
    /// <param name="candidate">
    /// Trusted facts about the candidate.
    /// </param>
    /// <param name="youtubeCounterpart">
    /// Whether YouTube links this clip and album track.
    /// </param>
    public static CopyVerification Verdict(ComparedCopies copies, CopyIdentity current, CopyIdentity candidate,
        bool youtubeCounterpart = false) => Verdict(copies, current, candidate, youtubeCounterpart, CopyCalibration.Shipped);

    internal static CopyVerification Verdict(ComparedCopies copies, CopyIdentity current, CopyIdentity candidate,
        bool youtubeCounterpart, CopyCalibration calibration, bool chosen = false, WholeTrackGate? gate = null)
    {
        gate ??= WholeTrackGate.Shipped;
        var a = copies.Current;
        var b = copies.Candidate;
        var audio = copies.Alignment;
        long durationDelta = Math.Abs(a.DurationMs - b.DurationMs);
        if (((current.Labels ^ candidate.Labels) & ~CopyVersionLabels.Edition) != 0) return Reject(CopyReason.VersionLabels);
        if (!youtubeCounterpart && durationDelta > 3000) return Reject(CopyReason.Duration);
        // Only measured audio says that the copies differ. Windows that were not found or fit in several places leave the question open.
        if (!youtubeCounterpart && (audio.WindowsContradict
            || audio.IsAligned && !(audio is { Coverage: >= 0.90, LongestGapSeconds: <= 3, StartCovered: true, EndCovered: true })
                && !(chosen && WholeTrackGate.OtherCut.Check(copies) is null)))
            return Reject(CopyReason.Sound);
        var mixes = CompareMixes(current.Mixes, candidate.Mixes);
        if (mixes == CopyDecision.DifferentRecording) return Reject(CopyReason.VersionLabels);
        if (mixes == CopyDecision.NeedsReview) return Review(CopyReason.VersionLabels);

        if (current.IsrcFactsConflict || candidate.IsrcFactsConflict || IsrcsConflict(current.Isrc, candidate.Isrc)) return Review(CopyReason.IsrcConflict);
        var otherRecording = current.ReliableRecordingId && candidate.ReliableRecordingId && Conflicts(current.RecordingId, candidate.RecordingId);
        if (current.RecordingFactsConflict || candidate.RecordingFactsConflict || !youtubeCounterpart && otherRecording)
            return Review(CopyReason.RecordingConflict);
        // Only a contradiction is asked about, not a rating nobody knows: a clean edit changes the sound of its words, which the
        // comparison of the whole track below finds.
        var unrated = current.ContentRating == LyricsContentRating.Unknown || candidate.ContentRating == LyricsContentRating.Unknown;
        if (!unrated && current.ContentRating != candidate.ContentRating)
            return Review(CopyReason.ContentRating);
        if (a.Channels is null || a.Channels is < 1 or > 2 || a.Channels != b.Channels)
            return Review(CopyReason.ChannelLayout);
        if (!chosen && Math.Min(a.DurationMs, b.DurationMs) < 60000) return Review(CopyReason.ShortTrack);
        if (!youtubeCounterpart && durationDelta > 2000) return Review(CopyReason.Duration);
        if (!youtubeCounterpart && !audio.WindowsAgree) return Review(CopyReason.Inconclusive);
        if (youtubeCounterpart && (!audio.WindowsAgree || audio.Coverage < 0.95
            || audio.LongestGapSeconds > 1 || audio.ExtraActiveSeconds > 60))
            return Review(CopyReason.CounterpartContent);

        var currentBand = audio.CurrentBand.ForProfile(a.Profile, a.SampleRate);
        var candidateBand = audio.CandidateBand.ForProfile(b.Profile, b.SampleRate);
        if (candidateBand.Confidence >= TranscodeConfidence.Medium && currentBand.CutoffHz > candidateBand.CutoffHz)
            return Review(CopyReason.CandidateTranscode);

        // Nobody chose this copy: its sound must agree with the file over the whole track, whatever the evidence says.
        if (!chosen && gate.Check(copies) is { } difference)
            return Review(difference);

        var evidence = new List<CopyEvidence>(3);
        if (youtubeCounterpart) evidence.Add(CopyEvidence.YouTubeCounterpart);
        // A clip may differ in its length, its edges and its recording ID only as a clip: where it did, no other class vouches for it.
        var ordinary = !otherRecording && durationDelta <= 2000 && audio is { WindowsAgree: true, StartCovered: true, EndCovered: true };
        if (ordinary && SameEdition(current, candidate, a.DurationMs, b.DurationMs)) evidence.Add(CopyEvidence.SameEdition);
        if (ordinary && current.ReliableRecordingId && candidate.ReliableRecordingId
            && Same(current.RecordingId, candidate.RecordingId) && Same(current.ReleaseGroupId, candidate.ReleaseGroupId)
            && ((current.Labels | candidate.Labels) & (CopyVersionLabels.Remaster | CopyVersionLabels.Edition)) == 0
            && durationDelta <= 1000 && a.LoudnessLufs is { } al && b.LoudnessLufs is { } bl
            && Math.Abs(al - bl) <= 1 && audio.Score < MasterScore)
            evidence.Add(CopyEvidence.SameMaster);

        foreach (var proof in evidence)
            if (calibration.Passed && calibration.Accepts(proof))
                return new(CopyDecision.SameVersion, CopyReason.None, proof);
        if (chosen) return new(CopyDecision.SameVersion, CopyReason.None);
        return evidence.Count == 0 ? Review(CopyReason.EvidenceMissing)
            : new(CopyDecision.NeedsReview, CopyReason.Calibration, evidence[0]);
    }

    // Two copies that name different mixes or takes are different; one that names more than the other is asked about.
    private static CopyDecision CompareMixes(string? a, string? b)
    {
        var (first, second) = ((a ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries), (b ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries));
        var shared = first.Intersect(second, StringComparer.Ordinal).Count();
        return shared == first.Length && shared == second.Length ? CopyDecision.SameVersion
            : shared == first.Length || shared == second.Length ? CopyDecision.NeedsReview : CopyDecision.DifferentRecording;
    }

    private static bool SameEdition(CopyIdentity a, CopyIdentity b, long currentMs, long candidateMs) =>
        (Same(a.ReleaseId, b.ReleaseId) || Same(a.Source, b.Source) && !string.IsNullOrWhiteSpace(a.SourceReleaseId)
            && string.Equals(a.SourceReleaseId, b.SourceReleaseId, StringComparison.Ordinal))
        && a.Position is { } ap && b.Position is { } bp && ap.Disc == bp.Disc && ap.Track == bp.Track
        && ap.Proves(a.Title, currentMs) && bp.Proves(b.Title, candidateMs);

    private static CopyVerification Reject(CopyReason reason) => new(CopyDecision.DifferentRecording, reason);
    private static CopyVerification Review(CopyReason reason) => new(CopyDecision.NeedsReview, reason);
    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) &&
        string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
    internal static bool IsrcsConflict(string? a, string? b) =>
        Conflicts(NormalizeIsrc(a), NormalizeIsrc(b));

    private static string? NormalizeIsrc(string? value) =>
        value?.Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);

    internal static bool Conflicts(string? a, string? b) => !string.IsNullOrWhiteSpace(a) &&
        !string.IsNullOrWhiteSpace(b) && !Same(a, b);
}
