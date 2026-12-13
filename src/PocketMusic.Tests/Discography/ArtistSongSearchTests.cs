using System.Text.Json;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Sources;
using static PocketMusic.Tests.Discography.ArtistSongRulesTests;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// The search for the songs of an artist outside the catalogs: whom it asks, what it remembers and how it fails.
/// </summary>
public sealed class ArtistSongSearchTests
{
    internal const string Name = "Vera Quill";
    internal const string Channel = "UCbasementtapes0000000000";
    private static readonly DiscographyArtist Artist = new(Name);

    /// <summary>
    /// The collection has «Signal», downloaded from a channel that uploads all kinds of artists.
    /// </summary>
    internal static async Task SeedAsync(DiscographyRig rig)
    {
        await rig.SeedAlbumAsync(new("x", "x", "Signal", Name, null, null, true, [new(1, 1, 1, "Signal", 195_000)]), 1);
        await rig.Work.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO provenance(file_id,source,source_id,fetched_at) SELECT id,'download','YouTubeMusic:signal00001',1 FROM file"));
        rig.Metadata.Network.Route(FakeWeb.Path("/youtubei/v1/player"), _ => FakeWeb.JsonAnswer(JsonSerializer.Serialize(new
        {
            videoDetails = new { videoId = "signal00001", channelId = Channel, author = "Basement Tapes", musicVideoType = "MUSIC_VIDEO_TYPE_UGC" },
        })));
        rig.Runtime.Reply = args => args.Where(a => a.Contains(Channel, StringComparison.Ordinal)).Select(url => Page(url,
            ("signal00001", "Vera Quill - Signal", 195), ("engine00001", "Vera Quill - Engine", 133), ("torch000001", "Maple - Torch", 200)));
    }

    internal static string Page(string url, params (string Id, string Title, int Seconds)[] entries) => JsonSerializer.Serialize(new
    {
        channel_id = Channel, channel = "Basement Tapes", webpage_url = url,
        entries = entries.Select(e => new { id = e.Id, title = e.Title, duration = e.Seconds }),
    });

    [Test]
    public async Task TheChannelOfADownloadedSongGivesTheOtherSongs()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await SeedAsync(rig);
        var youtube = new FakeSource { Results = _ => [Song("shore000001", "Get to Shore", "UCnamesake", 200, Name)] };
        var soulseek = new FakeSource { Id = SourceIds.Soulseek, Provider = OutboundProvider.Soulseek };
        var off = new FakeSource { Id = SourceIds.Bandcamp, Provider = OutboundProvider.Bandcamp, IsEnabled = false };
        var search = rig.SongSearch(youtube, soulseek, off);

        var found = await search.FindAsync(Artist, default);

        Assert.Multiple(() =>
        {
            Assert.That(found.Songs.Select(s => s.Title), Is.EqualTo(new[] { "Vera Quill - Signal", "Vera Quill - Engine" }));
            Assert.That(found.Namesakes.Select(s => s.Title), Is.EqualTo(new[] { "Get to Shore" }));
            Assert.That(youtube.Calls, Is.EqualTo(new[] { (Name, OutboundOperation.ArtistCatalog) }), "only the name goes out, as for the discography");
            Assert.That(soulseek.Calls, Is.Empty);
            Assert.That(off.Calls, Is.Empty);
            Assert.That(rig.Runtime.Calls.Single().Operation, Is.EqualTo(OutboundOperation.ArtistCatalog));
            Assert.That(rig.Runtime.Calls.Single().Arguments.TakeLast(2), Is.EqualTo(new[]
            {
                $"https://www.youtube.com/channel/{Channel}/videos", $"https://www.youtube.com/channel/{Channel}/search?query=Vera%20Quill",
            }));
        });
        var cards = await search.CardsAsync(found.Songs, default);
        Assert.That(cards.Select(c => c.Primary.Title), Is.EqualTo(new[] { "Engine" }), "the collection has the other one");
        Assert.That((await rig.Metadata.Journal.ReadAsync()).All(e => e.Operation == OutboundOperation.ArtistCatalog && !e.Blocked), Is.True);

        await search.FindAsync(Artist, default);
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == "/youtubei/v1/player"), Is.EqualTo(1), "the channel of a video is remembered");
    }

    [Test]
    public async Task WhatWasFoundIsRememberedForAWeekAndAnEmptyAnswerForADay()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var youtube = new FakeSource { Results = _ => [Song("a", "Salt", "UCv", 200, Name)] };
        var search = rig.SongSearch(youtube);
        Assert.That(await search.RememberedAsync(Artist, default), Is.Null);
        await search.FindAsync(Artist, default);
        rig.Work.Library.Time.Advance(TimeSpan.FromDays(6));
        Assert.That((await search.RememberedAsync(Artist, default))!.Songs.Single().Title, Is.EqualTo("Salt"));
        Assert.That(await search.RememberedAsync(new("Another"), default), Is.Null);
        rig.Work.Library.Time.Advance(TimeSpan.FromDays(2));
        Assert.That(await search.RememberedAsync(Artist, default), Is.Null);

        youtube.Results = _ => [];
        Assert.That((await search.FindAsync(Artist, default)).IsEmpty, Is.True);
        Assert.That(await search.RememberedAsync(Artist, default), Is.Not.Null);
        rig.Work.Library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That(await search.RememberedAsync(Artist, default), Is.Null);
    }

    [Test]
    public async Task ASourceThatFailsIsNamedAndOnlyASearchWithoutAnyAnswerFails()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var youtube = new FakeSource { Results = _ => [Song("a", "Salt", "UCv", 200, Name)] };
        var bandcamp = new FakeSource { Id = SourceIds.Bandcamp, Provider = OutboundProvider.Bandcamp, Failure = SourceFailure.Unreachable };
        var search = rig.SongSearch(youtube, bandcamp);
        var found = await search.FindAsync(Artist, default);
        Assert.That(found.Songs, Has.Count.EqualTo(1));
        Assert.That(found.FailedSources, Is.EqualTo(new[] { SourceIds.Bandcamp }));

        youtube.Failure = SourceFailure.Broken;
        Assert.That(Assert.ThrowsAsync<SourceSearchException>(() => search.FindAsync(Artist, default))!.Failure, Is.EqualTo(SourceFailure.Unreachable));
        youtube.IsEnabled = bandcamp.IsEnabled = false;
        Assert.That(Assert.ThrowsAsync<SourceSearchException>(() => search.FindAsync(Artist, default))!.Failure, Is.EqualTo(SourceFailure.Disabled));
        Assert.That(await search.IsWorthAskingAsync(Artist, new(null, [], 0, []), default), Is.False, "nobody to ask");
    }

    [Test]
    public async Task AChannelThatDoesNotAnswerLeavesWhatTheSearchFound()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await SeedAsync(rig);
        rig.Runtime.Reply = _ => throw new IOException("This channel does not have a videos tab");
        var search = rig.SongSearch(new FakeSource { Results = _ => [Song("a", "Salt", "UCv", 200, Name), Song("b", "Signal", "UCv", 195, Name)] });
        Assert.That((await search.FindAsync(Artist, default)).Songs.Select(s => s.Title), Is.EqualTo(new[] { "Salt", "Signal" }));
    }

    [Test]
    public async Task TheChannelsAnswerWhenTheSearchByTheNameDoesNot()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await SeedAsync(rig);
        var found = await rig.SongSearch(new FakeSource { Failure = SourceFailure.Broken }).FindAsync(Artist, default);
        Assert.That(found.Songs.Select(s => s.Title), Does.Contain("Vera Quill - Engine"));
        Assert.That(found.FailedSources, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ThePageOfAnArtistInASourceDoesNotSendTheDownloadsOfANamesake()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await SeedAsync(rig);
        var search = rig.SongSearch(new FakeSource { Results = _ => [Song("a", "Salt", "UCnamesake", 200, Name)] });
        var found = await search.FindAsync(Artist with { NetworkId = "UCnamesake" }, default);
        Assert.That(found.Songs.Select(s => s.Title), Is.EqualTo(new[] { "Salt" }));
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath), Has.None.EqualTo("/youtubei/v1/player"));
    }

    [Test]
    public async Task ThePicturesMayBeLoadedByThePageOfAnArtist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await SeedAsync(rig);
        var search = rig.SongSearch(new FakeSource
        {
            Results = _ => [Upload("video000001", "Vera Quill - Dawn", "UCv", "Other") with { ThumbnailUrl = "https://i.ytimg.com/vi/video000001/hq720.jpg?sqp=abc&rs=def" },
                Song("song0000001", "Dusk", "UCv", 200, Name) with { ThumbnailUrl = "https://lh3.googleusercontent.com/abc=w120-h120-l90-rj" }],
        });
        var found = await search.FindAsync(Artist, default);
        var pictures = found.Songs.Concat(found.Namesakes).Select(s => s.ThumbnailUrl).ToList();
        Assert.That(pictures, Has.Count.EqualTo(4).And.None.Null);
        Assert.That(pictures.Select(p => OutboundRegistry.HttpProvider(OutboundOperation.ArtistCatalog, new Uri(p!), HttpMethod.Get, redirect: false)),
            Has.All.EqualTo(OutboundProvider.YouTubeMusic));
    }

    [Test]
    public async Task LeavingThePageStopsTheSearch()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var youtube = new FakeSource { Gate = new() };
        var search = rig.SongSearch(youtube);
        using var page = new CancellationTokenSource();
        var running = search.FindAsync(Artist, page.Token);
        Assert.That(() => youtube.Calls, Has.Count.EqualTo(1).After(5000, 10));
        await page.CancelAsync();
        Assert.That(async () => await running, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await search.RememberedAsync(Artist, default), Is.Null);
        Assert.That(rig.Runtime.Calls, Is.Empty);
    }

    [Test]
    public async Task ACyrillicNameIsAskedForInLatinOnlyWhenItGaveNothing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var artist = new DiscographyArtist("Вера Квилл");
        var youtube = new FakeSource { Results = query => query == "Vera Kvill" ? [Song("a", "Salt", "UCv", 200, "Vera Kvill")] : [Song("b", "Other", "UCo", 200, "Maple")] };
        Assert.That((await rig.SongSearch(youtube).FindAsync(artist, default)).Songs.Single().Title, Is.EqualTo("Salt"));
        Assert.That(youtube.Calls.Select(c => c.Query), Is.EqualTo(new[] { "Вера Квилл", "Vera Kvill" }));

        var first = new FakeSource { Results = _ => [Song("a", "Соль", "UCv", 200, "Вера Квилл")] };
        await rig.SongSearch(first).FindAsync(artist, default);
        Assert.That(first.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TheAccountOfTheArtistOnSoundCloudIsReadToo()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var cloud = await SoundCloudRig.CreateAsync();
        var track = SoundCloudFixtures.Read("track-mp3.json");
        using var json = JsonDocument.Parse(track);
        var name = json.RootElement.GetProperty("user").GetProperty("username").GetString()!;
        cloud.Web.Route(u => u.AbsolutePath == "/users/77/tracks", _ => FakeWeb.JsonAnswer("""{"collection":[""" + track + "]}"));
        var source = new FakeSource
        {
            Id = SoundCloudParser.SourceName, Provider = OutboundProvider.SoundCloud,
            Results = _ => [new(RawKind.Track, SoundCloudParser.SourceName, "1", "One", [name], null, 200_000, 0.7) { ArtistIsChannel = true, ArtistId = "77", SourceArtistName = name }],
        };
        var search = new ArtistSongSearch(rig.Work.Library.Database, [source], rig.YouTube, rig.VideoChannels,
            new(rig.Work.Library.Database, new()), rig.Metadata.Cache, rig.Work.Library.Time, rig.Work.Library.Log.For<ArtistSongSearch>(), new(cloud.Client, cloud.Services));
        Assert.That((await search.FindAsync(new(name), default)).Songs, Has.Count.EqualTo(2));
        Assert.That(cloud.Api.Single().AbsolutePath, Is.EqualTo("/users/77/tracks"));
    }

    [Test]
    public async Task BrokenListingsGiveOnlyWhatCanBeRead()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Runtime.Reply = _ =>
        [
            "null", """{"entries":"none","channel_id":"UCa","channel":"A"}""",
            """
            {"channel_id":"UCb","channel":"B","webpage_url":"https://www.youtube.com/channel/UCb/videos","entries":[null,1,{"id":"short"},{"id":"abcdefghijk"},
            {"id":"abcdefghijk","title":"Live now","duration":100,"live_status":"is_live"},{"id":"abcdefghij/","title":"Bad","duration":100},
            {"id":"PLabcdefghijklmnop","title":"A playlist"},{"id":"abcdefghijl","title":"No length","duration":null},{"id":"abcdefghijm","title":"Good","duration":100.5}]}
            """.ReplaceLineEndings(""),
            """{"channel_id":"UCother","channel":"C","entries":[{"id":"abcdefghijn","title":"Not asked for","duration":100}]}""",
        ];
        var listings = await rig.YouTube.UploadsAsync([("UCa", false), ("UCb", false)], Name, "en", OutboundIntent.ArtistDiscography, default);
        Assert.That(listings.Select(l => (l.ChannelId, l.Uploads.Count)), Is.EqualTo(new[] { ("UCa", 0), ("UCb", 1) }));
        Assert.That(listings[1].Uploads.Single(), Has.Property("Title").EqualTo("Good").And.Property("DurationMs").EqualTo(100_500));
    }

    [TestCase("""{"videoDetails":{"videoId":"v","channelId":"UC1","author":"Vera Quill - Topic"}}""", true)]
    [TestCase("""{"videoDetails":{"videoId":"v","channelId":"UC1","author":"Label","musicVideoType":"MUSIC_VIDEO_TYPE_ATV"}}""", true)]
    [TestCase("""{"videoDetails":{"videoId":"v","channelId":"UC1","author":"Label"}}""", false)]
    [TestCase("""{"videoDetails":{"videoId":"other","channelId":"UC1","author":"Label"}}""", null)]
    [TestCase("""{"videoDetails":{"videoId":"v","channelId":"../x","author":"Label"}}""", null)]
    [TestCase("""{"videoDetails":[]}""", null)]
    [TestCase("""[]""", null)]
    public void TheChannelOfAVideoIsReadFromItsDetails(string json, bool? topic)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.That(YouTubeVideoChannels.Parse(doc.RootElement, "v")?.IsTopic, Is.EqualTo(topic));
    }

    [Test]
    public void TheSearchTellsTheChannelOfAnUpload()
    {
        using var doc = JsonDocument.Parse(DiscographyRig.SearchPage("radiohead-videos.json"));
        var uploads = InnerTubeSearchParser.Parse(doc.RootElement).Where(r => r is { ArtistIsChannel: true, ArtistId: null }).ToList();
        Assert.That(uploads, Is.Not.Empty);
        Assert.That(uploads.Select(u => u.ChannelId), Has.All.StartsWith("UC"));
    }
}
