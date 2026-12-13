using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The reason a replacement waits in «Нужна проверка»: the conflict the journal names or what the copy check found, with the track of an album.
/// </summary>
public sealed class ReviewReasonTests
{
    private static FileSwapCandidate Candidate(long track, CopyDecision decision, CopyReason reason, int position = 1) =>
        new(track, new FileSwapVersion(track, new string('a', 64)), "/staging/" + track, true) { Decision = new CopyCheck(track, position, decision, reason) };

    private static FileSwapReview Review(string? reason, params FileSwapCandidate[] candidates) =>
        new(1, FileSwapKind.Manual, "Кукушка", DateTimeOffset.UnixEpoch, candidates, new FileSwapResult(1, "review", reason));

    [Test]
    public void ARemasterWaitsAsAnotherEdition() =>
        Assert.That(FileSwapTexts.Reason(Review(null, Candidate(3, CopyDecision.NeedsReview, CopyReason.VersionLabels))),
            Is.EqualTo("Возможно, другое издание (ремастер)"));

    [Test]
    public void TheSourceNamingAnotherRecordingIsTold() =>
        Assert.That(FileSwapTexts.Reason(Review(FileSwapService.RecordingConflict, Candidate(3, CopyDecision.NeedsReview, CopyReason.Sound))),
            Is.EqualTo("Источник называет другую запись"));

    [Test]
    public void AnAlbumNamesTheTrackThatNeedsALook() =>
        Assert.That(FileSwapTexts.Reason(Review(null, Candidate(1, CopyDecision.SameVersion, CopyReason.None, 1),
                Candidate(2, CopyDecision.NeedsReview, CopyReason.Duration, 2), Candidate(3, CopyDecision.SameVersion, CopyReason.None, 3))),
            Is.EqualTo("Трек 2: длительность отличается"));

    [Test]
    public void WithoutAKnownReasonTheRowCountsTheTracks() =>
        Assert.That(FileSwapTexts.Reason(Review(null, new FileSwapCandidate(3, new FileSwapVersion(3, new string('a', 64)), "/s", true))), Is.Null);
}
