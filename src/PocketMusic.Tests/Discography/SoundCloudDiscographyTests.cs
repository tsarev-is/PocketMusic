using System.Text.Json.Nodes;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// The discography of an artist without an MBID that only SoundCloud has: its releases in the catalog, a release read whole, its
/// tracks downloadable or with the reason of SoundCloud, through the public entry points of the discography.
/// </summary>
public sealed class SoundCloudDiscographyTests
{
    private const string Account = "203406920";
    private const string Evergreen = "757837767";

    private static readonly long[] FullStubs = [606745077, 606744174];
    private const long GoPlusStub = 606744498;

    private static SoundCloudRig Answers(SoundCloudRig sc)
    {
        sc.Search("users", "search-users.json").Answer("/users/" + Account, "user.json").Answer("/users/" + Account + "/albums", "user-albums.json")
            .Answer("/users/" + Account + "/playlists_without_albums", "user-playlists.json").Answer("/users/" + Account + "/tracks", "user-tracks-1.json");
        var release = JsonNode.Parse(SoundCloudFixtures.Read("user-albums.json"))!["collection"]!.AsArray()
            .Single(p => p!["id"]!.GetValue<long>().ToString(System.Globalization.CultureInfo.InvariantCulture) == Evergreen)!.ToJsonString();
        sc.Web.Json(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/playlists/" + Evergreen, release);
        // The tail the release gave by IDs: two whole tracks, one of Go+, and one SoundCloud no longer gives.
        var tracks = new JsonArray();
        foreach (var (id, i) in FullStubs.Select((id, i) => (id, i)))
        {
            var track = JsonNode.Parse(SoundCloudFixtures.Read("track-mp3.json"))!;
            track["id"] = id;
            track["title"] = "Track " + (6 + i);
            tracks.Add(track);
        }

        var snip = JsonNode.Parse(SoundCloudFixtures.Read("track-snip.json"))!;
        snip["id"] = GoPlusStub;
        tracks.Add(snip);
        sc.Web.Json(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/tracks" && u.Query.Contains("ids=", StringComparison.Ordinal),
            tracks.ToJsonString());
        return sc;
    }

    [Test]
    public async Task ASoundCloudOnlyArtist_HasItsReleasesAndAMixedReleaseDownloadsWhatCanBeHad()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var sc = Answers(await SoundCloudRig.CreateAsync());
        rig.UseSoundCloud(sc.NewCatalog());
        rig.Metadata.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        var artist = new DiscographyArtist("After The Burial");

        var catalog = await rig.Catalog.OpenAsync(artist, new(UseYouTube: true), false, default);

        Assert.That(catalog.Releases.Select(r => r.Title), Is.EquivalentTo(new[] { "Embrace the Infinity", "Dig Deep (Instrumental)", "Evergreen" }),
            "the releases of the account of the artist, a release the account gives twice once");
        var release = catalog.Releases.Single(r => r.Title == "Evergreen");
        Assert.That(release.Id, Is.EqualTo(DiscographyCatalog.SoundCloudPrefix + Evergreen));

        var edition = (await rig.Catalog.EditionsAsync(artist, release, null, true, default)).Single();

        Assert.That(edition.Source, Is.EqualTo("SoundCloud"));
        Assert.That(edition.Tracks, Has.Count.EqualTo(9));
        // The recorded release gives its first five tracks only as encrypted streams (as a label release does): they cannot be had either.
        Assert.That(edition.Tracks.Where(t => t.VideoId is not null).Select(t => t.Position), Is.EqualTo(new[] { 6, 7 }),
            "only the two free whole tracks of the tail");
        Assert.That(edition.Tracks.Single(t => t.Position == 8).VideoId, Is.Null, "the Go+ track cannot be had");
        Assert.That(edition.Tracks.Single(t => t.Position == 9).VideoId, Is.Null, "nor the one SoundCloud no longer gives");

        var prepared = await rig.Downloads.PrepareAsync(edition, missingSingles: false, default);
        Assert.That(prepared.Candidate?.Copy.Source, Is.EqualTo("SoundCloud"), "the release itself is the copy");
        Assert.That(rig.Metadata.Network.Requests.Where(r => r.Uri.Host.Contains("youtube", StringComparison.Ordinal)), Is.Empty,
            "no other source is searched for a release of SoundCloud");

        var album = await rig.Downloads.StartAsync(artist, null, [prepared], wifiOnly: false, albumOnly: true);
        var children = await rig.Work.ChildrenAsync(album!.Value);

        Assert.That((await rig.Work.JobAsync(album.Value)).Source, Is.EqualTo("SoundCloud"));
        var free = children.Where(c => c.Reason == DownloadReason.None).ToList();
        Assert.That(free, Has.Count.EqualTo(2));
        Assert.That(free, Has.All.Property(nameof(DownloadJob.Source)).EqualTo("SoundCloud"));
        Assert.That(free.Select(c => c.Url), Has.All.StartWith(SoundCloudSource.TrackAddress));
        Assert.That(free.Select(c => c.SourceId), Does.Contain("606745077"));
        Assert.That(children.Where(c => c.Reason == DownloadReason.SubscriptionOnly).Select(c => c.Discography!.Position),
            Is.EquivalentTo(new int?[] { 1, 2, 3, 4, 5, 8, 9 }), "the others have the reason of SoundCloud, not «no copy»");
    }

    [Test]
    public async Task WithSoundCloudOff_TheCatalogAsksItNothing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var sc = Answers(await SoundCloudRig.CreateAsync());
        sc.Services.SetEnabled(OutboundProvider.SoundCloud, false);
        rig.UseSoundCloud(sc.NewCatalog());
        rig.Metadata.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);

        Assert.CatchAsync(() => rig.Catalog.OpenAsync(new DiscographyArtist("After The Burial"), new(UseYouTube: true), false, default));
        Assert.That(sc.Web.Requests, Is.Empty);
    }
}
