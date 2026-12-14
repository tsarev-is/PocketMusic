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

    internal static CatalogRelease AlbumWithTrackPolicies(SoundCloudRig sc)
    {
        var release = JsonNode.Parse(SoundCloudFixtures.Read("user-albums.json"))!["collection"]!.AsArray()
            .Single(p => p!["id"]!.ToString() == Evergreen)!.DeepClone();
        release["tracks"] = new JsonArray(new[] { "track-downloadable.json", "track-snip.json", "track-block.json" }
            .Select(name => JsonNode.Parse(SoundCloudFixtures.Read(name))).ToArray());
        release["track_count"] = 3;
        sc.Web.Json(FakeWeb.Path("/playlists/" + Evergreen), release.ToJsonString());
        return new(DiscographyCatalog.SoundCloudPrefix + Evergreen, "Evergreen", ReleaseTypes.None) { Source = SoundCloudParser.SourceName };
    }

    [Test]
    public async Task SingleAlbumTrackDownloadsOnlyTheFreeStreamAndRestrictedRowsNeverReachTheSource()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var sc = await SoundCloudRig.CreateAsync();
        var release = AlbumWithTrackPolicies(sc);
        sc.Track("track-downloadable.json");
        var runtime = new SoundCloudRuntime();
        runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        var adapter = new SoundCloudSource(runtime, sc.Client, rig.Work.Library.Log.For<SoundCloudSource>());
        rig.Work.BuildRunner(engine: new YtDlpDownloadEngine(runtime, rig.Work.Library.Log.For<YtDlpDownloadEngine>(), [adapter]));
        rig.UseSoundCloud(sc.NewCatalog());
        var edition = (await rig.Catalog.EditionsAsync(new("After The Burial"), release, null, true, default)).Single();
        var requests = sc.Web.Requests.Count;
        foreach (var closed in edition.Tracks.Skip(1))
            Assert.That(await rig.Downloads.StartTrackAsync(edition, closed.Position), Is.Null);
        Assert.That(sc.Web.Requests, Has.Count.EqualTo(requests));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);

        var playable = edition.Tracks[0];
        await rig.Work.Coordinator.SetWifiOnlyAsync(true);
        var id = (await rig.Downloads.StartTrackAsync(edition, playable.Position))!.Value;
        Assert.That((await rig.Work.JobAsync(id)).WifiOnly, Is.True);
        rig.Work.Verifier.Probe = _ => new(true, playable.DurationMs);
        await rig.Work.RunAsync();
        var job = await rig.Work.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported), job.ErrorDetail);
        Assert.That(job.Quality, Is.EqualTo("AAC 160"));
        Assert.That(job.ProvenanceId, Is.EqualTo("SoundCloud:" + playable.VideoId));
        Assert.That((await rig.Downloads.PresenceAsync(edition)).Tracks.Keys, Is.EqualTo(new[] { playable.Position }));
        Assert.That(runtime.Calls.Single().Args, Does.Contain(SoundCloudRig.Media(playable.VideoId!, true)));
        Assert.That(sc.Api.Any(uri => uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)), Is.False);
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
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
        Assert.That(catalog.Releases.Select(r => r.CoverUrl), Is.All.StartsWith("https://i1.sndcdn.com/"), "every album has its picture");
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
    public async Task ASetThatIsNotAnAlbumOpensAsAPlaylistWithThePlaylistPicture()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var sc = await SoundCloudRig.CreateAsync();
        var album = AlbumWithTrackPolicies(sc);
        rig.UseSoundCloud(sc.NewCatalog());
        var albumEdition = (await rig.Catalog.EditionsAsync(new("After The Burial"), album, null, true, default)).Single();
        Assert.That(albumEdition.IsPlaylist, Is.False);
        Assert.That(PocketMusic.Discography.DiscographyAlbumView.Placeholder(albumEdition),
            Is.EqualTo(PocketMusic.Core.Presentation.ArtworkPlaceholders.ForAlbum(albumEdition.Artist, albumEdition.Title)));

        // The same release as a plain set of the account: not an album and without a kind.
        var set = JsonNode.Parse(SoundCloudFixtures.Read("user-albums.json"))!["collection"]!.AsArray()
            .Single(p => p!["id"]!.ToString() == Evergreen)!.DeepClone();
        set["is_album"] = false;
        set["set_type"] = "";
        set["tracks"] = new JsonArray(JsonNode.Parse(SoundCloudFixtures.Read("track-downloadable.json")));
        set["track_count"] = 1;
        await using var sets = await SoundCloudRig.CreateAsync();
        sets.Web.Json(FakeWeb.Path("/playlists/" + Evergreen), set.ToJsonString());
        rig.UseSoundCloud(sets.NewCatalog());
        var edition = (await rig.Catalog.EditionsAsync(new("After The Burial"), album, null, true, default)).Single();

        Assert.That(edition.IsPlaylist, Is.True);
        Assert.That(PocketMusic.Discography.DiscographyAlbumView.Placeholder(edition), Is.EqualTo(PocketMusic.Core.Presentation.PlaceholderArt.Playlist),
            "the header keeps the picture the set had in the results");
    }

    [Test]
    public async Task WithSoundCloudOff_TheCatalogAsksItNothing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var sc = Answers(await SoundCloudRig.CreateAsync());
        sc.Services.SetEnabled(OutboundProvider.SoundCloud, false);
        rig.UseSoundCloud(sc.NewCatalog());
        rig.Metadata.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);

        // The channel does not answer either: the catalog is empty and names YouTube Music, SoundCloud is not asked.
        var catalog = await rig.Catalog.OpenAsync(new DiscographyArtist("After The Burial"), new(UseYouTube: true), false, default);
        Assert.That(catalog.Releases, Is.Empty);
        Assert.That(catalog.FailedSources, Is.EqualTo(new[] { "YouTubeMusic" }));
        Assert.That(sc.Web.Requests, Is.Empty);
    }
}
