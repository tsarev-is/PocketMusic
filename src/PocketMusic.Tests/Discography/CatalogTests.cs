using System.Net;
using System.Text.Json;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Discography;

public sealed class CatalogTests
{
    internal const string Nirvana = "5b11f4ce-a62d-471e-81fc-a69a8278c7da";
    internal const string BritishNirvana = "9282b214-0dd8-4c8c-aeab-88dbdf285f3a";

    internal static void ArtistFixtures(DiscographyRig rig)
    {
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), DiscographyRig.Read("artist-nirvana.json"));
        rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release-group",
            """{"release-group-count":2,"release-groups":[{"id":"one","title":"Bleach","primary-type":"Album"},{"id":"two","title":"Nevermind","primary-type":"Album"}]}""");
        rig.Metadata.Network.Route(u => u.IdnHost == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))),
        });
    }

    [Test]
    public async Task AUniqueCatalogOverlapResolvesAnOtherwiseAmbiguousArtist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        ArtistFixtures(rig);
        rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release-group" && u.Query.Contains(BritishNirvana, StringComparison.Ordinal),
            """{"release-groups":[{"id":"other","title":"The Story of Simon Simopath","primary-type":"Album"}]}""");
        var network = new PocketMusic.Core.Sources.YouTube.ArtistPage("Nirvana", [new("MPREb_bleach", "Bleach", 1989, "Album")]);
        var artist = new DiscographyArtist("Nirvana", NetworkId: "UCnirvana");

        var catalog = await rig.Catalog.OpenAsync(artist, new(), false, default, network);
        Assert.That(catalog.ArtistMbid, Is.EqualTo(Nirvana));
        Assert.That(catalog.Choices, Is.Empty);
        Assert.That((await rig.Store.OptionsAsync(artist)).ArtistMbid, Is.Null);
    }

    [Test]
    public async Task ArtistChoiceShowsDetailsAndCoversAndRemembersAReplacement()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        ArtistFixtures(rig);
        var artist = new DiscographyArtist("Nirvana", NetworkId: "UCnirvana");

        var first = await rig.Catalog.OpenAsync(artist, new(), false, default);
        Assert.Multiple(() =>
        {
            Assert.That(first.Releases, Is.Empty);
            Assert.That(first.Choices.Select(c => c.Artist.Country), Is.EqualTo(new[] { "US", "GB" }));
            Assert.That(first.Choices[0].Artist, Has.Property(nameof(MbArtist.Disambiguation)).EqualTo("Seattle grunge band"));
            Assert.That(first.Choices[0].Covers, Has.Count.EqualTo(2));
            Assert.That(first.Choices[0].Covers.All(File.Exists), Is.True);
        });
        Assert.That(rig.Metadata.Network.Requests.Where(r => r.IsCoverArt).All(r => r.Uri.AbsolutePath.EndsWith("/front-250", StringComparison.Ordinal)), Is.True);

        await rig.Catalog.ChooseArtistAsync(artist, new(), BritishNirvana);
        var remembered = await rig.Store.OptionsAsync(artist);
        var second = await rig.Catalog.OpenAsync(artist, remembered, false, default);
        Assert.That(second.ArtistMbid, Is.EqualTo(BritishNirvana));
        Assert.That(second.Choices, Is.Empty);
        var change = await rig.Catalog.OpenAsync(artist, remembered, true, default);
        Assert.That(change.Choices, Has.Count.EqualTo(2));
        await rig.Catalog.ChooseArtistAsync(artist, remembered, Nirvana);
        Assert.That((await rig.Store.OptionsAsync(artist)).ArtistMbid, Is.EqualTo(Nirvana));
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == "/ws/2/artist"), Is.EqualTo(1));
    }

    [Test]
    public async Task DifferentNetworkPagesShareFiltersButResolveNamesakesIndependently()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        ArtistFixtures(rig);
        rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release-group" && u.Query.Contains(BritishNirvana, StringComparison.Ordinal),
            """{"release-groups":[{"id":"other","title":"The Story of Simon Simopath","primary-type":"Album"}]}""");
        var us = new DiscographyArtist("Nirvana", NetworkId: "UC-us");
        var uk = us with { NetworkId = "UC-uk" };
        await rig.Catalog.ChooseArtistAsync(us, new(ByName: true), Nirvana);
        var options = await rig.Store.OptionsAsync(uk);
        Assert.That(options, Is.EqualTo(new DiscographyOptions(ByName: true)));
        var network = new PocketMusic.Core.Sources.YouTube.ArtistPage("Nirvana",
            [new("MPREb_story", "The Story of Simon Simopath", 1967, "Album")]);
        var catalog = await rig.Catalog.OpenAsync(uk, options, false, default, network);
        Assert.That(catalog.ArtistMbid, Is.EqualTo(BritishNirvana));
        var local = await rig.Work.Library.Writer.ExecuteAsync(c => c.Insert("""
            INSERT INTO artist(name,name_norm,sort_name,follow_source,follow_source_id)
            VALUES('Nirvana','nirvana','nirvana','YouTubeMusic','UC-uk')
            """));
        Assert.That((await rig.Store.OptionsAsync(new("Nirvana", local))).ArtistMbid, Is.Null);
        await rig.Catalog.ChooseArtistAsync(uk, options, BritishNirvana);
        Assert.That((await rig.Store.OptionsAsync(new("Nirvana", local))).ArtistMbid, Is.EqualTo(BritishNirvana));
        Assert.That((await rig.Store.OptionsAsync(us)).ArtistMbid, Is.EqualTo(Nirvana));
        Assert.That((await rig.Store.OptionsAsync(uk)).ArtistMbid, Is.EqualTo(BritishNirvana));
        Assert.That((await rig.Store.OptionsAsync(uk with { Source = "Bandcamp" })).ArtistMbid, Is.Null);
    }

    [Test]
    public async Task LegacyNameChoiceKeepsFiltersWithoutAssigningAnUnknownNetworkPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await rig.Work.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO discography_preference(artist_key,artist_mbid,sort_by_name) VALUES('choice:nirvana',@id,1)", ("@id", Nirvana)));
        Assert.That(await rig.Store.OptionsAsync(new("Nirvana", NetworkId: "UC-uk")), Is.EqualTo(new DiscographyOptions(ByName: true)));
        Assert.That((await rig.Store.OptionsAsync(new("Nirvana"))).ArtistMbid, Is.EqualTo(Nirvana));
    }

    [Test]
    public async Task NetworkChoiceIsRememberedWhenTheArtistIsLaterAddedToTheCollection()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        ArtistFixtures(rig);
        await rig.Catalog.ChooseArtistAsync(new("Nirvana", NetworkId: "UCnirvana"), new(), BritishNirvana);
        var localId = await rig.Work.Library.Writer.ExecuteAsync(c => c.Insert(
            "INSERT INTO artist (name,name_norm,sort_name) VALUES('Nirvana','nirvana','nirvana')"));
        var local = new DiscographyArtist("Nirvana", localId);

        var catalog = await rig.Catalog.OpenAsync(local, await rig.Store.OptionsAsync(local), false, default);
        Assert.That(catalog.ArtistMbid, Is.EqualTo(BritishNirvana));
        Assert.That(catalog.Choices, Is.Empty);
        Assert.That(rig.Metadata.Network.Requests.Any(r => r.Uri.AbsolutePath == "/ws/2/artist"), Is.False);
    }

    [Test]
    public async Task ChoiceSortAndFiltersAreSharedAcrossPagesWithoutChangingTaggedArtist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var id = await rig.Work.Library.Writer.ExecuteAsync(c => c.Insert(
            "INSERT INTO artist (mbid,name,name_norm,sort_name) VALUES(@m,'Nirvana','nirvana','nirvana')", ("@m", Nirvana)));
        var local = new DiscographyArtist("Nirvana", id);
        var network = new DiscographyArtist("NIRVANA", NetworkId: "UCnirvana");

        await rig.Catalog.ChooseArtistAsync(local, new(ByName: true, Types: ReleaseTypes.Live), BritishNirvana);
        var saved = await rig.Store.OptionsAsync(network);
        Assert.That(saved, Is.EqualTo(new DiscographyOptions(BritishNirvana, ByName: true, Types: ReleaseTypes.Live)));
        await rig.Store.SaveOptionsAsync(network, saved with { IncludeUnofficial = true, Types = ReleaseTypes.Ep });

        Assert.That(await rig.Store.OptionsAsync(local), Is.EqualTo(saved with { IncludeUnofficial = true, Types = ReleaseTypes.Ep }));
        Assert.That(rig.Work.Library.Read(c => c.Scalar<string>("SELECT mbid FROM artist WHERE id=@id", ("@id", id))), Is.EqualTo(Nirvana));
    }

    [Test]
    public async Task ArtistLookupKeepsItsOwnLimitWithoutReducingRecordingEnrichmentCandidates()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/recording"), """{"recordings":[]}""");

        await rig.Metadata.Client.SearchArtistsAsync("Nirvana", OutboundIntent.ArtistDiscography, default);
        await rig.Metadata.Client.SearchRecordingsAsync(new RecordingQuery("Creep", "Radiohead", null), OutboundIntent.AfterImport, default);

        Assert.That(rig.Metadata.Network.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/artist", StringComparison.Ordinal)).Uri.Query,
            Does.Contain("&limit=5&"));
        Assert.That(rig.Metadata.Network.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/recording", StringComparison.Ordinal)).Uri.Query,
            Does.Contain("&limit=10&"));
    }

    [Test]
    public async Task ReleaseGroupBrowseStopsAfterTenPagesAndRetainsTheTotal()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/release-group"), request =>
        {
            var offset = int.Parse(request.RequestUri!.Query.Split("offset=")[1].Split('&')[0], System.Globalization.CultureInfo.InvariantCulture);
            var groups = Enumerable.Range(offset, 100).Select(i => new { id = "release-" + i, title = "Release " + i }).ToArray();
            return FakeWeb.JsonAnswer(JsonSerializer.Serialize(new { release_group_count = 1500, release_groups = groups }).Replace('_', '-'));
        });

        var catalog = await rig.Catalog.OpenAsync(new("Nirvana"), new(Nirvana), false, default);
        Assert.That(catalog.Releases, Has.Count.EqualTo(1000));
        Assert.That(catalog.Total, Is.EqualTo(1500));
        Assert.That(catalog.Capped, Is.True);
        Assert.That(rig.Metadata.Network.MusicBrainzCalls, Is.EqualTo(10));
    }

    [Test]
    public async Task LiveEpRetainsItsPrimaryTypeForPublishing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"),
            """{"release-group-count":1,"release-groups":[{"id":"live","title":"Live Set","primary-type":"EP","secondary-types":["Live"]}]}""");
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release"),
            """{"releases":[{"id":"release","title":"Live Set","status":"Official","media":[{"tracks":[{"position":1,"title":"Track","length":130000}]}]}]}""");
        var artist = new DiscographyArtist("Nirvana");
        var catalog = await rig.Catalog.OpenAsync(artist, new(Nirvana), false, default);
        var group = catalog.Releases.Single();
        var edition = (await rig.Catalog.EditionsAsync(artist, group, Nirvana, true, default)).Single();
        var ready = DiscographyDownloadsTests.Prepare(edition, EditionAndCandidateTests.Copy(edition, "source"));
        var request = DiscographyDownloads.Request(ready, false);
        var child = request.Children!.Single();

        Assert.That(edition.Types, Is.EqualTo(ReleaseTypes.Live));
        Assert.That(DiscographyDownloads.Tags(new DownloadJob { Discography = child.Item.Discography }, edition)?.ReleaseType, Is.EqualTo("ep"));
    }

    [Test]
    public async Task SingleNameMatchDoesNotTagTheArtistAndCanBeRejected()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var localId = await rig.Work.Library.Writer.ExecuteAsync(c => c.Insert(
            "INSERT INTO artist (name,name_norm,sort_name) VALUES('Radiohead','radiohead','radiohead')"));
        var artist = new DiscographyArtist("Radiohead", localId);
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"),
            """{"artists":[{"id":"same-name","name":"Radiohead","score":100}]}""");
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"), """{"release-groups":[{"id":"other","title":"Other","primary-type":"Album"}]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? [DiscographyRig.Read("yt-channel.json")] : [DiscographyRig.Read("yt-releases.json")];

        Assert.That((await rig.Catalog.OpenAsync(artist, new(), false, default)).ArtistMbid, Is.EqualTo("same-name"));
        Assert.That((await rig.Store.OptionsAsync(artist)).ArtistMbid, Is.Null);
        Assert.That(rig.Work.Library.Read(c => c.Scalar<string>("SELECT mbid FROM artist WHERE id=@id", ("@id", localId))), Is.Null);
        Assert.That((await rig.Catalog.OpenAsync(artist, new(), true, default)).Choices, Has.Count.EqualTo(1));

        await rig.Catalog.ChooseArtistAsync(artist, new(), null);
        var fallback = await rig.Catalog.OpenAsync(artist, await rig.Store.OptionsAsync(artist), false, default);
        Assert.That(fallback.YouTube, Is.True);
        Assert.That(fallback.Releases, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AlbumAudioBrowseCanCoverTheEditionWithoutInspectingTheChannelPlaylist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var page = DiscographyRig.SearchPage("ok-computer-album-page.json");
        using var document = JsonDocument.Parse(page);
        var audio = PocketMusic.Core.Sources.YouTube.YouTubeAlbums.Parse(document.RootElement);
        var edition = EditionAndCandidateTests.Edition(1) with
        {
            Tracks = audio.Tracks.Select((track, i) => new DiscographyTrack(i + 1, 1, i + 1, track.Title!, track.DurationMs)).ToList(),
        };
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/search"), DiscographyRig.SearchPage("radiohead-albums.json"));
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), page);

        var prepared = await rig.Downloads.PrepareAsync(edition, missingSingles: false, default);
        Assert.That(prepared.Candidate?.Copy.IsPlaylist, Is.False);
        Assert.That(prepared.Candidate?.Matches.Count, Is.EqualTo(audio.Tracks.Count));
        Assert.That(rig.Runtime.Calls, Is.Empty);

        var browseCount = rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == "/youtubei/v1/browse");
        Assert.That((await rig.Downloads.PrepareAsync(edition, missingSingles: false, default)).Candidate?.Copy.Id,
            Is.EqualTo(prepared.Candidate?.Copy.Id));
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == "/youtubei/v1/browse"), Is.EqualTo(browseCount));
    }

    [Test]
    public async Task BatchInspectsOnlyMatchingChannelPlaylistsOnceAndUsesTheirCacheOnRetry()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var first = EditionAndCandidateTests.Edition(1, "ok", "OK Computer");
        var second = EditionAndCandidateTests.Edition(1, "kid", "Kid A");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? [DiscographyRig.Read("yt-channel.json")]
            : args[^1].EndsWith("/releases", StringComparison.Ordinal)
                ? [DiscographyRig.Read("yt-releases.json")]
                : args.SkipWhile(a => a != "--").Skip(1).Select(a =>
                {
                    var id = a.Split('=')[^1];
                    return JsonSerializer.Serialize(new { id, entries = new[] { new { id = "vid" + id, title = "Track 1", duration = 130 } } });
                });
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/search"), DiscographyRig.SearchPage("radiohead-albums.json"));

        var selections = new[] { (first, first.Title), (second, second.Title) };
        var firstPass = await rig.Downloads.PrepareBatchAsync(first.Artist, selections, default);
        var retry = await rig.Downloads.PrepareBatchAsync(first.Artist, selections, default);

        var inspections = rig.Runtime.Calls.Where(c => c.Arguments.Any(a => a.Contains("/playlist?", StringComparison.Ordinal))).ToList();
        Assert.That(inspections, Has.Count.EqualTo(1));
        Assert.That(inspections[0].Arguments.Where(a => a.Contains("/playlist?", StringComparison.Ordinal))
            .Select(a => a.Split('=')[^1]), Is.EquivalentTo(new[] { "OLAK5uy_ok", "OLAK5uy_ok2", "OLAK5uy_ok3", "OLAK5uy_kid" }));
        Assert.That(firstPass[first.Id].Candidates, Has.Count.EqualTo(3));
        Assert.That(retry[second.Id].Candidates.Select(c => c.Copy.Id), Is.EqualTo(new[] { "OLAK5uy_kid" }));
    }

    [Test]
    public async Task TaggedArtistSkipsTheLookupAndKeepsSortAndTypes()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        ArtistFixtures(rig);
        var id = await rig.Work.Library.Writer.ExecuteAsync(c => c.Insert(
            "INSERT INTO artist (mbid,name,name_norm,sort_name) VALUES(@m,'Nirvana','nirvana','nirvana')", ("@m", Nirvana)));
        var artist = new DiscographyArtist("Nirvana", id);
        var options = await rig.Store.OptionsAsync(artist);
        Assert.That(options, Is.EqualTo(new DiscographyOptions(Nirvana)));
        await rig.Store.SaveOptionsAsync(artist, options with { ByName = true, Types = ReleaseTypes.Live });
        var remembered = await rig.Store.OptionsAsync(artist);
        var catalog = await rig.Catalog.OpenAsync(artist, remembered, false, default);

        Assert.Multiple(() =>
        {
            Assert.That(catalog.Choices, Is.Empty);
            Assert.That(remembered, Is.EqualTo(new DiscographyOptions(Nirvana, ByName: true, Types: ReleaseTypes.Live)));
            Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { "/ws/2/release-group" }));
        });
    }

    [Test]
    public async Task InterruptedPageKeepsTheTotalAndRetryUsesTheCachedFirstPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var number = Enumerable.Range(1, 140).Select(i => new
        {
            id = "release-" + i, title = "Release " + i,
        }).ToArray();
        var first = "{\"release-group-count\":140,\"release-groups\":" + JsonSerializer.Serialize(number[..100]) + "}";
        var second = "{\"release-group-count\":140,\"release-groups\":" + JsonSerializer.Serialize(number[100..]) + "}";
        rig.Metadata.Network.Json(u => u.Query.Contains("offset=0", StringComparison.Ordinal), first);
        rig.Metadata.Network.Status(u => u.Query.Contains("offset=100", StringComparison.Ordinal), HttpStatusCode.InternalServerError);

        var partial = await rig.Metadata.Client.BrowseDiscographyAsync(Nirvana, false, default);
        Assert.That(partial.Groups, Has.Count.EqualTo(100));
        Assert.That(partial.Total, Is.EqualTo(140));
        rig.Metadata.Network.Json(u => u.Query.Contains("offset=100", StringComparison.Ordinal), second);
        var complete = await rig.Metadata.Client.BrowseDiscographyAsync(Nirvana, false, default);

        Assert.Multiple(() =>
        {
            Assert.That(complete.Groups, Has.Count.EqualTo(140));
            Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.Query.Contains("offset=0", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(rig.Metadata.Network.Requests.All(r => r.Uri.Query.Contains("release-group-status=website-default", StringComparison.Ordinal)), Is.True);
        });
        Assert.That((await rig.Metadata.Journal.ReadAsync()).All(r => r.Operation == OutboundOperation.ArtistCatalog), Is.True);
    }

    [Test]
    public async Task GroupTypesAndStatusDistinguishLiveAndUnofficialAlbums()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(u => u.Query.Contains("release-group-status=website-default", StringComparison.Ordinal),
            """{"release-groups":[{"id":"album","title":"Studio","primary-type":"Album"},{"id":"live","title":"On Stage","primary-type":"Album","secondary-types":["Live"]}]}""");
        rig.Metadata.Network.Json(u => u.Query.Contains("release-group-status=all", StringComparison.Ordinal),
            """{"release-groups":[{"id":"album","title":"Studio","primary-type":"Album"},{"id":"live","title":"On Stage","primary-type":"Album","secondary-types":["Live"]},{"id":"promo","title":"Promo","primary-type":"Album"}]}""");
        var artist = new DiscographyArtist("Nirvana");

        var official = await rig.Catalog.OpenAsync(artist, new(Nirvana), false, default);
        var all = await rig.Catalog.OpenAsync(artist, new(Nirvana, IncludeUnofficial: true), false, default);
        Assert.That(official.Releases.Select(r => (r.Id, r.Types, r.Official)),
            Is.EqualTo(new[] { ("album", ReleaseTypes.Album, true), ("live", ReleaseTypes.Live, true) }));
        Assert.That(all.Releases.Single(r => r.Id == "promo").Official, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ChannelFallbackChecksTheFirstNameAndReturnsUntypedDeduplicatedReleases(bool wrongFirst)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? [DiscographyRig.Read(wrongFirst ? "yt-channel-wrong-first.json" : "yt-channel.json")]
            : [DiscographyRig.Read("yt-releases.json")];

        var catalog = await rig.Catalog.OpenAsync(new("Radiohead"), new(), false, default);

        Assert.That(catalog.YouTube, Is.True);
        Assert.That(rig.Runtime.Calls.Count, Is.EqualTo(wrongFirst ? 1 : 2));
        Assert.That(rig.Runtime.Calls[0].Arguments[^1], Does.EndWith("search_query=Radiohead&sp=EgIQAg%3D%3D"));
        Assert.That(rig.Runtime.Calls.All(c => c.Operation == OutboundOperation.ArtistCatalog && c.Provider == OutboundProvider.YouTube), Is.True);
        if (wrongFirst)
            Assert.That(catalog.Releases, Is.Empty);
        else
        {
            Assert.That(rig.Runtime.Calls[1].Arguments, Does.Contain("--flat-playlist").And.Contain("https://www.youtube.com/channel/UCradiohead/releases"));
            Assert.That(catalog.Releases.Select(r => (r.Title, r.Types, r.Date)), Is.EqualTo(new[]
            {
                ("OK Computer", ReleaseTypes.None, (string?)null), ("Kid A", ReleaseTypes.None, null),
            }));
        }
    }

    [Test]
    public async Task BrowseEditionsUsesTheSharedCacheAndKeepsExplicitChoice()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release"),
            """
            {"release-count":2,"releases":[
              {"id":"original","title":"Album","date":"1997","status":"Official","media":[{"tracks":[{"position":1,"title":"Track","length":120000,"recording":{"id":"r1"}}]}]},
              {"id":"deluxe","title":"Album Deluxe","date":"2017","status":"Official","media":[{"tracks":[{"position":1,"title":"Track","length":120000,"recording":{"id":"r1"}},{"position":2,"title":"Bonus","length":105000,"recording":{"id":"r2"}}]}]}
            ]}
            """);
        var artist = new DiscographyArtist("Radiohead");
        var release = new CatalogRelease("group", "Album", ReleaseTypes.Album);
        var editions = await rig.Catalog.EditionsAsync(artist, release, Nirvana, true, default);
        Assert.That(editions.Select(e => e.Tracks.Count), Is.EqualTo(new[] { 1, 2 }));
        Assert.That((await rig.Catalog.SelectedEditionAsync(release, editions))!.Id, Is.EqualTo("original"));
        await rig.Store.ChooseEditionAsync(editions[1]);
        var cached = await rig.Catalog.EditionsAsync(artist, release, Nirvana, false, default);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Metadata.Network.Requests.Single().Uri.Query, Does.Contain("inc=media+recordings"));
            Assert.That(cached.Select(e => e.Id), Is.EqualTo(editions.Select(e => e.Id)));
        });
        Assert.That((await rig.Catalog.SelectedEditionAsync(release, cached))!.Id, Is.EqualTo("deluxe"));
    }
}
