using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// Stage 1 (is it the track the owner means) and stage 2 (which copy is the best) of the network results.
/// </summary>
public sealed class MatchingAndRankingTests
{
    private static NormalizedCopy Copy(string id, string title, string artist, long? duration, double officiality = 1.0, long popularity = 0, AudioFormat? format = null) =>
        ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", id, title, [artist], null, duration, officiality) { Popularity = popularity, Format = format });

    private static readonly MatchQuery Creep = new("Creep", ["Radiohead"], 239_000);

    [Test]
    public void Target_WithOneClearCopyIsAcceptedWithoutAsking()
    {
        var decision = KnownTargetMatcher.Decide(Creep, [Copy("a", "Creep", "Radiohead", 239_000), Copy("b", "Radiohead - Creep [HD]", "Ex", 240_000, 0.2, 99_999_999)]);

        Assert.That(decision.Outcome, Is.EqualTo(TargetOutcome.Accept));
        Assert.That(decision.Options.Single().Copy.Raw.Id, Is.EqualTo("a"), "the official copy represents the cluster, the views of the upload do not");
        Assert.That(decision.Options.Single().Identity, Is.GreaterThanOrEqualTo(0.85));
    }

    [Test]
    public void Target_WithOnlyALiveRecordingIsNotAccepted()
    {
        var decision = KnownTargetMatcher.Decide(Creep, [Copy("a", "Creep (Live)", "Radiohead", 239_000)]);

        Assert.That(decision.Outcome, Is.EqualTo(TargetOutcome.None));
        Assert.That(decision.Options, Is.Empty);
    }

    [Test]
    public void Target_WithARemasterIsAcceptedAndLabelled()
    {
        var decision = KnownTargetMatcher.Decide(Creep, [Copy("a", "Creep (Remastered 2009)", "Radiohead", 239_000)]);

        Assert.That(decision.Outcome, Is.EqualTo(TargetOutcome.Accept));
        Assert.That(decision.Options.Single().Version, Is.EqualTo(RecordingVersion.Remaster));
        Assert.That(VersionLabels.Of(decision.Options.Single().Version), Is.EqualTo(new[] { "REMASTER" }));
    }

    [Test]
    public void Target_WithTwoCloseRecordingsAsksWithBothAndTheirVersionLabels()
    {
        var target = new MatchQuery("Karma Police", ["Radiohead"], 261_000);
        var decision = KnownTargetMatcher.Decide(target,
            [Copy("a", "Karma Police", "Radiohead", 261_000), Copy("c", "Karma Police (Remix)", "Radiohead", 261_000)]);

        Assert.That(decision.Outcome, Is.EqualTo(TargetOutcome.Choose));
        Assert.That(decision.Options.Select(o => o.Copy.Raw.Id), Is.EqualTo(new[] { "a", "c" }));
        Assert.That(decision.Options.Count, Is.LessThanOrEqualTo(KnownTargetMatcher.MaxOptions));
        Assert.That(decision.Options.Select(o => o.Identity), Is.Ordered.Descending);
    }

    [Test]
    public void Target_WithNoCopiesIsNone() => Assert.That(KnownTargetMatcher.Decide(Creep, []).Outcome, Is.EqualTo(TargetOutcome.None));

    [Test]
    public void Target_WithAnUnknownLengthIsAcceptedButSaysItWasNotChecked()
    {
        var decision = KnownTargetMatcher.Decide(Creep, [Copy("a", "Creep", "Radiohead", null)]);

        Assert.That(decision.Outcome, Is.EqualTo(TargetOutcome.Accept));
        Assert.That(decision.Options.Single().DurationChecked, Is.False);
    }

    [Test]
    public void Request_OfAnAcceptedTargetKeepsTheTitleOfTheTargetAndOneCopy()
    {
        var decision = KnownTargetMatcher.Decide(Creep, [Copy("a", "Creep (Official Video)", "Radiohead", 239_000)]);

        var request = NetworkDownloads.Target("Creep", "Radiohead", "Pablo Honey", 239_000, decision)!;

        Assert.That(request.Candidates, Is.Null);
        Assert.That(request.Item.Title, Is.EqualTo("Creep"));
        Assert.That(request.Item.Album, Is.EqualTo("Pablo Honey"));
        Assert.That(request.Item.Url, Is.EqualTo("https://music.youtube.com/watch?v=a"));
    }

    [Test]
    public void Request_OfAnAmbiguousTargetOffersTheCopiesAndNamesNoneOfThem()
    {
        var target = new MatchQuery("Karma Police", ["Radiohead"], 261_000);
        var decision = KnownTargetMatcher.Decide(target,
            [Copy("a", "Karma Police", "Radiohead", 261_000), Copy("c", "Karma Police (Remix)", "Radiohead", 261_000)]);

        var request = NetworkDownloads.Target("Karma Police", "Radiohead", null, 261_000, decision)!;

        Assert.That(request.Item.Url, Is.Null, "the job waits for the choice");
        Assert.That(request.Candidates!.Select(c => c.Ref), Is.EqualTo(new[] { "YouTubeMusic:a", "YouTubeMusic:c" }));
        Assert.That(request.Candidates![1].Version, Is.EqualTo("REMIX"));
    }

    [Test]
    public void Request_OfNothingFoundIsNull() =>
        Assert.That(NetworkDownloads.Target("Creep", "Radiohead", null, null, new TargetDecision(TargetOutcome.None, [])), Is.Null);

    [Test]
    public void Request_OfACardCopyCarriesTheOfficialityAndTheLengthToCheck()
    {
        var request = NetworkDownloads.Track(Copy("x", "Creep", "Radiohead", 239_000, 0.8));

        Assert.That(request.Kind, Is.EqualTo(DownloadKind.Track));
        Assert.That(request.Item.Source, Is.EqualTo("YouTubeMusic"));
        Assert.That(request.Item.SourceId, Is.EqualTo("x"));
        Assert.That(request.Item.ExpectedDurationMs, Is.EqualTo(239_000));
        Assert.That(request.Item.Link!.Officiality, Is.EqualTo("official_channel"));
    }

    private static int Compare(CopyRank a, CopyRank b) => Math.Sign(CopyRanking.Instance.Compare(a, b));

    [Test]
    public void Ranking_PutsAnOfficialCopyAboveAnUploadWithManyMoreViews() =>
        Assert.That(Compare(new CopyRank(1.0, Popularity: 1_000), new CopyRank(0.2, Popularity: 900_000_000)), Is.EqualTo(-1));

    [Test]
    public void Ranking_PutsOpus160AboveAac128()
    {
        var opus = new CopyRank(0.8, new AudioFormat("opus", 160));
        var aac = new CopyRank(0.8, new AudioFormat("aac", 128));

        Assert.That(Compare(opus, aac), Is.EqualTo(-1));
    }

    [Test]
    public void Ranking_PutsALossyCopyOfThePreferredGroupAboveFlac()
    {
        var mp3 = new CopyRank(0.8, new AudioFormat("mp3", 320));
        var flac = new CopyRank(0.8, new AudioFormat("flac", null));

        Assert.That(QualityProfile.GroupOf(mp3.Format), Is.EqualTo(QualityGroup.Preferred));
        Assert.That(QualityProfile.GroupOf(flac.Format), Is.EqualTo(QualityGroup.Flac));
        Assert.That(Compare(mp3, flac), Is.EqualTo(-1));
    }

    [Test]
    public void Ranking_DecidesByViewsOnlyWhenTheCopiesAreOtherwiseEqual()
    {
        Assert.That(Compare(new CopyRank(0.8, Popularity: 10), new CopyRank(0.8, Popularity: 20)), Is.EqualTo(1));
        Assert.That(Compare(new CopyRank(0.8, Popularity: 20), new CopyRank(0.8, Popularity: 20)), Is.Zero);
    }

    [Test]
    public void Ranking_PutsAnUnknownFormatAfterAKnownOneSoTheOrderStaysTransitive()
    {
        var known = new CopyRank(0.8, new AudioFormat("opus", 160), Popularity: 5);
        var unknown = new CopyRank(0.8, null, Popularity: 9);
        var bothUnknown = new CopyRank(0.8, null, Popularity: 5);

        Assert.That(Compare(known, unknown), Is.EqualTo(-1), "a known format is not outranked by views");
        Assert.That(Compare(unknown, bothUnknown), Is.EqualTo(-1), "between unknown formats popularity decides");
    }

    [Test]
    public void Ranking_HasNoCycleBetweenKnownAndUnknownFormats()
    {
        var opus = new CopyRank(0.8, new AudioFormat("opus", 160), Popularity: 1);
        var unknown = new CopyRank(0.8, null, Popularity: 5);
        var lossy = new CopyRank(0.8, new AudioFormat("mp3", 128), Popularity: 9);
        var sorted = new[] { lossy, unknown, opus }.Order(Comparer<CopyRank>.Create(Compare)).ToList();

        Assert.That(sorted, Is.EqualTo(new[] { opus, lossy, unknown }));
        Assert.That(Compare(opus, lossy), Is.EqualTo(-1));
        Assert.That(Compare(lossy, unknown), Is.EqualTo(-1));
        Assert.That(Compare(opus, unknown), Is.EqualTo(-1));
    }
}
