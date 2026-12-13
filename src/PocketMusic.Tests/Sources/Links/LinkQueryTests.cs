using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Tests.Analysis;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Links;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Search;

namespace PocketMusic.Tests.Sources.Links;

public sealed class LinkQueryTests
{
    private static readonly LinkQuery Target = new(OutboundProvider.Deezer, MusicLinkKind.Track, "Radiohead", "Creep",
        DurationMs: 200000, Isrc: "GBAYE9200345");

    private static TrackCard Card(string id, string title, int duration = 200000) =>
        new(id, ResultNormalizer.Normalize(Raws.Track(id, title, "Radiohead", durationMs: duration)), [], false, OwnedMark.None);

    [Test]
    public void TheLinkMarkKeepsTheOriginalOrderAndRequiresAnUnambiguousWinner()
    {
        var results = OnlineResults.Empty with { Tracks = [Card("a", "Creep (Karaoke)"), Card("b", "Creep"), Card("c", "Creep (Demo)")] };
        var marked = Target.MarkTrack(results);
        Assert.That(marked.Tracks.Select(t => t.ClusterId), Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(marked.Tracks.Select(t => t.Primary.MatchesMusicLink), Is.EqualTo(new[] { false, true, false }));
        Assert.That(marked.Tracks.Select(t => t.Primary.TargetIsrc), Is.EqualTo(new[] { null, Target.Isrc, null }));
        var close = results with { Tracks = [Card("a", "Creep"), Card("b", "Creep", 201000)] };
        Assert.That(Target.MarkTrack(close).Tracks.Any(t => t.Primary.MatchesMusicLink), Is.False);
        var refused = results with { Tracks = [Card("a", "Creep (Live)")] };
        Assert.That(Target.MarkTrack(refused).Tracks.Single().Primary.MatchesMusicLink, Is.False);
    }

    [TestCase(RecordingVersion.Original, "original")]
    [TestCase(RecordingVersion.Remaster, "remaster")]
    public void EditionBreaksATieWithoutReorderingOrOverridingSameEditionAmbiguity(RecordingVersion version, string expected)
    {
        var target = Target with { Title = "Here Comes The Sun", Version = version };
        var original = Card("original", "Here Comes The Sun");
        var remaster = Card("remaster", "Here Comes The Sun - Remastered 2009", 201000);
        var results = OnlineResults.Empty with { Tracks = [original, remaster] };
        var marked = target.MarkTrack(results);
        Assert.That(marked.Tracks.Select(t => t.ClusterId), Is.EqualTo(new[] { "original", "remaster" }));
        Assert.That(marked.Tracks.Single(t => t.Primary.MatchesMusicLink).ClusterId, Is.EqualTo(expected));
        var duplicate = Card("another", version == RecordingVersion.Original ? "Here Comes The Sun" : "Here Comes The Sun (2011 Remaster)");
        var ambiguous = results with { Tracks = [original, remaster, duplicate] };
        Assert.That(target.MarkTrack(ambiguous).Tracks.Any(t => t.Primary.MatchesMusicLink), Is.False);
    }

    [TestCase("Love Story", "Taylor's Version")]
    [TestCase("All Too Well", "10 Minute Version")]
    public void AnUnrecognizedVersionCannotLabelTheOriginal(string title, string qualifier)
    {
        var target = Target with { Title = RecordingMatcher.CleanEdition($"{title} ({qualifier})") };
        Assert.That(target.SearchText, Does.Contain(qualifier));
        var original = Card("original", title);
        var results = OnlineResults.Empty with { Tracks = [original] };
        Assert.That(target.MarkTrack(results).Tracks[0].Primary.MatchesMusicLink, Is.False);
        var specific = Card("specific", target.Title);
        Assert.That(target.MarkTrack(results with { Tracks = [original, specific] }).Tracks[1].Primary.MatchesMusicLink);
    }

    [TestCase("JAŸ-Z & Kanye West", "Jay-Z", "Kanye West")]
    [TestCase("Queen, David Bowie", "Queen", "David Bowie")]
    [TestCase("Billie Eilish & Khalid", "Billie Eilish", "Khalid")]
    public void JointCreditsMatchSeparateSourceArtists(string credit, string first, string second)
    {
        var target = Target with { Artist = credit, Title = "Title", DurationMs = null };
        var album = Raws.Album("a", "Title", first) with { Artists = [first, second] };
        var track = Raws.Track("b", "Title", first) with { Artists = [first, second] };
        var results = OnlineResults.Empty with
        {
            Albums = [new(album, OwnedMark.None)],
            Tracks = [new("track", ResultNormalizer.Normalize(track), [], false, OwnedMark.None)],
        };
        Assert.That((target with { Kind = MusicLinkKind.Album }).AlbumCandidates(results).Single(), Is.SameAs(album));
        Assert.That(target.MarkTrack(results).Tracks.Single().Primary.MatchesMusicLink);
    }

    [Test]
    public void DemoTargetStillMatchesWhenTheCardMovesDemoIntoABadge()
    {
        var target = Target with { Title = "Creep (Demo)", Version = RecordingVersion.Demo };
        var results = OnlineResults.Empty with { Tracks = [Card("a", "Creep - Demo")] };
        Assert.That(target.MarkTrack(results).Tracks.Single().Primary.MatchesMusicLink);
    }

    [TestCase("Here Comes The Sun - Remastered 2009")]
    [TestCase("Here Comes The Sun (2011 Remaster)")]
    public void EditionCleaning(string title)
    {
        Assert.That(RecordingMatcher.CleanEdition(title), Is.EqualTo("Here Comes The Sun"));
        Assert.That(RecordingMatcher.VersionOf(title), Is.EqualTo(RecordingVersion.Remaster));
    }

    [Test]
    public void AlbumRequiresTheSameArtistTitleAndCloseCount()
    {
        var target = Target with { Kind = MusicLinkKind.Album, Title = "OK Computer", TrackCount = 12 };
        var results = OnlineResults.Empty with
        {
            Albums =
            [
                new(Raws.Album("a", "OK Computer", "Other"), OwnedMark.None),
                new(Raws.Album("b", "OK Computer", "Radiohead") with { TrackCount = 15 }, OwnedMark.None),
                new(Raws.Album("c", "Kid A", "Radiohead"), OwnedMark.None),
                new(Raws.Album("d", "OK COMPUTER - Deluxe Edition", "radiohead") with { TrackCount = 10 }, OwnedMark.None),
            ],
        };
        Assert.That(target.AlbumCandidates(results).Single().Id, Is.EqualTo("d"));
    }

    [Test]
    public async Task IsrcSurvivesEnqueuingExtractionAndPublication()
    {
        await using var harness = await DownloadHarness.CreateAsync();
        var result = Target.MarkTrack(OnlineResults.Empty with { Tracks = [Card("abc", "Creep")] });
        var request = NetworkDownloads.Track(result.Tracks.Single().Primary);
        harness.Verifier.Probe = _ => new(true, Target.DurationMs);
        var id = await harness.Coordinator.EnqueueAsync(request);
        Assert.That((await harness.JobAsync(id)).Link?.Isrc, Is.EqualTo(Target.Isrc));
        await harness.RunAsync();
        Assert.That((await harness.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(await harness.Library.Database.ReadAsync(c =>
            c.Scalar<string>("SELECT json_extract(verification_json,'$.isrc') FROM provenance WHERE source='download'")), Is.EqualTo(Target.Isrc));

        var decoder = new CopyVerificationStorageTests.Decoder();
        var verifier = new CopyVerifier(decoder, new ReplacementReviewStateTests.Conditions(), harness.Library.Time,
            harness.Library.Log.For<CopyVerifier>());
        var swaps = harness.Safety.Swaps(verifier: verifier, audio: decoder);
        var track = (await harness.JobAsync(id)).TrackId!.Value;
        var current = (await swaps.GetVersionAsync(track))!;
        var candidate = new FileSwapCandidate(track, current, harness.Safety.Stage("Other copy"))
        {
            CandidateIdentity = CopyVerdictTests.Edition with { Isrc = "GBAYE2600001" },
        };
        var review = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [candidate]));
        Assert.That(review.Reason, Is.EqualTo(FileSwapService.IsrcConflict));
    }
}
