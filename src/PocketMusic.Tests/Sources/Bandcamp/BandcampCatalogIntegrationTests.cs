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
    public async Task LocalArtistKeepsBothEditionsOfTheSameRelease()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-artists"))
            .Json(Band("11"), Read("band-artist"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        SetYouTubeCatalog(rig);

        var catalog = await rig.Catalog.OpenAsync(new("Atlas Field"), new(), false, default);
        var copies = catalog.Releases.Where(release => release.Title == "Signal Atlas").ToList();

        Assert.That(copies.Select(copy => copy.Id), Is.EquivalentTo(new[] { "OLAK5uyTest", "Bandcamp:a:101" }));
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
    public async Task AYouTubeArtistPageMakesNoBandcampRequests()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        SetYouTubeCatalog(rig);

        var catalog = await rig.Catalog.OpenAsync(new("Atlas Field", NetworkId: "UC_test"), new(), false, default);

        Assert.Multiple(() =>
        {
            Assert.That(catalog.Releases.Single().Id, Is.EqualTo("OLAK5uyTest"));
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
