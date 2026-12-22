using System.Text.Json;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The parser of the YouTube Music search page on answers captured from the real anonymous API (trimmed to a few rows).
/// </summary>
public sealed class InnerTubeSearchParserTests
{
    internal static JsonDocument Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "YouTubeMusic", name)));

    private static IReadOnlyList<RawResult> Parse(string name)
    {
        using var document = Fixture(name);
        return InnerTubeSearchParser.Parse(document.RootElement);
    }

    [Test]
    public void EveryKindOfResultCarriesItsPicture()
    {
        var song = Parse("hold-songs.json")[0];
        var video = Parse("hold-videos.json")[0];
        var album = Parse("rick-albums.json").First(r => r.Kind == RawKind.Album);
        var artist = Parse("rick-artists.json").First(r => r.Kind == RawKind.Artist);

        Assert.Multiple(() =>
        {
            Assert.That(song.ThumbnailUrl, Does.StartWith("https://yt3.googleusercontent.com/"), "the cover of the song");
            Assert.That(video.ThumbnailUrl, Does.StartWith("https://i.ytimg.com/vi/"), "the frame of the video");
            Assert.That(album.ThumbnailUrl, Does.StartWith("https://"), "the cover of the album");
            Assert.That(artist.ThumbnailUrl, Does.StartWith("https://"), "the photo of the artist");
        });
    }

    [Test]
    public void Songs_AreTracksOfTheCatalogueWithAlbumDurationAndViews()
    {
        var results = Parse("radiohead-songs.json");

        Assert.That(results, Has.Count.EqualTo(6));
        var creep = results[0];
        Assert.Multiple(() =>
        {
            Assert.That(creep.Kind, Is.EqualTo(RawKind.Track));
            Assert.That(creep.Ref, Is.EqualTo("YouTubeMusic:9RfVp-GhKfs"));
            Assert.That(creep.Title, Is.EqualTo("Creep"));
            Assert.That(creep.Artists, Is.EqualTo(new[] { "Radiohead" }));
            Assert.That(creep.Album, Is.EqualTo("Creep"));
            Assert.That(creep.DurationMs, Is.EqualTo(239_000));
            Assert.That(creep.Officiality, Is.EqualTo(1.0), "a catalogue song is the most official copy");
            Assert.That(creep.Popularity, Is.EqualTo(2_400_000_000));
            Assert.That(creep.ArtistId, Does.StartWith("UC"));
            Assert.That(creep.AlbumId, Does.StartWith("MPREb_"));
            Assert.That(creep.ArtistIsChannel, Is.False);
        });
    }

    [Test]
    public void Songs_InRussianKeepTheirAlphabet()
    {
        var results = Parse("kino-songs.json");

        Assert.That(results[0].Title, Is.EqualTo("Группа крови"));
        Assert.That(results[0].Artists, Is.EqualTo(new[] { "Кино" }));
        Assert.That(results.Select(r => r.Id), Is.Unique);
    }

    [Test]
    public void Videos_OfUserChannelsAreTheLeastOfficialAndNameTheUploader()
    {
        var results = Parse("radiohead-videos.json");

        Assert.That(results, Has.Count.EqualTo(5));
        Assert.That(results.Select(r => r.Officiality), Has.All.EqualTo(0.2));
        Assert.That(results.Select(r => r.ArtistIsChannel), Has.All.True);
        Assert.That(results[0].Artists, Is.EqualTo(new[] { "Christian B" }));
        Assert.That(results[0].DurationMs, Is.EqualTo(238_000));
    }

    [Test]
    public void Videos_OfAnOfficialChannelAreBetterThanAnUpload()
    {
        var results = Parse("live-videos.json");

        var official = results.Where(r => r.Officiality == 0.8).ToList();
        Assert.That(official, Is.Not.Empty);
        Assert.That(official.Select(r => r.Artists[0]), Has.All.EqualTo("Radiohead"));
        Assert.That(results.Where(r => r.Officiality == 0.2), Is.Not.Empty);
    }

    [Test]
    public void Albums_CarryTheYearAndTheTypeAndNoDuration()
    {
        var results = Parse("radiohead-albums.json");

        Assert.That(results.Select(r => r.Kind), Has.All.EqualTo(RawKind.Album));
        var ok = results.Single(r => r.Title == "OK Computer");
        Assert.That(ok.Id, Does.StartWith("MPREb_"));
        Assert.That(ok.Year, Is.EqualTo(1997));
        Assert.That(ok.ReleaseType, Is.EqualTo("Album"));
        Assert.That(ok.Artists, Is.EqualTo(new[] { "Radiohead" }));
        Assert.That(ok.DurationMs, Is.Null);
    }

    [Test]
    public void Artists_AreRowsThatOpenTheArtistPage()
    {
        var results = Parse("radiohead-artists.json");

        Assert.That(results.Select(r => r.Kind), Has.All.EqualTo(RawKind.Artist));
        Assert.That(results.Select(r => r.Title), Is.EqualTo(new[] { "Radiohead", "Thom Yorke" }));
        Assert.That(results[0].Id, Does.StartWith("UC"));
    }

    [Test]
    public void AnArtistWithoutAPage_IsNamedNextToTheLinkedOnes()
    {
        using var document = JsonDocument.Parse("""
            {"tabbedSearchResultsRenderer":{"musicResponsiveListItemRenderer":{"playlistItemData":{"videoId":"jNY_wLukVW0"},"flexColumns":[
              {"runs":[{"text":"Together"}]},
              {"runs":[{"text":"New Voice"},{"text":", "},
                {"text":"Radiohead","navigationEndpoint":{"browseEndpoint":{"browseId":"UC1","pageType":"MUSIC_PAGE_TYPE_ARTIST"}}},
                {"text":" & "},{"text":"Old Voice"},{"text":" • "},{"text":"3:59"}]}]}}}
            """);

        var result = InnerTubeSearchParser.Parse(document.RootElement).Single();

        Assert.That(result.Artists, Is.EqualTo(new[] { "New Voice", "Radiohead", "Old Voice" }));
        Assert.That((result.ArtistId, result.SourceArtistName, result.DurationMs), Is.EqualTo(("UC1", "Radiohead", (long?)239_000)), "the page is that of Radiohead");
    }

    [TestCase(" feat. ")]
    [TestCase(" ft. ")]
    [TestCase(" and ")]
    [TestCase(" & ")]
    [TestCase(", ")]
    [TestCase(", and ")]
    [TestCase(" x ")]
    public void WhatJoinsTwoArtists_IsNotAnArtist(string joint)
    {
        using var document = JsonDocument.Parse("""
            {"tabbedSearchResultsRenderer":{"musicResponsiveListItemRenderer":{"playlistItemData":{"videoId":"jNY_wLukVW0"},"flexColumns":[
              {"runs":[{"text":"Together"}]},
              {"runs":[
                {"text":"Radiohead","navigationEndpoint":{"browseEndpoint":{"browseId":"UC1","pageType":"MUSIC_PAGE_TYPE_ARTIST"}}},{"text":"JOINT"},
                {"text":"Björk","navigationEndpoint":{"browseEndpoint":{"browseId":"UC2","pageType":"MUSIC_PAGE_TYPE_ARTIST"}}},{"text":"JOINTFlorence and the Machine"}
              ]}]}}}
            """.Replace("JOINT", joint));

        var result = InnerTubeSearchParser.Parse(document.RootElement).Single();

        Assert.That(result.Artists, Is.EqualTo(new[] { "Radiohead", "Björk", "Florence and the Machine" }));
        Assert.That((result.ArtistId, result.SourceArtistName), Is.EqualTo(("UC1", (string?)null)));
    }

    // The names with a star have a page.
    [TestCase("*A| |feat.| |*B", "A,B")]
    [TestCase("*A|,| |and| |*B", "A,B")]
    [TestCase("*A| |feat. |*B", "A,B")]
    [TestCase("*A| |feat. C|, |*B", "A,C,B")]
    [TestCase("*A|, |X| & |*B", "A,X,B")]
    [TestCase("*A|,| |X| |&| |*B", "A,X,B")]
    [TestCase("*A| |x| |*B|, |And", "A,B,And")]
    [TestCase("X| |feat.| |*B", "X,B")]
    public void SpacesInRunsOfTheirOwn_DoNotMakeAnArtistOfAJoiningWord(string runs, string expected)
    {
        var line = string.Join(',', runs.Split('|').Select(run => run[0] == '*'
            ? """{"text":"NAME","navigationEndpoint":{"browseEndpoint":{"browseId":"UCNAME","pageType":"MUSIC_PAGE_TYPE_ARTIST"}}}""".Replace("NAME", run[1..])
            : """{"text":"NAME"}""".Replace("NAME", run)));
        using var document = JsonDocument.Parse("""
            {"tabbedSearchResultsRenderer":{"musicResponsiveListItemRenderer":{"playlistItemData":{"videoId":"jNY_wLukVW0"},"flexColumns":[
              {"runs":[{"text":"Together"}]},{"runs":[LINE]}]}}}
            """.Replace("LINE", line));

        var result = InnerTubeSearchParser.Parse(document.RootElement).Single();

        Assert.That(string.Join(',', result.Artists), Is.EqualTo(expected));
        Assert.That(result.ArtistId, Is.EqualTo(runs.Contains("*A") ? "UCA" : "UCB"));
    }

    [TestCase("{}")]
    [TestCase("{\"contents\":{}}")]
    public void AnAnswerWithoutTheResultTabsIsAFormatError(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Throws<InnerTubeFormatException>(() => InnerTubeSearchParser.Parse(document.RootElement));
    }

    [TestCase("3:59", 239_000)]
    [TestCase("1:02:03", 3_723_000)]
    [TestCase("0:45", 45_000)]
    public void Duration_ReadsTheClockText(string text, long expected) => Assert.That(InnerTubeSearchParser.Duration(text), Is.EqualTo(expected));

    [TestCase("not a time")]
    [TestCase("")]
    public void Duration_IsUnknownForOtherText(string text) => Assert.That(InnerTubeSearchParser.Duration(text), Is.Null);

    [TestCase("2.4B plays", 2_400_000_000)]
    [TestCase("236M views", 236_000_000)]
    [TestCase("17K plays", 17_000)]
    [TestCase("905 views", 905)]
    public void Count_ReadsTheShortenedNumber(string text, long expected) => Assert.That(InnerTubeSearchParser.Count(text), Is.EqualTo(expected));
}
