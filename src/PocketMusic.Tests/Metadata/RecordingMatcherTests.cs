using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Stage 1 of the matching shared with the local search: golden pairs of a track in the library and what MusicBrainz offers.
/// </summary>
public sealed class RecordingMatcherTests
{
    private static MatchCandidate<string> Candidate(string title, string artist, long? ms, string? comment = null) => new(title + "|" + artist, title, [artist], ms, comment);

    private static MatchQuery Query(string title, string artist, long? ms) => new(title, [artist], ms);

    [TestCase("Queen", "David Bowie")]
    [TestCase("Queen & David Bowie", null)]
    [TestCase("Queen", null)]
    public void AJointCreditMatchesInEveryWayItIsWritten(string first, string? second)
    {
        var query = new MatchQuery("Under Pressure", second is null ? [first] : [first, second], 248_000);
        var credit = new MatchCandidate<int>(1, "Under Pressure", ["Queen", "David Bowie"], 248_000) { OtherCredits = ["Queen & David Bowie"] };
        Assert.That(RecordingMatcher.Score(query, credit).Identity, Is.EqualTo(1).Within(.001));
    }

    [Test]
    public void SureMatch_IsAcceptedAutomatically()
    {
        var decision = RecordingMatcher.Decide(Query("Karma Police", "Radiohead", 261000),
            [Candidate("Karma Police", "Radiohead", 261000), Candidate("Climbing Up the Walls", "Radiohead", 285000)]);

        Assert.That(decision.Kind, Is.EqualTo(MatchKind.Accepted));
        Assert.That(decision.Ranked[0].Item, Is.EqualTo("Karma Police|Radiohead"));
        Assert.That(decision.Ranked[0].Identity, Is.GreaterThanOrEqualTo(RecordingMatcher.AcceptThreshold));
        Assert.That(decision.Ranked[0].Identity - decision.Ranked[1].Identity, Is.GreaterThanOrEqualTo(RecordingMatcher.MinGap));
    }

    [Test]
    public void ThresholdsAreTheOnesOfTheSpec()
    {
        Assert.That(RecordingMatcher.AcceptThreshold, Is.EqualTo(0.85));
        Assert.That(RecordingMatcher.MinGap, Is.EqualTo(0.1));
    }

    [Test]
    public void CloseCandidates_NeedAReview_EvenWhenBothAreSure()
    {
        var decision = RecordingMatcher.Decide(Query("Hello", "Adele", 295000), [Candidate("Hello", "Adele", 295000), Candidate("Hello", "Adele", 296500, "radio edit")]);

        Assert.That(decision.Kind, Is.EqualTo(MatchKind.NeedsReview));
        Assert.That(decision.Ranked[0].Identity, Is.GreaterThanOrEqualTo(RecordingMatcher.AcceptThreshold));
        Assert.That(decision.Ranked[0].Identity - decision.Ranked[1].Identity, Is.LessThan(RecordingMatcher.MinGap));
    }

    [Test]
    public void WeakCandidates_AreNotFound()
    {
        Assert.That(RecordingMatcher.Decide(Query("Zzzzz", "Unknown Band", 200000), [Candidate("Karma Police", "Radiohead", 261000)]).Kind, Is.EqualTo(MatchKind.NotFound));
        Assert.That(RecordingMatcher.Decide(Query("Hello", "Lionel Richie", 250000), [Candidate("Hello", "Adele", 295000)]).Kind, Is.EqualTo(MatchKind.NotFound),
            "the title alone does not identify the recording");
        Assert.That(RecordingMatcher.Decide(Query("Karma Police", "Radiohead", 300000), [Candidate("Karma Police", "Radiohead", 261000)]).Kind, Is.EqualTo(MatchKind.NotFound),
            "a recording 39 s longer is another one");
        Assert.That(RecordingMatcher.Decide<string>(Query("Karma Police", "Radiohead", 261000), []).Kind, Is.EqualTo(MatchKind.NotFound));
    }

    [Test]
    public void DurationUnknown_WeightGoesToTitleAndArtist()
    {
        var decision = RecordingMatcher.Decide(Query("Karma Police", "Radiohead", null), [Candidate("Karma Police", "Radiohead", 261000)]);

        Assert.That(decision.Kind, Is.EqualTo(MatchKind.Accepted));
        Assert.That(decision.Ranked[0].DurationChecked, Is.False);
        Assert.That(decision.Ranked[0].Identity, Is.EqualTo(1.0).Within(0.001));
    }

    [Test]
    public void RemasterNote_DoesNotChangeTheSong_AndFeatIsStripped()
    {
        var remaster = RecordingMatcher.Decide(Query("Karma Police (Remastered 2009)", "Radiohead", 262500), [Candidate("Karma Police", "Radiohead", 261000)]);
        var feat = RecordingMatcher.Decide(Query("Karma Police feat. Someone", "Radiohead", 261000), [Candidate("Karma Police", "Radiohead", 261000)]);

        Assert.That(remaster.Kind, Is.EqualTo(MatchKind.Accepted));
        Assert.That(feat.Kind, Is.EqualTo(MatchKind.Accepted));
    }

    [Test]
    public void LiveVersion_IsOfferedOnlyWhenTheTrackNamesIt()
    {
        var plain = RecordingMatcher.Decide(Query("Karma Police", "Radiohead", 262000), [Candidate("Karma Police", "Radiohead", 270000, "live")]);
        var named = RecordingMatcher.Decide(Query("Karma Police (live)", "Radiohead", 270000),
            [Candidate("Karma Police", "Radiohead", 261000), Candidate("Karma Police", "Radiohead", 270000, "live")]);

        Assert.That(plain.Kind, Is.EqualTo(MatchKind.NotFound), "a live recording is not the studio track");
        Assert.That(named.Kind, Is.EqualTo(MatchKind.Accepted));
        Assert.That(named.Ranked[0].Version, Is.EqualTo(RecordingVersion.Live));
    }

    [TestCase("Karma Police (live at Glastonbury)", RecordingVersion.Live)]
    [TestCase("Karma Police (Remix)", RecordingVersion.Remix)]
    [TestCase("Karma Police", RecordingVersion.Original)]
    [TestCase("Karma Police (Acoustic)", RecordingVersion.Acoustic)]
    public void VersionOf_ReadsTheMarksOfAVersion(string text, RecordingVersion expected)
    {
        Assert.That(RecordingMatcher.VersionOf(text).HasFlag(expected) || expected == RecordingVersion.Original && RecordingMatcher.VersionOf(text) == RecordingVersion.Original);
    }

    [Test]
    public void CyrillicTitleAndItsLatinSpelling_AreTheSameSong()
    {
        var decision = RecordingMatcher.Decide(Query("Кукушка", "Кино", 380000), [Candidate("Kukushka", "Kino", 380000)]);

        Assert.That(decision.Kind, Is.EqualTo(MatchKind.Accepted));
    }

    [TestCase("tribute", "made famous by", "in the style of", "originally performed by", "трибьют", "в стиле")]
    [TestCase("Lullaby", "колыбельная", "колыбельные")]
    [TestCase("Piano Version", "Piano Cover", "фортепианная версия")]
    [TestCase("TikTok", "tik tok", "bass boosted", "bassboosted", "8D Audio", "8daudio")]
    [TestCase("acapella", "a cappella", "акапелла")]
    [TestCase("demo", "демо")]
    public void DerivativesMustAlsoBeRequested(params string[] marks)
    {
        foreach (var mark in marks)
        {
            var candidate = new MatchCandidate<int>(1, $"Song - {mark}", ["Artist"], null);
            Assert.That(RecordingMatcher.Score(new("Song", ["Artist"], null), candidate).Identity, Is.Zero, mark);
            Assert.That(RecordingMatcher.Score(new($"Song ({mark})", ["Artist"], null), candidate).Identity,
                Is.GreaterThanOrEqualTo(RecordingMatcher.AcceptThreshold), mark);
        }
    }

    [TestCase("Demons")]
    [TestCase("Демон")]
    [TestCase("Contribute")]
    [TestCase("Bass Boostedly")]
    public void OnlyWholeWordsMarkVersions(string title) =>
        Assert.That(RecordingMatcher.VersionOf(title), Is.EqualTo(RecordingVersion.Original));
}
