using PocketMusic.Core.Analysis;

namespace PocketMusic.Tests.Analysis;

public sealed class CopyVerdictTests
{
    internal static readonly CopyCalibration AllProofs = new(true, true, true, true);
    // The whole track of two transcodes of one master, as the native comparison measures it.
    internal static readonly WholeTrack Whole = new()
    {
        OffsetMs = 0, OffsetMargin = 0.3, OffsetCorrelation = 0.99, DriftMs = 0, CurrentActiveSeconds = 80, CandidateActiveSeconds = 80,
        AlignedSeconds = 80, CurrentOverlap = 1, CandidateOverlap = 1, MismatchSeconds = 0, MeanAgreement = 0.98, MinWindowAgreement = 0.96,
        WorstWave = 0.99, WorstLevelDb = 0.2, SideCorrelation = 0.99, SideLow = 0.95, LevelSpreadDb = 0.2, CrestLowDb = -0.2, CrestHighDb = 0.2, TiltDb = 0.2,
        StereoDb = 0.3, BalanceDb = 0.1, SideChangeDb = 0.1, SectionMidDb = 0.2, SectionSideDb = 0.3, PeakLowDb = -0.2, PeakHighDb = 0.1,
    };
    internal static readonly CopyAlignment Agreement = new(0, 0, 0, 0, 1, 0, true, true, 1, 0,
        new(20000, TranscodeConfidence.Low), new(20000, TranscodeConfidence.Low)) { Whole = Whole };
    internal static readonly CopyIdentity Track = new() { Title = "Fixture", ContentRating = LyricsContentRating.Clean };
    internal static readonly CopyIdentity Edition = Track with { Source = "youtube", SourceReleaseId = "album",
        Position = new(1, 5, PositionSource.ReleaseTracklist) };
    internal static readonly CopyIdentity Master = Track with { RecordingId = "recording", ReliableRecordingId = true,
        ReleaseGroupId = "group" };

    internal static AudioMeasurements Audio(long duration = 80000, int channels = 2, double lufs = -18) =>
        new AudioMeasurements(lufs, 0.8, 20000, null, duration, new uint[AnalysisTuning.HistogramBins])
        { Channels = channels, SampleRate = 48000 };

    internal static ComparedCopies Pair(CopyAlignment? alignment = null) => new(Audio(), Audio(), alignment ?? Agreement);

    private static CopyVerification Evaluate(ComparedCopies? pair = null, CopyIdentity? current = null,
        CopyIdentity? candidate = null, bool clip = false, CopyCalibration? calibration = null) =>
        CopyVerdict.Verdict(pair ?? Pair(), current ?? Edition, candidate ?? Edition, clip, calibration ?? AllProofs);

    [Test]
    public void SameEditionRequiresPositionFromTheEditionTracklist()
    {
        Assert.That(Evaluate().Evidence, Is.EqualTo(CopyEvidence.SameEdition));
        var tagged = Edition with { Position = new(1, 5, PositionSource.FileTags, "Other track", 80000) };
        Assert.That(Evaluate(candidate: tagged).Reason, Is.EqualTo(CopyReason.EvidenceMissing));
        Assert.That(Evaluate(candidate: tagged with { Position = tagged.Position! with { TracklistTitle = "Fixture", TracklistDurationMs = 82000 } })
            .Decision, Is.EqualTo(CopyDecision.SameVersion));
        Assert.That(Evaluate(candidate: tagged with { Position = tagged.Position! with { TracklistTitle = "Fixture", TracklistDurationMs = 82001 } })
            .Reason, Is.EqualTo(CopyReason.EvidenceMissing));
        var mb = Track with { ReleaseId = "mbid" };
        Assert.That(Evaluate(current: mb, candidate: mb).Reason, Is.EqualTo(CopyReason.EvidenceMissing));
        Assert.That(Evaluate(candidate: Edition with { Position = new(2, 5, PositionSource.ReleaseTracklist) }).Reason,
            Is.EqualTo(CopyReason.EvidenceMissing));
        Assert.That(Evaluate(current: Track, candidate: Track).Reason, Is.EqualTo(CopyReason.EvidenceMissing));
    }

    [Test]
    public void SameMasterRequiresStrongEvidenceAndUsesItsOwnStrictThreshold()
    {
        Assert.That(Evaluate(current: Master, candidate: Master).Evidence, Is.EqualTo(CopyEvidence.SameMaster));
        Assert.That(Evaluate(Pair(Agreement with { Score = CopyVerdict.MasterScore }), Master, Master).Decision,
            Is.EqualTo(CopyDecision.NeedsReview));
        Assert.That(Evaluate(current: Master, candidate: Master with { ReliableRecordingId = false }).Decision,
            Is.EqualTo(CopyDecision.NeedsReview));
        var remaster = Master with { Labels = CopyVersionLabels.Remaster };
        Assert.That(Evaluate(current: remaster, candidate: remaster).Decision, Is.EqualTo(CopyDecision.NeedsReview));
        Assert.That(Evaluate(Pair() with { Candidate = Audio(lufs: -19.01) }, Master, Master).Decision, Is.EqualTo(CopyDecision.NeedsReview));
        Assert.That(Evaluate(Pair() with { Candidate = Audio(81001) }, Master, Master).Decision, Is.EqualTo(CopyDecision.NeedsReview));
    }

    [Test]
    public void TrustedConflictingIdentifiersRequireReviewEvenForAnEditionMatch()
    {
        Assert.That(Evaluate(current: Edition with { Isrc = "xx123" }, candidate: Edition with { Isrc = "xx124" }).Reason,
            Is.EqualTo(CopyReason.IsrcConflict));
        Assert.That(Evaluate(current: Edition with { Isrc = "GB-ABC-26-00003" }, candidate: Edition with { Isrc = "gbabc2600003" }).Decision,
            Is.EqualTo(CopyDecision.SameVersion));
        Assert.That(Evaluate(current: Edition with { RecordingId = "one", ReliableRecordingId = true },
            candidate: Edition with { RecordingId = "two", ReliableRecordingId = true }).Reason, Is.EqualTo(CopyReason.RecordingConflict));
    }

    [TestCase(800, 0, 0, false, 80000, CopyDecision.SameVersion)]
    // Longer than the album track: the whole-track agreement is needed of a clip too.
    [TestCase(4000, 0, 4, false, 80000, CopyDecision.NeedsReview)]
    [TestCase(4000, 6, 4, false, 80000, CopyDecision.NeedsReview)]
    [TestCase(90000, 0, 90, false, 80000, CopyDecision.NeedsReview)]
    [TestCase(4000, 0, 4, true, 80000, CopyDecision.NeedsReview)]
    [TestCase(4000, 0, 4, false, 48000, CopyDecision.NeedsReview)]
    public void AClipMayDifferInItsEdgesAndRecordingOnly(int delta, double gap, double extra, bool isrcConflict,
        int duration, CopyDecision expected)
    {
        var alignment = Agreement with { StartCovered = false, EndCovered = false, LongestGapSeconds = gap, ExtraActiveSeconds = extra };
        var current = Track with { RecordingId = "song", ReliableRecordingId = true, Isrc = "a" };
        var candidate = Track with { RecordingId = "video", ReliableRecordingId = true, Isrc = isrcConflict ? "b" : "a" };
        var result = Evaluate(new(Audio(duration), Audio(duration + delta), alignment), current, candidate, clip: true);
        Assert.That(result.Decision, Is.EqualTo(expected));
    }

    [TestCase(CopyVersionLabels.Live)]
    [TestCase(CopyVersionLabels.Remix)]
    [TestCase(CopyVersionLabels.Cover)]
    [TestCase(CopyVersionLabels.Instrumental)]
    [TestCase(CopyVersionLabels.SpedUp)]
    [TestCase(CopyVersionLabels.RadioEdit)]
    [TestCase(CopyVersionLabels.Extended)]
    [TestCase(CopyVersionLabels.Remaster)]
    public void DifferentVersionLabelsReject(CopyVersionLabels label) =>
        Assert.That(Evaluate(candidate: Edition with { Labels = label }).Decision, Is.EqualTo(CopyDecision.DifferentRecording));

    [TestCase(1000, CopyDecision.SameVersion)]
    [TestCase(1001, CopyDecision.NeedsReview)]
    [TestCase(2001, CopyDecision.NeedsReview)]
    [TestCase(3000, CopyDecision.NeedsReview)]
    [TestCase(3001, CopyDecision.DifferentRecording)]
    public void DurationBoundaries(int delta, CopyDecision expected) =>
        Assert.That(Evaluate(Pair() with { Candidate = Audio(80000 + delta) }).Decision, Is.EqualTo(expected));

    [TestCase(0.85, 0, 0, true, true)]
    [TestCase(0.96, 4, 0, true, true)]
    [TestCase(1, 0, 5, true, true)]
    [TestCase(1, 0, 0, false, true)]
    [TestCase(1, 0, 0, true, false)]
    public void AudioMismatchRejects(double coverage, double gap, int shift, bool start, bool end) =>
        Assert.That(Evaluate(Pair(Agreement with { Coverage = coverage, LongestGapSeconds = gap, EndShift = shift,
            StartCovered = start, EndCovered = end })).Reason, Is.EqualTo(CopyReason.Sound));

    [Test]
    public void CleanExplicitChannelMismatchAndShortTrackRequireReview()
    {
        var explicitTrack = Edition with { ContentRating = LyricsContentRating.Explicit };
        Assert.That(Evaluate(current: explicitTrack).Reason, Is.EqualTo(CopyReason.ContentRating));
        // A rating nobody knows does not hold back a copy whose whole track sounds the same: a clean edit changes the sound.
        Assert.That(Evaluate(current: explicitTrack, candidate: Edition with { ContentRating = LyricsContentRating.Unknown }).Decision,
            Is.EqualTo(CopyDecision.SameVersion));
        Assert.That(Evaluate(Pair() with { Candidate = Audio(channels: 1) }).Reason, Is.EqualTo(CopyReason.ChannelLayout));
        Assert.That(Evaluate(new(Audio(48000), Audio(48000), Agreement)).Reason, Is.EqualTo(CopyReason.ShortTrack));
    }

    [Test]
    public void BandObservationOnlyLowersTheTargetWithAConfirmedHigherBandCopy()
    {
        var possibleTranscode = new BandObservation(16000, TranscodeConfidence.High);
        var verified = new CopyVerification(CopyDecision.SameVersion, CopyReason.None);
        var review = new CopyVerification(CopyDecision.NeedsReview, CopyReason.Calibration);
        Assert.That(possibleTranscode.BelowTarget(new(20000, TranscodeConfidence.Low), verified), Is.True);
        Assert.That(possibleTranscode.BelowTarget(new(17999, TranscodeConfidence.Low), verified), Is.False);
        Assert.That(new BandObservation(15000, TranscodeConfidence.High).BelowTarget(new(null, TranscodeConfidence.None), review), Is.False);
        var flac = Audio() with { Profile = new(900, new("flac", null)) };
        var copy = Pair(Agreement with { CandidateBand = possibleTranscode }) with { Candidate = flac };
        Assert.That(Evaluate(copy).Reason, Is.EqualTo(CopyReason.CandidateTranscode));
    }

    [Test]
    public void CalibrationBlocksAnUndershootingClassAndAnyFalseDecisionBlocksAllClasses()
    {
        var weakMaster = CopyCalibration.FromRun(0, 1, 0.8, 0.6);
        Assert.That(Evaluate(current: Master, candidate: Master, calibration: weakMaster).Reason, Is.EqualTo(CopyReason.Calibration));
        Assert.That(Evaluate(calibration: weakMaster).Decision, Is.EqualTo(CopyDecision.SameVersion));
        Assert.That(Evaluate(calibration: CopyCalibration.FromRun(1, 1, 1, 1)).Reason, Is.EqualTo(CopyReason.Calibration));
        var shipped = CopyVerdict.Verdict(Pair(), Edition, Edition);
        Assert.That(shipped.Reason, Is.EqualTo(CopyReason.Calibration));
        Assert.That(shipped.VerifierVersion, Is.EqualTo(CopyVerdict.VerifierVersion));
    }

    [TestCase(false, OpeningComparison.ClearlyDifferent, 0, false)]
    [TestCase(true, OpeningComparison.ClearlyDifferent, 1, true)]
    [TestCase(true, OpeningComparison.Matches, 1, false)]
    [TestCase(true, OpeningComparison.Inconclusive, 1, false)]
    public async Task OpeningCheckCanOnlyCancel(bool enabled, OpeningComparison comparison, int calls, bool cancelled)
    {
        using var download = new CancellationTokenSource();
        var checkedCount = 0;
        await new CopyDownloadOpeningCheck(enabled).CheckAsync(token =>
        {
            Assert.That(token, Is.EqualTo(download.Token));
            checkedCount++;
            return Task.FromResult(comparison);
        }, download);
        Assert.That((checkedCount, download.IsCancellationRequested), Is.EqualTo((calls, cancelled)));
        if (!cancelled)
            Assert.That(Evaluate(Pair(Agreement with { EndShift = 5 })).Decision, Is.EqualTo(CopyDecision.DifferentRecording));
    }

    private static ComparedCopies Measured(Func<WholeTrack, WholeTrack?> change) =>
        Pair(Agreement with { Whole = change(Whole) });

    // Measured on a track of a continuous album whose other edition puts the border 526 ms earlier: the sound is the same all through.
    internal static readonly CopyAlignment OtherCut = Agreement with
    {
        StartShift = 4, MiddleShift = 4, EndShift = 4, OffsetMs = 526, Coverage = 0.895, LongestGapSeconds = 4.58, StartCovered = false, EndCovered = false,
        Score = 1.32, ExtraActiveSeconds = 0.5,
        Whole = Whole with { OffsetMs = 525.5, CandidateOverlap = 0.9959, MismatchSeconds = 0.6, MeanAgreement = 0.956, MinWindowAgreement = 0.878, WorstWave = 0.977 },
    };

    [Test]
    public void ACopyCutALittleEarlierIsTheSameRecordingForTheOwnerWhoChoseIt()
    {
        var other = new CopyVerification(CopyDecision.DifferentRecording, CopyReason.Sound);
        CopyVerification Chosen(CopyAlignment alignment, bool chosen = true) =>
            CopyVerdict.Verdict(Pair(alignment), Track, Track, false, CopyCalibration.Shipped, chosen);

        Assert.Multiple(() =>
        {
            Assert.That(Chosen(OtherCut).Decision, Is.EqualTo(CopyDecision.SameVersion));
            Assert.That(Chosen(OtherCut, chosen: false), Is.EqualTo(other), "nobody chose it");
            Assert.That(Chosen(OtherCut with { Whole = null }), Is.EqualTo(other), "not measured");
            Assert.That(Chosen(OtherCut with { EndShift = 16 }), Is.EqualTo(other), "a part is missing in the middle");
            foreach (var difference in new Func<WholeTrack, WholeTrack>[]
            {
                w => w with { WorstWave = 0.9 }, w => w with { DriftMs = 1 }, w => w with { MismatchSeconds = 1.2 }, w => w with { MinWindowAgreement = 0.8 },
                w => w with { CurrentOverlap = 0.98 }, w => w with { TiltDb = 2 }, w => w with { SideChangeDb = 3 }, w => w with { OffsetMs = null },
            })
                Assert.That(Chosen(OtherCut with { Whole = difference(OtherCut.Whole!) }), Is.EqualTo(other));
        });
    }

    [Test]
    public void ACopyNobodyChoseNeedsTheWholeTrackToAgree()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Evaluate().Decision, Is.EqualTo(CopyDecision.SameVersion));
            // Nothing measured, no single alignment, no drift measure, too little audio, an ambiguous shift: the check cannot decide.
            foreach (var unknown in new Func<WholeTrack, WholeTrack?>[]
            {
                _ => null, w => w with { OffsetMs = null }, w => w with { DriftMs = null }, w => w with { AlignedSeconds = 30 },
                w => w with { OffsetMargin = 0.01 },
            })
                Assert.That(Evaluate(Measured(unknown)), Is.EqualTo(new CopyVerification(CopyDecision.NeedsReview, CopyReason.Inconclusive)));
            // Each difference the whole track shows keeps the copy for the owner.
            foreach (var difference in new Func<WholeTrack, WholeTrack?>[]
            {
                w => w with { DriftMs = 25 }, w => w with { CurrentOverlap = 0.95 }, w => w with { CandidateOverlap = 0.95 },
                w => w with { MismatchSeconds = 2 }, w => w with { MeanAgreement = 0.8 }, w => w with { MinWindowAgreement = 0.6 },
                w => w with { WorstWave = 0.1 }, w => w with { WorstLevelDb = 20 }, w => w with { SideCorrelation = -0.9 }, w => w with { SideLow = -1 },
                w => w with { SideChangeDb = 3.5 }, w => w with { SideChangeDb = -3.5 }, w => w with { SectionMidDb = 6 },
                w => w with { SectionSideDb = 6 }, w => w with { PeakLowDb = -2 }, w => w with { PeakHighDb = 2 },
                w => w with { PeakLowDb = -0.7, PeakHighDb = -0.5 },
                w => w with { LevelSpreadDb = 6 }, w => w with { CrestLowDb = -4 }, w => w with { CrestHighDb = 4 }, w => w with { TiltDb = 4 }, w => w with { StereoDb = 9 },
                w => w with { BalanceDb = 6 },
            })
                Assert.That(Evaluate(Measured(difference)), Is.EqualTo(new CopyVerification(CopyDecision.NeedsReview, CopyReason.Sound)));
            Assert.That(Evaluate(Pair() with { Candidate = Audio(lufs: -21) }).Reason, Is.EqualTo(CopyReason.Sound), "a louder master");
            Assert.That(Evaluate(Pair() with { Candidate = Audio(81500) }).Reason, Is.EqualTo(CopyReason.Sound), "1.5 s longer");
            // A copy the owner chose keeps its rule: the same sound replaces it unless something speaks against it.
            Assert.That(CopyVerdict.Verdict(Measured(_ => null), Edition, Edition, false, AllProofs, chosen: true).Decision,
                Is.EqualTo(CopyDecision.SameVersion));
        });
    }

    [TestCase("Love Story (Taylor's Version)", "Love Story")]
    [TestCase("Song (Re-Recorded)", "Song")]
    [TestCase("Song (Clean)", "Song")]
    [TestCase("Song [Edited Version]", "Song")]
    [TestCase("Song - Clean", "Song")]
    [TestCase("Song (Club Mix)", "Song")]
    [TestCase("Song (Alternate Take)", "Song")]
    [TestCase("Song (Mono)", "Song")]
    [TestCase("Song (2009 Stereo Mix)", "Song")]
    public void AnotherRecordingEditOrMixOfTheSongIsAnotherVersion(string candidate, string current)
    {
        var labels = (Current: DataSafetyLabels(current), Candidate: DataSafetyLabels(candidate));
        Assert.That(labels.Candidate, Is.Not.EqualTo(labels.Current));
        Assert.That(Evaluate(current: Edition with { Labels = labels.Current }, candidate: Edition with { Labels = labels.Candidate }).Decision,
            Is.EqualTo(CopyDecision.DifferentRecording));
    }

    [TestCase("Song (Original Mix)")]
    [TestCase("Song (Album Version)")]
    [TestCase("Clean")]
    [TestCase("Cleaning Up")]
    [TestCase("Song (feat. Clean Bandit)")]
    public void AnOrdinaryTitleCarriesNoVersionNote(string title) =>
        Assert.That(DataSafetyLabels(title) & (CopyVersionLabels.Rerecording | CopyVersionLabels.Edited | CopyVersionLabels.AlternateMix),
            Is.EqualTo(CopyVersionLabels.None));

    private static CopyVersionLabels DataSafetyLabels(string title) =>
        PocketMusic.Core.DataSafety.Publishing.FileSwapService.LabelsOf(title, null);

    // Null is a window that was not found, or that fits in several places.
    [TestCase(null, null, null, 0d)]
    [TestCase(0, null, null, 0.4)]
    [TestCase(null, 0, null, 1d)]
    [TestCase(0, 0, null, 1d)]
    [TestCase(null, 1, 0, 0.97)]
    public void AnUnknownAlignmentIsAskedAboutAndNeverAnotherRecording(int? start, int? middle, int? end, double coverage)
    {
        var known = new[] { start, middle, end }.Count(shift => shift is not null);
        var pair = Pair(Agreement with { StartShift = start, MiddleShift = middle, EndShift = end, OffsetMs = null, Coverage = coverage,
            StartCovered = known > 1, EndCovered = known > 1 });
        var unsure = new CopyVerification(CopyDecision.NeedsReview, CopyReason.Inconclusive);
        Assert.That(Evaluate(pair), Is.EqualTo(unsure));
        Assert.That(CopyVerdict.Verdict(pair, Edition, Edition, false, AllProofs, chosen: true), Is.EqualTo(unsure), "also of a chosen copy");
        Assert.That(Evaluate(pair, clip: true).Decision, Is.EqualTo(CopyDecision.NeedsReview));
    }

    [TestCase(0, 9, null, 1d)]
    [TestCase(0, 0, null, 0.5)]
    public void TwoWindowsThatWereFoundCanTellAnotherRecording(int? start, int? middle, int? end, double coverage) =>
        Assert.That(Evaluate(Pair(Agreement with { StartShift = start, MiddleShift = middle, EndShift = end, Coverage = coverage })),
            Is.EqualTo(new CopyVerification(CopyDecision.DifferentRecording, CopyReason.Sound)));

    [Test]
    public void AClipIsConfirmedOnlyByTheWholeTrackAndByItsOwnEvidence()
    {
        var edition = new CopyCalibration(true, true, false, true);
        var clips = new CopyCalibration(true, false, true, false);
        var other = Edition with { RecordingId = "video", ReliableRecordingId = true };
        var song = Edition with { RecordingId = "song", ReliableRecordingId = true };
        Assert.Multiple(() =>
        {
            Assert.That(Evaluate(clip: true, calibration: clips).Evidence, Is.EqualTo(CopyEvidence.YouTubeCounterpart));
            foreach (var change in new Func<WholeTrack, WholeTrack?>[] { _ => null, w => w with { WorstWave = 0.1 }, w => w with { DriftMs = null } })
                Assert.That(Evaluate(Measured(change), clip: true, calibration: clips).Decision, Is.EqualTo(CopyDecision.NeedsReview));
            // A clip that keeps the ordinary rules may be confirmed as any other copy; one that leans on the link may not.
            Assert.That(Evaluate(clip: true, calibration: edition).Evidence, Is.EqualTo(CopyEvidence.SameEdition));
            Assert.That(Evaluate(current: song, candidate: other, clip: true, calibration: edition),
                Is.EqualTo(new CopyVerification(CopyDecision.NeedsReview, CopyReason.Calibration, CopyEvidence.YouTubeCounterpart)));
            Assert.That(Evaluate(Pair(Agreement with { StartCovered = false }), clip: true, calibration: edition).Decision, Is.EqualTo(CopyDecision.NeedsReview));
            Assert.That(Evaluate(current: song, candidate: other, clip: true, calibration: clips).Decision, Is.EqualTo(CopyDecision.SameVersion));
        });
    }

    private static readonly (string Name, Func<WholeTrack, double?, WholeTrack> With, WholeTrackChecks Check)[] Measurements =
    [
        ("offset", (w, v) => w with { OffsetMs = v }, default), ("margin", (w, v) => w with { OffsetMargin = v ?? double.NaN }, default),
        ("drift", (w, v) => w with { DriftMs = v }, default), ("aligned", (w, v) => w with { AlignedSeconds = v ?? double.NaN }, default),
        ("current overlap", (w, v) => w with { CurrentOverlap = v ?? double.NaN }, default),
        ("candidate overlap", (w, v) => w with { CandidateOverlap = v ?? double.NaN }, default),
        ("mismatch", (w, v) => w with { MismatchSeconds = v ?? double.NaN }, default), ("mean", (w, v) => w with { MeanAgreement = v ?? double.NaN }, default),
        ("window", (w, v) => w with { MinWindowAgreement = v ?? double.NaN }, default), ("wave", (w, v) => w with { WorstWave = v ?? double.NaN }, default),
        ("level", (w, v) => w with { WorstLevelDb = v ?? double.NaN }, default), ("spread", (w, v) => w with { LevelSpreadDb = v ?? double.NaN }, default),
        ("crest low", (w, v) => w with { CrestLowDb = v }, default), ("crest high", (w, v) => w with { CrestHighDb = v }, default),
        ("tilt", (w, v) => w with { TiltDb = v ?? double.NaN }, default), ("section mid", (w, v) => w with { SectionMidDb = v ?? double.NaN }, default),
        ("peak low", (w, v) => w with { PeakLowDb = v }, default), ("peak high", (w, v) => w with { PeakHighDb = v }, default),
        ("side", (w, v) => w with { SideCorrelation = v }, WholeTrackChecks.Side), ("side change", (w, v) => w with { SideChangeDb = v }, WholeTrackChecks.Side),
        ("side low", (w, v) => w with { SideLow = v }, WholeTrackChecks.WideSide),
        ("stereo", (w, v) => w with { StereoDb = v ?? double.NaN }, WholeTrackChecks.Stereo), ("balance", (w, v) => w with { BalanceDb = v ?? double.NaN }, WholeTrackChecks.Stereo),
        ("section side", (w, v) => w with { SectionSideDb = v ?? double.NaN }, WholeTrackChecks.SectionSide),
    ];

    [Test]
    public void AMissingMeasurementNeverPasses_UnlessItsCheckDoesNotApply()
    {
        var unsure = new CopyVerification(CopyDecision.NeedsReview, CopyReason.Inconclusive);
        var mono = new ComparedCopies(Audio(channels: 1), Audio(channels: 1), Agreement);
        Assert.Multiple(() =>
        {
            foreach (var (name, with, check) in Measurements)
            {
                foreach (var missing in new double?[] { null, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
                    Assert.That(Evaluate(Measured(w => with(w, missing))), Is.EqualTo(unsure), $"{name} {missing}");
                // Every other check marked as not applicable excuses nothing.
                var others = (WholeTrackChecks.Side | WholeTrackChecks.WideSide | WholeTrackChecks.Stereo | WholeTrackChecks.SectionSide) & ~check;
                var channels = mono with { Alignment = Agreement with { Whole = with(Whole, null) with { Inapplicable = others } } };
                Assert.That(Evaluate(channels), Is.EqualTo(unsure), name);
                if (check == default) continue;
                var marked = Agreement with { Whole = with(Whole, null) with { Inapplicable = check } };
                Assert.That(Evaluate(mono with { Alignment = marked }).Decision, Is.EqualTo(CopyDecision.SameVersion), name);
            }

            Assert.That(Evaluate(Measured(w => w with { Inapplicable = WholeTrackChecks.Stereo })), Is.EqualTo(unsure), "stereo files have a stereo image");
            foreach (var silent in new double?[] { null, double.NaN, double.NegativeInfinity })
                Assert.That(Evaluate(Pair() with { Candidate = Audio() with { LoudnessLufs = silent } }), Is.EqualTo(unsure), "no loudness");
        });
    }

    [TestCase("Love Story (Taylor’s Version)")]
    [TestCase("Love Story (Taylorʼs Version)")]
    [TestCase("Love Story (Taylor‘s Version)")]
    [TestCase("Love Story (Taylor's Version)")]
    public void AnyApostropheNamesANewRecording(string title) =>
        Assert.That(DataSafetyLabels(title).HasFlag(CopyVersionLabels.Rerecording), Is.True);

    [TestCase("Song (Club Mix)", "Song (Dub Mix)", CopyDecision.DifferentRecording)]
    [TestCase("Song (Take 1)", "Song (Take 2)", CopyDecision.DifferentRecording)]
    [TestCase("Song (1987 Mix)", "Song (2009 Mix)", CopyDecision.DifferentRecording)]
    [TestCase("Song (Mono)", "Song (Stereo Mix)", CopyDecision.DifferentRecording)]
    [TestCase("Song (Club Mix)", "Song [club  mix]", CopyDecision.SameVersion)]
    [TestCase("Song (Alt Take)", "Song (Alternative Take)", CopyDecision.SameVersion)]
    [TestCase("Song (Mono Mix)", "Song (Mono)", CopyDecision.SameVersion)]
    [TestCase("Song (Club Mix)", "Song (Club Mix, Mono)", CopyDecision.NeedsReview)]
    public void DifferentMixesOfTheSongAreToldApart(string current, string candidate, CopyDecision expected)
    {
        CopyIdentity Named(string title) => Edition with { Labels = DataSafetyLabels(title), Mixes = Core.Search.Matching.RecordingMatcher.MixesOf(title, null) };
        Assert.That(Evaluate(current: Named(current), candidate: Named(candidate)).Decision, Is.EqualTo(expected));
    }
}
