using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// Which of the results and the uploads of channels are songs of an artist.
/// </summary>
public sealed class ArtistSongRulesTests
{
    private const string Name = "Vera Quill";

    internal static RawResult Upload(string id, string title, string channelId, string channel, long seconds = 190) =>
        new(RawKind.Track, "YouTubeMusic", id, title, [channel], null, seconds * 1000, 0.2) { ArtistIsChannel = true, ChannelId = channelId };

    internal static RawResult Song(string id, string title, string page, long seconds, params string[] artists) =>
        new(RawKind.Track, "YouTubeMusic", id, title, artists, "Album", seconds * 1000, 1) { ArtistId = page };

    private static ChannelListing Channel(string id, string name, params string[] titles) =>
        new(id, name, titles.Select((title, i) => Upload(id + i, title, id, name, 120 + 10 * i)).ToList(), []);

    private static (List<string> Songs, List<string> Namesakes) Sort(string name, IReadOnlyList<RawResult> found, IReadOnlyList<ChannelListing>? channels = null,
        IReadOnlyList<KnownSong>? known = null, params string[] accounts)
    {
        var (songs, namesakes) = ArtistSongRules.Sort(new([name], known ?? [], accounts), found, channels ?? []);
        return (songs.Select(s => s.Title).ToList(), namesakes.Select(s => s.Title).ToList());
    }

    [TestCase("Vera Quill")]
    [TestCase("Vera Quill - Topic")]
    [TestCase("Vera Quill Official")]
    [TestCase("VeraQuillVEVO")]
    [TestCase("veraquillmusic")]
    public void TheChannelOfTheArtistGivesEverySongOfIt(string channel)
    {
        var (songs, _) = Sort(Name, [], [Channel("UC1", channel, "North Window", "Vera Quill - Salt", "Paper Boats (Official Video)")]);
        Assert.That(songs, Is.EqualTo(new[] { "North Window", "Vera Quill - Salt", "Paper Boats (Official Video)" }));
    }

    [Test]
    public void ASongOfTheOwnChannelWithoutACreditIsCreditedToTheArtist()
    {
        var (songs, _) = ArtistSongRules.Sort(new([Name], [], []), [], [Channel("UC1", "veraquillmusic", "North Window", "Salt - Vera Quill")]);
        Assert.That(songs.Select(s => (s.Artists[0], s.Title)), Is.EqualTo(new[] { (Name, "North Window"), ("veraquillmusic", "Vera Quill - Salt") }));
        var copy = Core.Search.Online.ResultNormalizer.Normalize(songs[1]);
        Assert.That((copy.Artists[0], copy.Title), Is.EqualTo((Name, "Salt")));
    }

    [Test]
    public void AChannelOfAnotherNameThatUploadsOnlyTheArtistIsItsOwn()
    {
        var (songs, _) = Sort(Name, [], [Channel("UC1", "northwindow", "Vera Quill - One", "Vera Quill - Two", "Vera Quill - Three", "Vera Quill - Four", "Five")]);
        Assert.That(songs, Has.Count.EqualTo(5));
    }

    [Test]
    public void ACoverByAnotherPerformerIsNeverASongOfTheArtist()
    {
        string[] own = ["Vera Quill - One", "Vera Quill - Two", "Vera Quill - Three", "Vera Quill - Four"];
        const string cover = "Vera Quill - Salt (cover by Maple)";
        Assert.That(Sort(Name, [], [Channel("UC1", "archive", [.. own, cover])]).Songs, Is.EqualTo(own), "an archive of the artist");
        Assert.That(Sort(Name, [], [Channel("UC1", Name, [.. own, cover, "Torch (cover)", "Torch (cover by Vera Quill)"])]).Songs,
            Is.EqualTo(own.Concat(["Torch (cover)", "Torch (cover by Vera Quill)"])), "the artist covers others on its own channel");
    }

    [Test]
    public void AnOfficialVideoIsCreditedByItsMetadata()
    {
        var video = Upload("a", "Festival 1997: Main Stage", "UCx", "Signal") with { ChannelId = null, ArtistId = "UCsignal", Officiality = 0.8 };
        Assert.That(Sort("Signal", [video]).Songs, Is.EqualTo(new[] { "Festival 1997: Main Stage" }));
        Assert.That(Sort("Signal", [video with { Title = "Interview 1997" }, video with { Id = "b", DurationMs = 20_000 }]).Songs, Is.Empty);
    }

    [Test]
    public void ASongTheCatalogOffersIsListed()
    {
        var catalog = new ArtistCatalog("m", [new("a", "Debut (Deluxe Edition)", ReleaseTypes.Album), new("b", "Signal", ReleaseTypes.Single)], 2, []);
        Core.Search.Online.TrackCard Card(RawResult raw)
        {
            var builder = new Core.Search.Online.OnlineResultsBuilder(0, string.Empty);
            builder.Add(raw);
            return builder.Publish().Tracks.Single();
        }

        Assert.Multiple(() =>
        {
            Assert.That(ArtistSongRules.IsListed(catalog, Card(Song("a", "Salt", "UCv", 200, Name) with { Album = "Debut" })), Is.True);
            Assert.That(ArtistSongRules.IsListed(catalog, Card(Upload("b", "Vera Quill - Signal", "UC1", "Other"))), Is.True);
            Assert.That(ArtistSongRules.IsListed(catalog, Card(Upload("c", "Vera Quill - Signal (Live)", "UC1", "Other"))), Is.False);
            Assert.That(ArtistSongRules.IsListed(catalog, Card(Upload("d", "Vera Quill - Debut", "UC1", "Other"))), Is.False, "a song named as an album");
            Assert.That(ArtistSongRules.IsListed(catalog, Card(Song("e", "Dusk", "UCv", 200, Name) with { Album = null })), Is.False);
        });
    }

    [Test]
    public void AMixedChannelGivesOnlyTheUploadsThatCreditTheArtist()
    {
        var listing = Channel("UC1", "Basement Tapes", "Vera Quill - Signal", "Maple - Torch", "Dessa & Vera Quill - Duet", "Maple - Song for Vera Quill",
            "Maple feat. Vera Quill - Guest", "Maple - Guest Two (feat. Vera Quill)", "Vera Quill", "How Vera Quill writes songs", "Vera Quill - Signal (cover by Maple)",
            "Vera Quill - Signal (Slowed)", "VERA QUILL x Maple - Cross");
        var (songs, namesakes) = Sort(Name, [], [listing], null, "YouTubeMusic:UC1");
        Assert.That(songs, Is.EqualTo(new[] { "Vera Quill - Signal", "Dessa & Vera Quill - Duet", "Maple feat. Vera Quill - Guest",
            "Maple - Guest Two (feat. Vera Quill)", "VERA QUILL x Maple - Cross" }));
        Assert.That(namesakes, Is.Empty);
    }

    [Test]
    public void AnUploadOfTheOwnChannelCreditedToAnotherArtistIsLeftOut()
    {
        var (songs, _) = Sort(Name, [], [Channel("UC1", Name, "Maple - Torch", "Vera Quill - One", "Two")]);
        Assert.That(songs, Is.EqualTo(new[] { "Vera Quill - One", "Two" }));
    }

    [Test]
    public void AChannelThatOnlySharesTheNameIsJudgedByItsCredits()
    {
        var (songs, _) = Sort(Name, [], [Channel("UC1", Name, "Maple - A", "Maple - B", "Oak - C", "Pine - D", "Elm - E", "Something", "Vera Quill - F")]);
        Assert.That(songs, Is.EqualTo(new[] { "Vera Quill - F" }));
    }

    [Test]
    public void TheMetadataOfASongIsItsCreditWhateverTheTitleSays()
    {
        var (songs, _) = Sort(Name,
        [
            Song("a", "Salt", "UCa", 200, Name), Song("b", "Duet", "UCb", 201, "Maple", Name), Song("c", "Guest (feat. Vera Quill)", "UCb", 202, "Maple"),
            Song("d", "Vera Quill", "UCb", 203, "Maple"), Song("e", "Torch (Vera Quill Remix)", "UCb", 204, "Maple"), Song("f", "Long Set", "UCa", 900, Name),
        ]);
        Assert.That(songs, Is.EqualTo(new[] { "Salt", "Duet", "Guest (feat. Vera Quill)", "Long Set" }));
    }

    [Test]
    public void AnotherSpellingAndAnotherAlphabetAreTheSameArtist()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ArtistSongRules.SameName("Вера Квилл", "Vera Kvill"), Is.True);
            Assert.That(ArtistSongRules.SameName("VERA  QUILL", "vera-quill"), Is.True);
            Assert.That(ArtistSongRules.SameName("Vera Quill", "Vera Quills"), Is.False);
            Assert.That(ArtistSongRules.SameName("!!!", "!!!"), Is.True);
            Assert.That(ArtistSongRules.SameName("!!!", "???"), Is.False);
            Assert.That(ArtistSongRules.Credits(Upload("a", "Vera Quill - X", "UC", "c"), ["Вера Квилл", "Vera Quill"]), Is.True, "an alias");
            Assert.That(ArtistSongRules.Credits(Upload("a", "Salt & Stone - X", "UC", "c"), ["Salt & Stone"]), Is.True, "a name with a separator in it");
        });
    }

    [Test]
    public void AnOrdinaryWordNeedsMoreThanOneUploadOfAStranger()
    {
        RawResult[] found =
        [
            Upload("a", "Signal - How the app works", "UCx", "Tech Talks"), Upload("b", "Signal - Night", "UCy", "Basement Tapes"),
            Upload("c", "Signal - Day", "UCy", "Basement Tapes"), Upload("d", "The signal was lost", "UCz", "News"), Upload("e", "Lost Signal", "UCz", "News"),
            Song("f", "Dawn", "UCs", 180, "Signal"),
        ];
        Assert.That(Sort("Signal", found).Songs, Is.EqualTo(new[] { "Signal - Night", "Signal - Day", "Dawn" }));
        Assert.That(Sort("Signal", found, null, null, "YouTubeMusic:UCx").Songs, Is.EqualTo(new[] { "Signal - How the app works" }), "a channel the collection knows is enough");
    }

    [Test]
    public void AChannelNamedWithAnOrdinaryWordHasToBeTiedToTheMusic()
    {
        var about = Channel("UC1", "Signal", "How to make a call", "Our new stickers", "Privacy matters");
        Assert.That(Sort("Signal", [], [about]).Songs, Is.Empty);
        var music = Channel("UC1", "Signal", "Dawn", "Dusk");
        Assert.That(Sort("Signal", [Song("f", "Dawn", "UCs", 121, "Signal")], [music]).Songs, Has.Count.EqualTo(3));
        Assert.That(Sort("Signal", [], [music], [new("Dawn", 120_000)]).Songs, Has.Count.EqualTo(2));
    }

    [Test]
    public void WhatIsNotASongIsLeftOut()
    {
        var listing = new ChannelListing("UC1", Name,
        [
            Upload("a", "Song", "UC1", Name, 180), Upload("b", "Teaser of the album", "UC1", Name, 70), Upload("c", "Short", "UC1", Name, 20),
            Upload("d", "All songs", "UC1", Name, 3000), Upload("e", "Интервью о новом альбоме", "UC1", Name, 400),
            Upload("f", "Vera Quill - Podcast", "UC1", Name, 400), Upload("g", "Unknown length", "UC1", Name) with { DurationMs = null },
        ], []);
        Assert.That(Sort(Name, [], [listing]).Songs, Is.EqualTo(new[] { "Song" }));
    }

    [Test]
    public void ANamesakeIsToldApartByTheChannelOfTheCollection()
    {
        // Two artists of one name: the collection has a song of the one a mixed channel uploads, the catalogs know the other.
        var tapes = Channel("UC1", "Basement Tapes", "Vera Quill - Signal", "Maple - Torch", "Vera Quill - Engine");
        RawResult[] found =
        [
            Song("a", "Summer Club", "UCdk", 240, Name), Song("b", "Get to Shore", "UCdk", 200, Name), Upload("c", "Vera Quill - Summer Club", "UCfan", "fan", 243),
            Upload("d", "Vera Quill - Engine", "UCother", "Other", 142), Upload("e", "Vera Quill - Third", "UCother", "Other", 150),
        ];
        var (songs, namesakes) = Sort(Name, found, [tapes], [new("Signal", 120_000, "YouTubeMusic:UC10")]);
        Assert.That(songs, Is.EqualTo(new[] { "Vera Quill - Engine", "Vera Quill - Third", "Vera Quill - Signal", "Vera Quill - Engine" }),
            "a channel that shares a song with the known one belongs to the same artist");
        Assert.That(namesakes, Is.EqualTo(new[] { "Summer Club", "Get to Shore", "Vera Quill - Summer Club" }));

        Assert.That(Sort(Name, found, [tapes]).Namesakes, Is.Empty, "nothing ties any of them to the collection");
        Assert.That(Sort(Name, found, [tapes], null, "YouTubeMusic:UCdk").Songs, Does.Contain("Get to Shore"), "the owner opened the page of the other one");
        Assert.That(Sort(Name, found, [tapes], null, "YouTubeMusic:UCdk").Namesakes, Does.Contain("Vera Quill - Signal"));
    }

    [Test]
    public void ASongOfSeveralArtistsIsNotThePageOfTheFirstOfThem()
    {
        RawResult[] found = [Song("a", "Duet", "UCmaple", 200, "Maple", Name), Song("b", "Solo", "UCv", 210, Name), Song("c", "Second duet", "UCmaple", 230, "Maple", Name)];
        var (songs, namesakes) = Sort(Name, found, null, [new("Duet", 200_000)]);
        Assert.That(songs, Is.EqualTo(new[] { "Duet" }));
        Assert.That(namesakes, Is.EqualTo(new[] { "Solo", "Second duet" }));
    }

    [Test]
    public void BrokenAndHostileAnswersAreSurvived()
    {
        RawResult[] found =
        [
            Upload("a", " ", "UC1", ""), Upload("b", new string('-', 20_000), "UC1", "-"), Upload("c", "Vera Quill - " + new string('(', 5_000), "UC1", "x"),
            new(RawKind.Track, "YouTubeMusic", "d", "Vera Quill - No uploader", [], null, 180_000, 1), Song("e", "Song", "", 100, "", " "),
            new(RawKind.Album, "YouTubeMusic", "f", "Album", [Name], null, null, 1),
            Song("g", "Closed", "UCv", 100, Name) with { Restriction = SourceRestriction.SubscriptionOnly }, Song("h", "Sold", "UCv", 100, Name) with { StreamAvailable = false },
            Song("i", "Same", "UCv", 100, Name), Song("i", "Same", "UCv", 100, Name),
        ];
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.That(Sort(Name, found).Songs.Select(t => t[..Math.Min(t.Length, 24)]), Is.EqualTo(new[] { "Vera Quill - (((((((((((", "Vera Quill - No uploader", "Same" }));
        Assert.That(started.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        Assert.That(Sort("!!!", []).Songs, Is.Empty);
    }

    [Test]
    public void TheListIsLimited()
    {
        var many = Enumerable.Range(0, 400).Select(i => Song("s" + i, "Song number " + i, "UCv", 100 + i, Name)).ToList();
        Assert.That(Sort(Name, many).Songs, Has.Count.EqualTo(ArtistSongRules.Limit));
    }

    [Test]
    public void ACatalogIsPoorWhenItKnowsFewSongsOrNoneOfTheCollection()
    {
        static CatalogRelease Release(string title, ReleaseTypes type) => new(title, title, type);
        var one = new ArtistCatalog("m", [Release("Signal", ReleaseTypes.Single), Release("Debut", ReleaseTypes.Album)], 2, []);
        var rich = new ArtistCatalog("m", [Release("Debut", ReleaseTypes.Album), Release("Second", ReleaseTypes.Album), Release("Third", ReleaseTypes.Ep)], 3, []);
        Assert.Multiple(() =>
        {
            Assert.That(ArtistSongRules.IsPoor(new(null, [], 0, []), []), Is.True);
            Assert.That(ArtistSongRules.IsPoor(one, [new("x", null, null, "Debut")]), Is.True);
            Assert.That(ArtistSongRules.IsPoor(rich, [new("x", null, null, "Debut"), new("y", null, null, "Bootleg")]), Is.False);
            Assert.That(ArtistSongRules.IsPoor(rich, []), Is.False);
            Assert.That(ArtistSongRules.IsPoor(rich, [new("Signal", null, null, "Signal")]), Is.True, "the catalog of a namesake");
            Assert.That(ArtistSongRules.IsPoor(new(null, [], 0, [new(new("a", "Vera Quill", null, null, null, null, null, null, 100), [])]), []), Is.False, "the owner chooses the artist first");
        });
    }
}
