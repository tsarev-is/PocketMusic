using PocketMusic.Core.Analysis;

namespace PocketMusic.Tests.Analysis;

public sealed class CopyVerdictTests
{
    internal static readonly CopyCalibration AllProofs = new(true, true, true, true);
    internal static readonly CopyAlignment Agreement = new(0, 0, 0, 0, 1, 0, true, true, 1, 0,
        new(20000, TranscodeConfidence.Low), new(20000, TranscodeConfidence.Low));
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

    [TestCase(4000, 0, 4, false, 80000, CopyDecision.SameVersion)]
    [TestCase(4000, 6, 4, false, 80000, CopyDecision.NeedsReview)]
    [TestCase(90000, 0, 90, false, 80000, CopyDecision.NeedsReview)]
    [TestCase(4000, 0, 4, true, 80000, CopyDecision.NeedsReview)]
    [TestCase(4000, 0, 4, false, 48000, CopyDecision.NeedsReview)]
    public void ClipContentSupersedesDurationAndEdgesOnly(int delta, double gap, double extra, bool isrcConflict,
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

    [TestCase(2000, CopyDecision.SameVersion)]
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
        Assert.That(Evaluate(current: explicitTrack, candidate: Edition with { ContentRating = LyricsContentRating.Unknown }).Reason,
            Is.EqualTo(CopyReason.ContentRating));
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
            Assert.That(Evaluate(Pair(Agreement with { EndShift = null })).Decision, Is.EqualTo(CopyDecision.DifferentRecording));
    }
}
