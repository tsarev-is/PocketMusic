using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Sources;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// Titles of the network results: noise, version marks and the cluster of one recording.
/// </summary>
public sealed class NormalizationTests
{
    private static NormalizedCopy Normal(string title, string artist = "Radiohead", bool channel = false, long? duration = 239_000, double officiality = 1.0) =>
        ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", Guid.NewGuid().ToString("N")[..11], title, [artist], null, duration, officiality) { ArtistIsChannel = channel });

    [TestCase("Creep (Official Video)", "Creep")]
    [TestCase("Creep [HD]", "Creep")]
    [TestCase("Creep (Official Music Video) [4K]", "Creep")]
    [TestCase("Creep (Lyrics)", "Creep")]
    [TestCase("Hold Me In Your Arms (Official Video) [4K Remaster]", "Hold Me In Your Arms")]
    [TestCase("Hold Me In Your Arms (Official Music Video)", "Hold Me In Your Arms")]
    [TestCase("Hold Me In Your Arms [Official Video] (4K Remastered)", "Hold Me In Your Arms")]
    [TestCase("Hold Me In Your Arms (Lyrics)", "Hold Me In Your Arms")]
    [TestCase("Creep #radiohead #90s", "Creep")]
    [TestCase("Creep 🎵", "Creep")]
    [TestCase("Группа крови (Official Audio)", "Группа крови")]
    [TestCase("\"Karma Police\"", "Karma Police")]
    public void Title_LosesTheNoiseOfUploads(string raw, string expected) => Assert.That(Normal(raw).Title, Is.EqualTo(expected));

    [Test]
    public void Title_OfAChannelUploadIsSplitIntoArtistAndTrack()
    {
        var copy = Normal("Radiohead - Creep [HD]", "ExoArchive", channel: true);

        Assert.That(copy.Title, Is.EqualTo("Creep"));
        Assert.That(copy.Artists, Is.EqualTo(new[] { "Radiohead" }));
    }

    [Test]
    public void Title_OfACatalogueSongIsNotSplit()
    {
        var copy = Normal("Hyper - Ballad", "Radiohead");

        Assert.That(copy.Title, Is.EqualTo("Hyper - Ballad"));
        Assert.That(copy.Artists, Is.EqualTo(new[] { "Radiohead" }));
    }

    [Test]
    public void Guests_MoveFromTheTitleToTheArtists()
    {
        var copy = Normal("Everything in Its Right Place (feat. Thom Yorke)", "Radiohead");

        Assert.That(copy.Title, Is.EqualTo("Everything in Its Right Place"));
        Assert.That(copy.Artists, Is.EqualTo(new[] { "Radiohead", "Thom Yorke" }));
    }

    [TestCase("Karma Police - Live at Glastonbury 2003", RecordingVersion.Live)]
    [TestCase("Karma Police (Live)", RecordingVersion.Live)]
    [TestCase("Karma Police (Remix)", RecordingVersion.Remix)]
    [TestCase("Karma Police (Acoustic)", RecordingVersion.Acoustic)]
    [TestCase("Karma Police (Remastered 2009)", RecordingVersion.Remaster)]
    [TestCase("Karma Police (Extended Mix)", RecordingVersion.Extended)]
    [TestCase("Karma Police (Radio Edit)", RecordingVersion.RadioEdit)]
    [TestCase("Karma Police (sped up)", RecordingVersion.Altered)]
    [TestCase("Karma Police (cover)", RecordingVersion.Cover)]
    [TestCase("Группа крови (акустическая версия)", RecordingVersion.Acoustic)]
    [TestCase("Группа крови (ремикс)", RecordingVersion.Remix)]
    [TestCase("Группа крови (расширенная версия)", RecordingVersion.Extended)]
    public void Version_IsRecognizedInEnglishAndRussian(string title, RecordingVersion expected) =>
        Assert.That(Normal(title).Version.HasFlag(expected), Is.True, title);

    [Test]
    public void Version_OfAVideoRemasteredInPictureIsStillTheOriginalRecording() =>
        Assert.That(Normal("Hold Me In Your Arms (Official Video) [4K Remaster]").Version, Is.EqualTo(RecordingVersion.Original));

    [Test]
    public void Version_OfARemasteredSoundIsKept() =>
        Assert.That(Normal("Hold Me In Your Arms (2022 Remaster)").Version.HasFlag(RecordingVersion.Remaster), Is.True);

    [Test]
    public void Version_OfAPlainTrackIsOriginal() => Assert.That(Normal("Karma Police").Version, Is.EqualTo(RecordingVersion.Original));

    [Test]
    public void Labels_NameEveryFlagForTheBadges()
    {
        var version = RecordingVersion.Live | RecordingVersion.Remaster;

        Assert.That(VersionLabels.Of(version), Is.EquivalentTo(new[] { "LIVE", "REMASTER" }));
        Assert.That(VersionLabels.Of(RecordingVersion.Extended), Is.EqualTo(new[] { "EXTENDED" }));
        Assert.That(VersionLabels.Of(RecordingVersion.RadioEdit), Is.EqualTo(new[] { "RADIO EDIT" }));
        Assert.That(VersionLabels.Of(RecordingVersion.Original), Is.Empty);
    }

    [Test]
    public void Cluster_OfOfficialSongClipAndReuploadIsOneRecording()
    {
        var song = Normal("Creep", "Radiohead", duration: 239_000);
        var clip = Normal("Creep (Official Video)", "Radiohead", duration: 238_500, officiality: 0.8);
        var reupload = Normal("Radiohead - Creep [HD]", "ExoArchive", channel: true, duration: 240_000, officiality: 0.2);

        Assert.That(RecordingClusterer.SameRecording(song, clip), Is.True);
        Assert.That(RecordingClusterer.SameRecording(song, reupload), Is.True, "a clip may be a few seconds longer than the audio");
    }

    [Test]
    public void Cluster_OfTheReleaseAudioAndTheOfficialVideoWithAnIntroIsOneRecording()
    {
        var song = Normal("Hold Me in Your Arms", "Rick Astley", duration: 274_000);
        var video = Normal("Hold Me In Your Arms (Official Video) [4K Remaster]", "Rick Astley", channel: true, duration: 264_000, officiality: 0.8);
        var upload = Normal("Rick Astley - Hold Me In Your Arms", "Somebody", channel: true, duration: 264_000, officiality: 0.2);

        Assert.That(RecordingClusterer.SameRecording(song, video), Is.True, "the video and the audio differ by ten seconds");
        Assert.That(RecordingClusterer.SameRecording(song, upload), Is.False, "an upload of somebody else keeps the narrow tolerance");
    }

    [Test]
    public void Cluster_KeepsALiveVersionApart()
    {
        var song = Normal("Karma Police", duration: 261_000);
        var live = Normal("Karma Police (Live at Glastonbury)", duration: 262_000);

        Assert.That(RecordingClusterer.SameRecording(song, live), Is.False);
    }

    [Test]
    public void Cluster_KeepsADifferentLengthApart()
    {
        var song = Normal("Creep", duration: 239_000);
        var longer = Normal("Creep", duration: 261_000);

        Assert.That(RecordingClusterer.SameRecording(song, longer), Is.False);
    }

    [Test]
    public void Cluster_OfDifferentTracksIsNotOne()
    {
        Assert.That(RecordingClusterer.SameRecording(Normal("Creep"), Normal("Let Down", duration: 239_000)), Is.False);
        Assert.That(RecordingClusterer.SameRecording(Normal("Creep", "Radiohead"), Normal("Creep", "Stone Temple Pilots")), Is.False);
    }

    [Test]
    public void Cluster_OfTheSameMusicBrainzRecordingIsOne()
    {
        var a = Normal("Creep") with { Mbid = "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11" };
        var b = Normal("Creep - Radiohead", "Somebody", duration: 400_000) with { Mbid = "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11" };

        Assert.That(RecordingClusterer.SameRecording(a, b), Is.True);
    }

    [Test]
    public void Cluster_OfTheSameMusicBrainzRecordingButAnotherVersionIsNotOne()
    {
        var a = Normal("Creep") with { Mbid = "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11" };
        var live = Normal("Creep (Live)") with { Mbid = "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11" };

        Assert.That(RecordingClusterer.SameRecording(a, live), Is.False, "the version decides before the identifier");
    }

    [Test]
    public void Cluster_OfCopiesThatOnlyShareATitleIsNotOne()
    {
        var known = Normal("Creep");
        var titleOnly = Normal("Creep", "", duration: null);

        Assert.That(RecordingClusterer.SameRecording(known, titleOnly), Is.False, "neither the artist nor the length corroborates the title");
    }

    [TestCase("Creep (clean version)", "Creep (clean version)")]
    [TestCase("Love Story (Taylor's Version)", "Love Story (Taylor's Version)")]
    [TestCase("All Too Well (10 Minute Version)", "All Too Well (10 Minute Version)")]
    [TestCase("Creep [Rough Edit]", "Creep [Rough Edit]")]
    [TestCase("Creep (Album Version)", "Creep")]
    [TestCase("Creep (Radio Edit)", "Creep")]
    [TestCase("Creep [25th Anniversary Edition]", "Creep")]
    [TestCase("Creep - Remastered Version", "Creep")]
    [TestCase("Creep - 2003 Remastered Version", "Creep")]
    [TestCase("Creep - Mono Version", "Creep")]
    [TestCase("Creep - Mono / Remastered 2012", "Creep")]
    [TestCase("Creep - Mono / Live", "Creep - Live")]
    [TestCase("Creep - Remastered 2012 - Remix", "Creep - Remix")]
    [TestCase("Creep - Live / Remix", "Creep - Live / Remix")]
    [TestCase("Creep (Single Version)", "Creep")]
    [TestCase("Creep (Piano Version)", "Creep (Piano Version)")]
    [TestCase("Creep (Live Version)", "Creep (Live Version)")]
    [TestCase("Creep (Acoustic Version)", "Creep (Acoustic Version)")]
    public void CleaningEditionNotesPreservesDistinctRecordings(string title, string expected) =>
        Assert.That(RecordingMatcher.CleanEdition(title), Is.EqualTo(expected));

    [Test]
    public void Cluster_OnCapturedPagesJoinsTheSongWithItsUploadsAndNotWithTheLiveClip()
    {
        using var songs = InnerTubeSearchParserTests.Fixture("radiohead-songs.json");
        using var videos = InnerTubeSearchParserTests.Fixture("radiohead-videos.json");
        var song = ResultNormalizer.Normalize(InnerTubeSearchParser.Parse(songs.RootElement)[0]);
        var clips = InnerTubeSearchParser.Parse(videos.RootElement).Select(ResultNormalizer.Normalize).ToList();

        var same = clips.Where(c => RecordingClusterer.SameRecording(song, c)).Select(c => c.Raw.Id).ToList();

        Assert.That(same, Does.Contain("X7C7EuVygho"), "Radiohead - Creep (clean version) (Lyrics)");
        Assert.That(same, Does.Contain("CZnj4pbYdmw"), "Radiohead - Creep [HD]");
        Assert.That(same, Does.Not.Contain("US0CUegPr3g"), "Radiohead - Creep (Best live performance)");
    }
}
