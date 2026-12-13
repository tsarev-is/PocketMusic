using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Metadata;
using static PocketMusic.Tests.Sources.Bandcamp.BandcampFixture;

namespace PocketMusic.Tests.Sources.Bandcamp;

public sealed class BandcampCatalogIntegrationTests
{
    [Test]
    public async Task LocalArtistShowsTheSameReleaseOnceAndKeepsTheCopyOfEachSource()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-artists"))
            .Json(Band("11"), Read("band-artist"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        SetYouTubeCatalog(rig);

        var catalog = await rig.Catalog.OpenAsync(new("Atlas Field"), new(), false, default);
        var release = catalog.Releases.Single(release => release.Title == "Signal Atlas");
        var copies = release.Alternates.Prepend(release).ToList();

        Assert.That(copies.Select(copy => copy.Id), Is.EquivalentTo(new[] { "OLAK5uyTest", "Bandcamp:a:101" }));
        Assert.That(release.KnownSources, Is.EquivalentTo(new[] { "YouTubeMusic", SourceIds.Bandcamp }));
        Assert.That(copies.Single(copy => copy.Source == SourceIds.Bandcamp).Artist, Is.EqualTo("Atlas Field"));
    }

    [Test]
    public async Task BandcampArtworkUsesTheCatalogIntentForReleaseAndEdition()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Band("11"), Read("band-artist"))
            .Json(FakeWeb.Path(BandcampAddresses.Release), Read("release-paid"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        rig.Metadata.Network.Route(uri => BandcampAddresses.IsArtwork(uri), _ =>
            new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.ByteArrayContent(CoverFixtures.Image(650))
            });

        var artist = new DiscographyArtist("Atlas Field", NetworkId: "11", Source: SourceIds.Bandcamp);
        var catalog = await rig.Catalog.OpenAsync(artist, new(), false, default);
        var release = catalog.Releases.Single(copy => copy.Id == "Bandcamp:a:101");
        var edition = (await rig.Catalog.EditionsAsync(artist, release, null, true, default)).Single();

        Assert.That(await rig.Catalog.ReleaseCoverAsync(release, default), Is.Not.Null);
        Assert.That(await rig.Catalog.EditionCoverAsync(edition, default), Is.Not.Null);
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.IdnHost), Is.All.EqualTo("f4.bcbits.com"));
    }

    [Test]
    public async Task AYouTubeArtistPageAlsoGathersTheBandcampCatalogByName()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-artists"))
            .Json(Band("11"), Read("band-artist"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        SetYouTubeCatalog(rig);

        var catalog = await rig.Catalog.OpenAsync(new("Atlas Field", NetworkId: "UC_test"), new(), false, default);
        var release = catalog.Releases.Single(release => release.Title == "Signal Atlas");

        Assert.That(release.KnownSources, Is.EquivalentTo(new[] { "YouTubeMusic", SourceIds.Bandcamp }),
            "the source the artist was opened from does not hide the other catalogs");
    }

    [Test]
    public async Task ABandcampPageWithoutAnMbidJoinsTheOtherCatalogs()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Band("11"), Read("band-artist"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        SetYouTubeCatalog(rig);

        var catalog = await rig.Catalog.OpenAsync(new("Atlas Field", NetworkId: "11", Source: SourceIds.Bandcamp), new(), false, default);
        var release = catalog.Releases.Single(release => release.Title == "Signal Atlas");

        Assert.Multiple(() =>
        {
            Assert.That(release.KnownSources, Is.EquivalentTo(new[] { "YouTubeMusic", SourceIds.Bandcamp }));
            Assert.That(fixture.Web.Requests.Select(r => r.Uri.AbsolutePath), Has.None.EqualTo(BandcampAddresses.Search),
                "the opened page is the catalog of Bandcamp, no other page is looked for");
        });
    }

    [Test]
    public async Task ABandcampRowWithTheMbidTheOwnerChoseOpensMusicBrainz()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        rig.Metadata.Network.Json(u => u.AbsolutePath == "/ws/2/release-group",
            """{"release-group-count":1,"release-groups":[{"id":"one","title":"Signal Atlas","primary-type":"Album"}]}""");

        var catalog = await rig.Catalog.OpenAsync(new("Atlas Field", NetworkId: "11", Source: SourceIds.Bandcamp),
            new("6a1f2c3d-0000-4000-8000-000000000011"), false, default);

        Assert.Multiple(() =>
        {
            Assert.That(catalog.ArtistMbid, Is.EqualTo("6a1f2c3d-0000-4000-8000-000000000011"));
            Assert.That(catalog.Releases.Select(r => r.Title), Is.EqualTo(new[] { "Signal Atlas" }));
            Assert.That(fixture.Web.Requests, Is.Empty);
        });
    }

    [Test]
    public async Task AStalledBandcampLookupDoesNotDelayStartingYouTubeAndIsCancelled()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        var startedBandcamp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedBandcamp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new BandcampTransport(async (_, token) =>
        {
            startedBandcamp.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stoppedBandcamp.TrySetResult(); }
            throw new InvalidOperationException();
        });
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client(transport)));
        var startedYouTube = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetYouTubeCatalog(rig, () => startedYouTube.TrySetResult());

        var loading = rig.Catalog.OpenAsync(new("Atlas Field"), new(), false, default);
        await Task.WhenAll(startedBandcamp.Task, startedYouTube.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(stoppedBandcamp.Task.IsCompleted, Is.False);
        var catalog = await loading.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(stoppedBandcamp.Task.IsCompleted, Is.True);
            Assert.That(catalog.Releases.Single().Id, Is.EqualTo("OLAK5uyTest"));
        });
    }

    [Test]
    public async Task AlbumOfMusicBrainzTakesTheBandcampReleaseOfTheSameNameAsACandidateWithItsTrackPages()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        var release = Read("release-free").Replace("Free Signals", "Signal Atlas").Replace("Ridge Notes", "Atlas Field")
            .Replace("\"id\": 105", "\"id\": 101").Replace("\"album_id\": 105", "\"album_id\": 101").Replace("\"band_id\": 14", "\"band_id\": 11");
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search")).Json(Release("101"), release);
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        rig.Runtime.Reply = _ => [];
        var edition = new DiscographyEdition("mb-signal", "group-signal", "Signal Atlas", "Atlas Field", "2021-05-13", null, true,
            [new(1, 1, 1, "Track 1", 17_455), new(2, 1, 2, "Track 2", 34_909)], Types: ReleaseTypes.Album);

        var prepared = await rig.Downloads.PrepareAsync(edition, missingSingles: false, default);
        var request = DiscographyDownloads.Request(prepared, false);

        Assert.Multiple(() =>
        {
            Assert.That(prepared.Candidates.Select(c => c.Copy.Source), Does.Contain(SourceIds.Bandcamp));
            Assert.That(prepared.Candidate?.Copy.Source, Is.EqualTo(SourceIds.Bandcamp), "YouTube Music has no copy here");
            Assert.That(request.Children!.Select(c => c.Item.Source), Is.All.EqualTo(SourceIds.Bandcamp));
            Assert.That(request.Children!.Select(c => c.Item.Url), Is.EqualTo(new[]
            {
                "https://artist-14.bandcamp.com/track/track-10501", "https://artist-14.bandcamp.com/track/track-10502",
            }), "a track of Bandcamp is downloaded from its page, never from a YouTube address");
            Assert.That(request.Children!.Select(c => c.Item.Link?.BandId), Is.All.EqualTo("11"));
        });
    }

    private static void SetYouTubeCatalog(DiscographyRig rig, Action? start = null)
    {
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args =>
        {
            start?.Invoke();
            return args[^1].Contains("/results?", StringComparison.Ordinal)
                ? ["""{"entries":[{"id":"UC_test","title":"Atlas Field"}]}"""]
                : ["""{"entries":[{"id":"OLAK5uyTest","title":"Signal Atlas"}]}"""];
        };
    }
}
