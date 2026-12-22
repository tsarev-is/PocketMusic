using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// One recording, album or artist of several sources in one place; the reason of «Есть копия лучше»; the filters and the copy of a fragment.
/// </summary>
public sealed class FederatedMergingTests
{
    private static RawResult Track(string source, string id, string title, string artist, long? durationMs = 290_000, AudioFormat? format = null,
        double? officiality = null, string? path = null, PeerState? peer = null) =>
        new(RawKind.Track, source, id, title, [artist], "In Rainbows", durationMs, officiality ?? source switch
        {
            "YouTubeMusic" or "Bandcamp" => Officiality.Release,
            "SoundCloud" => Officiality.Reupload,
            _ => Officiality.TaggedFile,
        }) { Format = format, FilePath = path, Peer = peer };

    private static RawResult File(string id, string path, AudioFormat format, long? durationMs = 290_000, PeerState? peer = null) =>
        new RawResult(RawKind.Track, "Soulseek", id, "", [], null, durationMs, Officiality.OfFile(false)) { FilePath = path, Format = format, Peer = peer };

    private static RawResult Album(string source, string id, string title, string artist, int? year, int? tracks, double officiality = Officiality.Release,
        string? path = null) =>
        new(RawKind.Album, source, id, title, [artist], null, null, officiality) { Year = year, TrackCount = tracks, FilePath = path };

    private static RawResult Artist(string source, string id, string name, bool label = false) =>
        new(RawKind.Artist, source, id, name, [name], null, null, Officiality.Release) { ArtistId = id, IsLabel = label };

    // ---------- Recordings ----------

    [TestCase("A, B")]
    [TestCase("A & B")]
    [TestCase("A feat. B")]
    public void CompleteCreditsMatchInEitherOrderOfArrival(string joined)
    {
        var first = Track("YouTubeMusic", "y", "Signal", "A") with { Artists = ["A", "B"] };
        var second = Track("SoundCloud", "s", "Signal", joined);
        Assert.That(RecordingMatcher.ArtistSimilarity(first.Artists, second.Artists), Is.EqualTo(1));
        Assert.That(RecordingMatcher.ArtistSimilarity(second.Artists, first.Artists), Is.EqualTo(1));
        foreach (var (a, b) in new[] { (first, second), (second, first) })
        {
            var builder = new OnlineResultsBuilder(1, "signal");
            builder.Add(a);
            builder.Add(b);
            Assert.That(builder.Publish().Tracks, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void SharingOnlyAGuestCannotJoinTwoRecordings()
    {
        var a = ResultNormalizer.Normalize(Track("YouTubeMusic", "y", "Signal", "A") with { Artists = ["A", "Shared guest"] });
        var b = ResultNormalizer.Normalize(Track("SoundCloud", "s", "Signal", "C") with { Artists = ["C", "Shared guest"] });
        Assert.That(RecordingClusterer.SameRecording(a, b), Is.False);
        Assert.That(RecordingClusterer.SameRecording(b, a), Is.False);
        Assert.That(RecordingMatcher.ArtistSimilarity(a.Artists, ["Shared guest"]), Is.LessThan(RecordingClusterer.ArtistThreshold));
        Assert.That(RecordingClusterer.SameRecording(a with { ArtistFields = ["Folder"] }, b), Is.False);
    }

    [Test]
    public void OneRecordingOfThreeSourcesIsOneCardWithTwoOtherCopies()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead", format: new AudioFormat("opus", 160)));
        builder.Add(Track("SoundCloud", "s", "Reckoner", "Radiohead", 291_000, new AudioFormat("mp3", 128)));
        builder.Add(File("k", @"Music\Radiohead\In Rainbows (2007)\06 - Reckoner.mp3", new AudioFormat("mp3", 320), 289_500, new PeerState(true, 0, 400))
            with { SizeBytes = 11_600_000 });

        var card = builder.Publish().Tracks.Single();

        Assert.That(card.Primary.Raw.Source, Is.EqualTo("YouTubeMusic"));
        Assert.That(card.Alternatives.Select(c => c.Raw.Source), Is.EquivalentTo(new[] { "SoundCloud", "Soulseek" }));
        Assert.That(card.Alternatives.Single(c => c.Raw.Source == "Soulseek").Raw.SizeBytes, Is.EqualTo(11_600_000));
    }

    [Test]
    public void FileOfASoulseekPeerJoinsTheCardOfItsRecordingAsAnOtherCopy()
    {
        var hit = Sources.Soulseek.SoulseekFixture.Hit(path: @"Music\Radiohead\In Rainbows (2007)\06 - Radiohead - Reckoner.mp3", speed: 400 * 1024);
        hit = hit with { File = hit.File with { Seconds = 290 } };
        var soulseek = Core.Sources.Soulseek.SoulseekSearch.ToRaw(hit, true);
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead", format: new AudioFormat("opus", 160)));
        builder.Add(soulseek);

        var card = builder.Publish().Tracks.Single();
        var file = card.Alternatives.Single();

        Assert.That(card.Primary.Raw.Source, Is.EqualTo("YouTubeMusic"), "a file of a peer is never official");
        Assert.That(file.Raw.Source, Is.EqualTo("Soulseek"));
        Assert.That(file.Raw.Officiality, Is.LessThan(Officiality.Release));
        Assert.That(file.Raw.Peer, Is.EqualTo(new PeerState(true, 0, 400)), "its slot, queue and speed feed the availability of stage 2");
        Assert.That(file.Raw.SizeBytes, Is.EqualTo(hit.File.Size));
    }

    [Test]
    public void SameTitleOfTwoArtistsInTwoSourcesIsTwoCards()
    {
        var builder = new OnlineResultsBuilder(1, "creep");
        builder.Add(Track("YouTubeMusic", "y", "Creep", "Radiohead", 239_000));
        builder.Add(Track("SoundCloud", "s", "Creep", "TLC", 239_000));

        Assert.That(builder.Publish().Tracks, Has.Count.EqualTo(2));
    }

    [Test]
    public void FileWithoutDurationJoinsTheCardUnchecked()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead"));
        builder.Add(File("k", @"Radiohead\In Rainbows\06 - Reckoner.flac", new AudioFormat("flac", null), durationMs: null));

        var card = builder.Publish().Tracks.Single();
        var file = card.Copies.Single(c => c.Raw.Source == "Soulseek");

        Assert.That(file.DurationKnown, Is.False, "the copy is shown with «длительность не проверена»");
    }

    [Test]
    public void FileWithoutDurationAndAnotherTitleIsNotJoined()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead"));
        builder.Add(File("k", @"Radiohead\In Rainbows\07 - House of Cards.flac", new AudioFormat("flac", null), durationMs: null));

        Assert.That(builder.Publish().Tracks, Has.Count.EqualTo(2));
    }

    [Test]
    public void ArtistOfAFileIsReadFromItsFolder()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead"));
        builder.Add(File("k", @"Music\Radiohead\In Rainbows\06 Reckoner.mp3", new AudioFormat("mp3", 320)));

        Assert.That(builder.Publish().Tracks.Single().Copies.Count(), Is.EqualTo(2));
    }

    [Test]
    public void CopyWhoseDurationDiffersFromTheRecordingIsNotJoinedByItsMbid()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead"), "mbid-1", 290_000);
        builder.Add(Track("SoundCloud", "s", "Reckoner (Extended)", "Radiohead", 420_000), "mbid-1", 290_000);

        var cards = builder.Publish().Tracks;
        Assert.That(cards, Has.Count.EqualTo(2));
        Assert.That(cards.Single(c => c.Primary.Raw.Source == "SoundCloud").Primary.DurationDiffers, Is.True);
    }

    [Test]
    public void LateOfficialCopyMarksTheCardWithOfficiality()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(File("k", @"Radiohead\In Rainbows\06 - Reckoner.mp3", new AudioFormat("mp3", 320)) with { FullTags = true, Officiality = Officiality.TaggedFile });
        builder.Publish();
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead", format: new AudioFormat("opus", 160)));

        var card = builder.Publish().Tracks.Single();

        Assert.That(card.Primary.Raw.Source, Is.EqualTo("Soulseek"), "the shown copy stays");
        Assert.That(card.HasBetterCopy, Is.True);
        Assert.That(card.BetterReason, Is.EqualTo(BetterCopyReason.Officiality));
    }

    [Test]
    public void LateCopyOfHigherQualityMarksTheCardWithQuality()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(File("a", @"Radiohead\In Rainbows\06 - Reckoner.mp3", new AudioFormat("mp3", 128)));
        builder.Publish();
        builder.Add(File("b", @"Radiohead - In Rainbows\06 Reckoner.mp3", new AudioFormat("mp3", 320)));

        var card = builder.Publish().Tracks.Single();

        Assert.That(card.HasBetterCopy, Is.True);
        Assert.That(card.BetterReason, Is.EqualTo(BetterCopyReason.Quality));
    }

    [Test]
    public void LateCopyThatIsOnlyMoreAvailableDoesNotMarkTheCard()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(File("a", @"Radiohead\In Rainbows\06 - Reckoner.mp3", new AudioFormat("mp3", 320), peer: new PeerState(false, 40, 100)));
        builder.Publish();
        builder.Add(File("b", @"Radiohead - In Rainbows\06 Reckoner.mp3", new AudioFormat("mp3", 320), peer: new PeerState(true, 0, 100)));

        Assert.That(builder.Publish().Tracks.Single().HasBetterCopy, Is.False);
    }

    [Test]
    public void TitleAndDurationWithoutAnArtistDoNotMakeOneRecording()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead"));
        builder.Add(new RawResult(RawKind.Track, "Soulseek", "t", "Reckoner", [], null, 290_000, Officiality.OfFile(false)) { FilePath = "Reckoner.mp3" });

        Assert.That(builder.Publish().Tracks, Has.Count.EqualTo(2), "a file that names no artist is not proven to be the same recording");
    }

    [Test]
    public void ChainOfCloseDurationsDoesNotGrowIntoOneCard()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("SoundCloud", "a", "Reckoner", "Radiohead", 290_000));
        builder.Add(Track("SoundCloud", "b", "Reckoner", "Radiohead", 292_500));
        builder.Add(Track("SoundCloud", "c", "Reckoner", "Radiohead", 295_000));

        var cards = builder.Publish().Tracks;

        Assert.That(cards, Has.Count.EqualTo(2), "c is close to b but not to a, so it may not join their card");
        Assert.That(cards.Single(c => c.Copies.Count() == 2).Copies.Select(c => c.Raw.Id), Is.EquivalentTo(new[] { "a", "b" }));
    }

    [Test]
    public void CopyThatCannotBePlayedIsNotTheShownOne()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("Bandcamp", "b", "Reckoner", "Radiohead", format: new AudioFormat("mp3", 128)) with { StreamAvailable = false });
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead"));

        var card = builder.Publish().Tracks.Single();

        Assert.That(card.Primary.Raw.Source, Is.EqualTo("YouTubeMusic"), "a Bandcamp track without a stream counts as unavailable");
    }

    [Test]
    public void LiveFileShowsThePlainTitleWithTheLiveLabel()
    {
        var copy = ResultNormalizer.Normalize(new RawResult(RawKind.Track, "Soulseek", "t", "", [], null, null, Officiality.OfFile(false))
            { FilePath = "Исполнитель - Песня (концерт).mp3" });

        Assert.That(copy.Title, Is.EqualTo("Песня"));
        Assert.That(copy.Artists, Is.EqualTo(new[] { "Исполнитель" }));
        Assert.That(copy.Version, Is.EqualTo(RecordingVersion.Live));
    }

    // ---------- Albums and artists ----------

    [Test]
    public void AlbumOfBandcampAndAFolderOfSoulseekIsOneCardWithTheFullnessOfEach()
    {
        var builder = new OnlineResultsBuilder(1, "in rainbows");
        builder.Add(Album("Bandcamp", "b", "In Rainbows", "Radiohead", 2007, 10));
        builder.Add(Album("Soulseek", "f", "In Rainbows", "Radiohead", 2007, 9, Officiality.TaggedFile, @"Music\Radiohead\In Rainbows (2007)"));

        var album = builder.Publish().Albums.Single();

        Assert.That(album.Sources.Select(s => s.Source), Is.EqualTo(new[] { "Bandcamp", "Soulseek" }));
        Assert.That(album.Total, Is.EqualTo(10), "the official release tells how many tracks the edition has");
        Assert.That(album.Complete, Is.True);
    }

    [Test]
    public void TwoFoldersOfPeersAreCopiesOfOneAlbum()
    {
        var builder = new OnlineResultsBuilder(1, "in rainbows");
        builder.Add(Album("Soulseek", "f1", "In Rainbows", "Radiohead", 2007, 10, Officiality.TaggedFile, @"a\Radiohead\In Rainbows"));
        builder.Add(Album("Soulseek", "f2", "In Rainbows", "Radiohead", 2007, 7, Officiality.TaggedFile, @"b\Radiohead - In Rainbows"));

        var album = builder.Publish().Albums.Single();
        Assert.That(album.Sources, Has.Count.EqualTo(2));
        Assert.That(album.Total, Is.Null, "without an official release nothing tells the number of tracks of the edition");
    }

    [Test]
    public void TwoReleasesOfOneSiteOrYearsApartStayApart()
    {
        var builder = new OnlineResultsBuilder(1, "in rainbows");
        builder.Add(Album("YouTubeMusic", "y1", "In Rainbows", "Radiohead", 2007, 10));
        builder.Add(Album("YouTubeMusic", "y2", "In Rainbows", "Radiohead", 2007, 18));
        builder.Add(Album("Bandcamp", "b", "In Rainbows", "Radiohead", 2016, 10));

        Assert.That(builder.Publish().Albums, Has.Count.EqualTo(3));
    }

    [Test]
    public void AlbumWithoutAKnownNumberOfTracksIsNotComplete()
    {
        var builder = new OnlineResultsBuilder(1, "in rainbows");
        builder.Add(Album("Bandcamp", "b", "In Rainbows", "Radiohead", 2007, null));
        builder.Add(Album("YouTubeMusic", "y", "In Rainbows", "Radiohead", 2007, null));

        var album = builder.Publish().Albums.Single();
        Assert.That(album.Total, Is.Null);
        Assert.That(album.Complete, Is.False);
    }

    [Test]
    public void ArtistOfThreeSourcesIsOneRow()
    {
        var builder = new OnlineResultsBuilder(1, "radiohead");
        builder.Add(Artist("YouTubeMusic", "UC1", "Radiohead"));
        builder.Add(Artist("Bandcamp", "b1", "Radiohead"));
        builder.Add(Artist("SoundCloud", "s1", "radiohead"));
        builder.Add(Artist("Bandcamp", "l1", "Radiohead", label: true));

        var artists = builder.Publish().Artists;

        Assert.That(artists, Has.Count.EqualTo(2), "the label stays apart");
        Assert.That(artists[0].AllSources.Select(a => a.Source), Is.EqualTo(new[] { "YouTubeMusic", "Bandcamp", "SoundCloud" }));
    }

    [Test]
    public void ArtistIsJoinedAcrossTheAlphabets()
    {
        var builder = new OnlineResultsBuilder(1, "splean");
        builder.Add(Artist("YouTubeMusic", "UC1", "Сплин"));
        builder.Add(Artist("SoundCloud", "s1", "Splin"));

        Assert.That(builder.Publish().Artists, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ArtistIsJoinedByAnAliasThePhoneKnows()
    {
        await using var library = await PocketMusic.Tests.Library.TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(c =>
        {
            using var command = c.CreateCommand();
            command.CommandText = """
                INSERT INTO artist(id,name,name_norm,sort_name,mbid) VALUES(1,'Сплин','сплин','0',' M');
                INSERT INTO artist_alias(mbid,name,name_norm) VALUES(' M','Splean','splean');
                """;
            return command.ExecuteNonQuery();
        });
        var sources = new[] { ("YouTubeMusic", "Сплин"), ("SoundCloud", "Splean") }.Select(s => new FakeSource
            { Id = s.Item1, DisplayName = s.Item1, Results = _ => [Artist(s.Item1, "x" + s.Item1, s.Item2)] }).ToList();
        var results = await OnlineRig.RunAsync(OnlineRig.Create(library, sources, aliases: new PocketMusic.Core.Sources.LibraryArtistAliases(library.Database)), "splean");
        Assert.That(results.Artists, Has.Count.EqualTo(1));
    }

    [Test]
    public void AmbiguousArtistIsOneRowForEachArtistOfMusicBrainz()
    {
        var builder = new OnlineResultsBuilder(1, "nirvana");
        var result = Artist("YouTubeMusic", "UC1", "Nirvana");
        builder.Add(result);
        builder.SetArtistCards(result.Ref, OnlineSearch.ArtistCards(result, [],
            [new("mb-us", "US, 1987–1994", "Group"), new("mb-gb", "GB, 1965–1971", "Group")]));

        var artists = builder.Publish().Artists;

        Assert.That(artists.Select(a => a.Note), Is.EqualTo(new[] { "группа, US, 1987–1994", "группа, GB, 1965–1971" }));
        Assert.That(artists.Select(a => a.Key).Distinct().Count(), Is.EqualTo(2));
        Assert.That(artists.Select(a => a.Mbid), Is.EqualTo(new[] { "mb-us", "mb-gb" }));
    }

    [Test]
    public void SingleArtistOfMusicBrainzLeavesOneRow()
    {
        var builder = new OnlineResultsBuilder(1, "radiohead");
        var result = Artist("YouTubeMusic", "UC1", "Radiohead");
        builder.Add(result);
        builder.SetArtistCards(result.Ref, OnlineSearch.ArtistCards(result, [], [new("mb", "группа, GB")]));

        var card = builder.Publish().Artists.Single();
        Assert.That(card.Detail, Is.Null);
        Assert.That(card.Placeholder, Is.EqualTo(ArtworkPlaceholders.ForArtist("Radiohead", "mb")));
    }

    // ---------- Filters ----------

    private static OnlineResults Mixed()
    {
        var builder = new OnlineResultsBuilder(1, "radiohead");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead", format: new AudioFormat("opus", 160)));
        builder.Add(File("k", @"Radiohead\In Rainbows\06 - Reckoner.mp3", new AudioFormat("mp3", 320)));
        builder.Add(File("k2", @"Radiohead\In Rainbows\06 - Reckoner.flac", new AudioFormat("flac", null)));
        builder.Add(Track("YouTubeMusic", "y2", "Nude", "Radiohead", 255_000, new AudioFormat("opus", 160)));
        builder.Add(Album("Bandcamp", "b", "In Rainbows", "Radiohead", 2007, 10));
        builder.Add(Album("Soulseek", "f", "In Rainbows", "Radiohead", 2007, 9, Officiality.TaggedFile, @"Radiohead\In Rainbows"));
        builder.Add(Album("YouTubeMusic", "y3", "OK Computer", "Radiohead", 1997, null));
        builder.Add(Artist("YouTubeMusic", "UC1", "Radiohead"));
        return builder.Publish();
    }

    [Test]
    public void SourceFilterKeepsCardsWithACopyOfItAndShowsItsBestCopy()
    {
        var filtered = new ResultFilter(Source: "Soulseek").Apply(Mixed());

        var card = filtered.Tracks.Single();
        Assert.That(card.Primary.Raw.Id, Is.EqualTo("k"), "the best copy of Soulseek: MP3 320 before FLAC");
        Assert.That(card.HasBetterCopy, Is.False);
        Assert.That(filtered.Albums.Select(a => a.Raw.Title), Is.EqualTo(new[] { "In Rainbows" }));
        Assert.That(filtered.Artists, Is.Empty);
    }

    [Test]
    public void SourceFilterShowsTheBestCopyOfTheSourceEvenWhenTheShownOneFits()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(File("a", @"Radiohead\In Rainbows\06 - Reckoner.mp3", new AudioFormat("mp3", 128)));
        builder.Publish();
        builder.Add(File("b", @"Radiohead - In Rainbows\06 Reckoner.mp3", new AudioFormat("mp3", 320)));
        var results = builder.Publish();
        Assert.That(results.Tracks.Single().Primary.Raw.Id, Is.EqualTo("a"), "the card keeps its shown copy");

        var card = new ResultFilter(Source: "Soulseek").Apply(results).Tracks.Single();

        Assert.That(card.Primary.Raw.Id, Is.EqualTo("b"));
        Assert.That(card.HasBetterCopy, Is.False);
    }

    [Test]
    public void FullAlbumFilterNeedsTheChosenSourceItselfInFull()
    {
        var builder = new OnlineResultsBuilder(1, "in rainbows");
        builder.Add(Album("Bandcamp", "b", "In Rainbows", "Radiohead", 2007, 10));
        builder.Add(Album("Soulseek", "f", "In Rainbows", "Radiohead", 2007, 9, Officiality.TaggedFile, @"Radiohead\In Rainbows"));
        var results = builder.Publish();

        Assert.That(new ResultFilter(Source: "Soulseek", FullAlbumOnly: true).Apply(results).Albums, Is.Empty, "Bandcamp is full, the folder is not");
        Assert.That(new ResultFilter(Source: "Bandcamp", FullAlbumOnly: true).Apply(results).Albums, Has.Count.EqualTo(1));
    }

    [Test]
    public void FolderAloneDoesNotTellTheNumberOfTracksOfTheEdition()
    {
        var builder = new OnlineResultsBuilder(1, "in rainbows");
        builder.Add(Album("Soulseek", "f", "In Rainbows", "Radiohead", 2007, 11, Officiality.TaggedFile, @"Radiohead\In Rainbows"));

        var album = builder.Publish().Albums.Single();

        Assert.That(album.Total, Is.Null, "11 files are not «11/11»");
        Assert.That(album.Complete, Is.False);
    }

    [Test]
    public void FormatFilterKeepsCardsWithACopyOfThatFormat()
    {
        var filtered = new ResultFilter(Format: "MP3").Apply(Mixed());

        Assert.That(filtered.Tracks.Single().Primary.Raw.Format!.Codec, Is.EqualTo("mp3"));
        Assert.That(filtered.Artists, Is.Empty);
    }

    [Test]
    public void FullAlbumFilterLeavesAlbumsThatOneSourceHasInFull()
    {
        var filtered = new ResultFilter(FullAlbumOnly: true).Apply(Mixed());

        Assert.That(filtered.Albums.Select(a => a.Raw.Title), Is.EqualTo(new[] { "In Rainbows" }));
        Assert.That(filtered.Tracks, Is.Empty);
        Assert.That(filtered.Artists, Is.Empty);
    }

    [Test]
    public void FilterThatFitsNothingLeavesNoCards()
    {
        var filtered = new ResultFilter(Source: "SoundCloud").Apply(Mixed());

        Assert.That(filtered.HasCards, Is.False);
        Assert.That(ResultFilter.None.Apply(Mixed()).CardCount, Is.EqualTo(Mixed().CardCount));
    }

    [Test]
    public void ChoicesOfTheFiltersComeFromTheResults()
    {
        var results = Mixed();

        Assert.That(ResultFilter.SourcesOf(results), Is.EquivalentTo(new[] { "YouTubeMusic", "Soulseek", "Bandcamp" }));
        Assert.That(ResultFilter.FormatsOf(results), Is.SupersetOf(new[] { "MP3", "FLAC", "Opus" }));
    }

    [Test]
    public async Task FilterAsksNoSource()
    {
        await using var library = await Library.TempLibrary.CreateAsync();
        var source = new FakeSource { Results = _ => [Raws.Track("a", "Reckoner", "Radiohead")] };
        var search = OnlineRig.Create(library, source);
        var results = await OnlineRig.RunAsync(search, "Reckoner");
        var calls = source.Calls.Count;

        new ResultFilter(Source: "YouTubeMusic").Apply(results);
        new ResultFilter(Format: "MP3", FullAlbumOnly: true).Apply(results);

        Assert.That(source.Calls, Has.Count.EqualTo(calls));
    }

    // ---------- The copy of a fragment ----------

    private static bool Previewable(NormalizedCopy copy) => copy.Raw.Source is "YouTubeMusic" or "SoundCloud" or "Bandcamp";

    [Test]
    public void FragmentOfACardOfSoulseekComesFromItsCopyOfYouTubeMusic()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(File("k", @"Radiohead\In Rainbows\06 - Reckoner.mp3", new AudioFormat("mp3", 320)) with { Officiality = Officiality.Release });
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead", format: new AudioFormat("opus", 160)));
        var card = builder.Publish().Tracks.Single();

        Assert.That(card.Primary.Raw.Source, Is.EqualTo("Soulseek"));
        Assert.That(PreviewChoice.CopyFor(card, Previewable)!.Raw.Source, Is.EqualTo("YouTubeMusic"));
    }

    [Test]
    public void FragmentOfACardThatHasOneIsItsOwn()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(Track("YouTubeMusic", "y", "Reckoner", "Radiohead"));
        builder.Add(Track("SoundCloud", "s", "Reckoner", "Radiohead"));
        var card = builder.Publish().Tracks.Single();

        Assert.That(PreviewChoice.CopyFor(card, Previewable), Is.SameAs(card.Primary));
    }

    [Test]
    public void CardOfFilesOnlyHasNoFragment()
    {
        var builder = new OnlineResultsBuilder(1, "reckoner");
        builder.Add(File("k", @"Radiohead\In Rainbows\06 - Reckoner.mp3", new AudioFormat("mp3", 320)));
        builder.Add(new RawResult(RawKind.Track, "Soulseek", "t", "Radiohead - Reckoner.mp3", [], null, 290_000, Officiality.TaggedFile)
            { FilePath = "Radiohead - Reckoner.mp3" });
        var card = builder.Publish().Tracks.Single();

        Assert.That(card.Copies.Count(), Is.EqualTo(2));
        Assert.That(PreviewChoice.CopyFor(card, Previewable), Is.Null);
    }
}
