using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Text;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources;
using PocketMusic.Tests.Sources.Bandcamp;
using SkiaSharp;

namespace PocketMusic.Tests.Acquisition;

public sealed class DownloadCoverTests
{
    private const string Video = "TestVideo01";
    private const string AlbumId = "MPREb_fixture";
    private const string AlbumImage = "/fixture-album=w1200-h1200";

    [Test]
    public async Task SearchSingleWithoutAlbumIdPublishesWithItsVideoCoverAtCommit()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Metadata.Services.SetCoverFromSourcesAsync(false);
        var thumbnail = rig.Image(VideoImage(Video), 1280, 720);
        rig.Download.Engine.Scripts.Enqueue(Webm);
        var choice = ReadSearch();

        Assert.That(choice.Raw.AlbumId, Is.Null);
        var id = await rig.Search.DownloadAsync(choice);
        var publishedWithCover = false;
        rig.Download.Library.Events.Changed += (_, change) =>
        {
            if (change.Kind == LibraryChangeKind.Added)
                publishedWithCover = rig.Download.Library.Count("SELECT count(*) FROM release WHERE artwork_id IS NOT NULL") == 1;
        };

        await rig.Download.RunAsync();

        var job = await rig.Download.JobAsync(id);
        var cover = rig.Cover(job.TrackId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.CoverMissing), Is.EqualTo((DownloadState.Imported, false)));
            Assert.That(publishedWithCover, Is.True);
            Assert.That((cover.Title, cover.Side, cover.Provider), Is.EqualTo(("First Single", 720, "download-thumbnail")));
            Assert.That(cover.Sha256, Is.EqualTo(DownloadCoverService.CropThumbnail(thumbnail)!.Value.Image.Sha256));
            Assert.That(rig.Download.Library.Count("SELECT count(*) FROM file WHERE container='webm' AND artwork_id IS NULL"), Is.EqualTo(1));
        });
        Assert.That((await rig.Metadata.Journal.ReadAsync()).Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.Download));
    }

    [Test]
    public void ThreeAlbumHeadersWithTheSameArtistKeepTheirDistinctReleaseImages()
    {
        var images = new List<string?>();
        foreach (var id in new[] { "one", "two", "three" })
        {
            using var response = JsonDocument.Parse(Fixture("download-album-browse").Replace("fixture-album", id, StringComparison.Ordinal));
            images.Add(YouTubeAlbums.Parse(response.RootElement).CoverUrl);
        }

        Assert.That(images.Distinct().Count(), Is.EqualTo(3), string.Join(", ", images));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AlbumPageTrackUsesAlbumImageAndNeverItsVideoThumbnail(bool available)
    {
        await using var rig = await Rig.CreateAsync();
        const string image = "/4FS5992ARiI40XJhH3F4-ximRbQ87gQEuZWvoaJdkjubCdaehwz0Zhg_Wh8_d83092wvyQqPho_A25qX-w=w1200-h1200-l90-rj";
        var copy = ReadSearch("recorded-album-track-search");
        Assert.That(copy.Raw.AlbumId, Is.EqualTo("MPREb_UJVkovhBHqE"));
        rig.Download.Verifier.Probe = _ => new(true, copy.Raw.DurationMs);
        rig.Metadata.Network.Route(FakeWeb.Path("/youtubei/v1/browse"), request =>
        {
            using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.That(json.RootElement.GetProperty("browseId").GetString(), Is.EqualTo(copy.Raw.AlbumId));
            return FakeWeb.JsonAnswer(Fixture("recorded-album-track-browse"));
        });
        if (available)
            rig.Image(image, 800);
        rig.Image(VideoImage(copy.Raw.Id), 1280, 720);

        var id = await rig.Search.DownloadAsync(copy);
        await rig.Download.RunAsync();

        var job = await rig.Download.JobAsync(id);
        var cover = rig.Cover(job.TrackId!.Value);
        Assert.That(job.Artwork?.TrackCount, Is.EqualTo(2));
        Assert.That(job.Link?.TrackNumber, Is.EqualTo(2), "the recorded edition is matched by title when its video ID differs");
        Assert.That(cover.Title, Is.EqualTo("Hold Me in Your Arms"));
        Assert.That(cover.Provider, Is.EqualTo(available ? "download-release" : null));
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath), Does.Contain(image).And.None.Contains("/vi/").And.None.Contains("/_ShEGO"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SharedSingleAlbumTriesOnlyTheThumbnailSizesThatCanImproveTheCover(bool maxAvailable)
    {
        await using var rig = await Rig.CreateAsync();
        if (maxAvailable)
            rig.Image(VideoImage(Video), 1280, 720);
        rig.Image("/vi/" + Video + "/hq720.jpg", 1280, 720);
        rig.Download.Engine.Scripts.Enqueue(DiscoverSingle);
        rig.Download.Engine.Scripts.Enqueue((unit, root, token) => Transfer(unit, root,
            job => LinkOutput.Started(Fixture("download-link-track"), job), token));

        await rig.Download.Coordinator.ReceiveLinkAsync(DownloadLinks.Parse("https://music.youtube.com/browse/" + AlbumId)!);
        await rig.Download.RunAsync();

        var job = (await rig.Download.Store.GetAllAsync()).Single(j => j.ParentId is not null);
        Assert.That(job.Artwork?.Thumbnails, Has.Count.EqualTo(20));
        Assert.That(rig.Cover(job.TrackId!.Value).Side, Is.EqualTo(720));
        var requested = rig.Metadata.Network.Requests.Where(r => r.Uri.IdnHost == "i.ytimg.com").Select(r => r.Uri.AbsolutePath);
        Assert.That(requested, Is.EqualTo(maxAvailable ? new[] { VideoImage(Video) } :
            new[] { VideoImage(Video), "/vi/" + Video + "/hq720.jpg" }));

        static async IAsyncEnumerable<EngineEvent> DiscoverSingle(DownloadUnit unit, string root,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return LinkOutput.Collection("""
                {"title":"First Single","artist":"Fixture Artist","entries":[{"id":"TestVideo01","title":"First Single"}]}
                """, unit.Owner, edition: null);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ASharedVideoWithoutAlbumMetadataBecomesAPlayableSingleAndRetriesItsCover(bool imageAvailable)
    {
        await using var rig = await Rig.CreateAsync();
        if (imageAvailable)
            rig.Image(VideoImage(Video), 1280, 720);
        rig.Download.Engine.Scripts.Enqueue((unit, root, token) => Transfer(unit, root,
            job => LinkOutput.Started(Fixture("download-link-track"), job) with { Index = null }, token));
        await rig.Download.Coordinator.ReceiveLinkAsync(DownloadLinks.Parse("https://youtu.be/" + Video)!);
        await rig.Download.RunAsync();

        var job = (await rig.Download.Store.GetAllAsync()).Single();
        Assert.That((job.State, job.CoverMissing), Is.EqualTo((DownloadState.Imported, !imageAvailable)));
        var cover = rig.Cover(job.TrackId!.Value);
        Assert.That(cover.Title, Is.EqualTo(job.Title));
        Assert.That(rig.Download.Library.Count("SELECT count(*) FROM v_track_playable_file"), Is.EqualTo(1));
        if (!imageAvailable)
        {
            rig.Image(VideoImage(Video), 1280, 720);
            await rig.RunMaintenanceAsync();
        }
        Assert.That(rig.Cover(job.TrackId.Value).Side, Is.EqualTo(720));
        Assert.That((await rig.Download.JobAsync(job.Id)).CoverMissing, Is.False);
    }

    [Test]
    public async Task SharedAlbumPropagatesItsReleaseCoverToEachTrack()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Image(AlbumImage, 900);
        rig.Download.Engine.Scripts.Enqueue(Discover);

        await rig.Download.Coordinator.ReceiveLinkAsync(DownloadLinks.Parse("https://music.youtube.com/browse/" + AlbumId)!);
        await rig.Download.RunAsync();

        var jobs = await rig.Download.Store.GetAllAsync();
        var children = jobs.Where(j => j.ParentId is not null).ToList();
        Assert.That(children, Has.Count.EqualTo(2));
        Assert.That(children.Select(j => j.State), Is.All.EqualTo(DownloadState.Imported),
            string.Join(", ", children.Select(j => $"{j.Title}: {j.Reason} ({j.ErrorDetail})")));
        Assert.That(children.Select(j => rig.Cover(j.TrackId!.Value).Id).Distinct(), Has.Exactly(1).Items);
        Assert.That(rig.Cover(children[0].TrackId!.Value).Side, Is.EqualTo(900));
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == AlbumImage), Is.EqualTo(1));

        var laterTrack = DownloadHarness.Item("TestVideo03", "Third Song", album: "Fixture Album") with
        {
            Artist = "Fixture Artist",
            Artwork = new("YouTubeMusic", AlbumId, "https://yt3.googleusercontent.com" + AlbumImage, 3),
        };
        var later = await rig.Download.Coordinator.EnqueueAsync(new(DownloadKind.Track, laterTrack));
        await rig.Download.RunAsync();
        var laterJob = await rig.Download.JobAsync(later);
        Assert.That(rig.Cover(laterJob.TrackId!.Value).Id, Is.EqualTo(rig.Cover(children[0].TrackId!.Value).Id));
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == AlbumImage), Is.EqualTo(1));

        static async IAsyncEnumerable<EngineEvent> Discover(DownloadUnit unit, string root,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            using var page = JsonDocument.Parse(Fixture("download-album-browse"));
            yield return LinkOutput.Collection("""
                {"title":"Fixture Album","entries":[
                    {"id":"TestVideo01","title":"First Single"},{"id":"TestVideo02","title":"Second Song"}]}
                """, unit.Owner, YouTubeAlbums.Parse(page.RootElement));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DiscographyPrefersTheKnownArchiveEditionThenUsesTheSourceRelease(bool archiveAvailable)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        const string mbid = "f5213b19-e660-42c6-950e-88211783d268";
        if (archiveAvailable)
            rig.Image("/release/" + mbid + "/front-1200", 1000);
        rig.Metadata.Network.Route(FakeWeb.Path("/youtubei/v1/browse"), _ => FakeWeb.JsonAnswer(Fixture("download-album-browse")));
        rig.Image(AlbumImage, 850);
        var edition = new DiscographyEdition(mbid, null!, "Fixture Album", "Fixture Artist", null, null, true,
            [new(1, 1, 1, "First Single", null)], Types: ReleaseTypes.Album);
        var track = new AlbumCopyTrack(1, Video, "First Single", null);
        var candidate = new AlbumCandidate(new AlbumCopy(AlbumId, edition.Title, edition.Artist, [track], 1, IsPlaylist: false),
            new Dictionary<int, AlbumCopyTrack> { [1] = track }, 1);
        var id = await rig.Download.Coordinator.EnqueueAsync(DiscographyDownloads.Request(
            new(edition, new(new Dictionary<int, OwnedTrack>(), 1), [candidate]), false));

        await rig.Download.RunAsync();

        var job = (await rig.Download.ChildrenAsync(id)).Single();
        var cover = rig.Cover(job.TrackId!.Value);
        Assert.That(cover.Provider, Is.EqualTo(archiveAvailable ? "caa" : "download-release"));
        Assert.That(rig.Metadata.Network.Requests[0].Uri.IdnHost, Is.EqualTo("coverartarchive.org"));
        Assert.That(rig.Metadata.Network.Requests.Any(r => r.Uri.AbsolutePath == AlbumImage), Is.EqualTo(!archiveAvailable));
    }

    [Test]
    public async Task BandcampAlbumUsesVerifiedReleaseArtFromItsCatalog()
    {
        await using var rig = await Rig.CreateAsync();
        var fixture = new BandcampFixture(rig.Download);
        fixture.Web.Json(BandcampFixture.Release("101"), BandcampFixture.Read("release-paid"));
        var audio = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(rig.Download.Library.Root, "stream.mp3"), "Fixture", "Artist", "Album"));
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) });
        var client = fixture.Client();
        rig.Use(new YtDlpDownloadEngine(new DiscographyRig.CatalogRuntime(), rig.Download.Library.Log.For<YtDlpDownloadEngine>(),
            [new BandcampSource(client, rig.Download.Files)]));
        rig.Image("/img/a0000002101_10.jpg", 1000);
        var edition = (await new BandcampDiscography(client).EditionAsync(new("Bandcamp:a:101", "Signal Atlas", ReleaseTypes.None)
        {
            Source = "Bandcamp", SourceId = "101", SourcePageId = "11", SourceType = "a",
        }, default))!;
        var playable = edition.Tracks.First(t => t.StreamAvailable == true);
        rig.Download.Verifier.Probe = _ => new(true, playable.DurationMs);
        var copy = ResultNormalizer.Normalize(new(PocketMusic.Core.Sources.RawKind.Track, "Bandcamp", playable.VideoId!, playable.Title,
            [edition.Artist], edition.Title, playable.DurationMs, 1)
        { ArtistId = "11", AlbumId = "101", Url = playable.SourceUrl });
        var id = await rig.Download.Coordinator.EnqueueAsync(NetworkDownloads.Track(copy));

        await rig.Download.RunAsync();

        var job = await rig.Download.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported), job.ErrorDetail);
        Assert.That(rig.Cover(job.TrackId!.Value).Side, Is.EqualTo(1000));
        Assert.That((await rig.Metadata.Journal.ReadAsync()).Count(e => e is
            { Provider: OutboundProvider.Bandcamp, Operation: OutboundOperation.Download }), Is.EqualTo(1));
    }

    [Test]
    public async Task SoundCloudTrackUsesItsArtworkAndNeverTheUploaderAvatar()
    {
        await using var rig = await Rig.CreateAsync();
        await using var sc = await SoundCloudRig.CreateAsync();
        var runtime = new SoundCloudRuntime();
        var source = new SoundCloudSource(runtime, sc.Client, rig.Download.Library.Log.For<SoundCloudSource>());
        rig.Use(new YtDlpDownloadEngine(runtime, rig.Download.Library.Log.For<YtDlpDownloadEngine>(), [source]));
        sc.Track("track-downloadable.json");
        runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        var track = SoundCloudParser.Track(SoundCloudFixtures.Read("track-downloadable.json"));
        rig.Download.Verifier.Probe = _ => new(true, track.DurationMs);
        var path = new Uri(track.ArtworkUrl!).AbsolutePath.Replace("-large.", "-original.", StringComparison.Ordinal);
        rig.Image(path, 650, 540);
        var result = SoundCloudResults.Track(track) with { Album = "A set listed in the track metadata" };
        var id = await rig.Download.Coordinator.EnqueueAsync(NetworkDownloads.Track(ResultNormalizer.Normalize(result)));

        await rig.Download.RunAsync();

        var job = await rig.Download.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported), job.ErrorDetail);
        Assert.That(rig.Cover(job.TrackId!.Value).Side, Is.EqualTo(540));
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath), Has.None.Contains("/avatars-"));
    }

    [Test]
    public void ThumbnailIsCroppedFromTheCenterWithoutUpscalingAndCappedAt1200()
    {
        using var input = new SKBitmap(2560, 1440);
        using var canvas = new SKCanvas(input);
        using var paint = new SKPaint { Color = SKColors.Lime };
        canvas.Clear(SKColors.Red);
        canvas.DrawRect(560, 0, 1440, 1440, paint);
        using var encoded = input.Encode(SKEncodedImageFormat.Jpeg, 98);

        var cropped = DownloadCoverService.CropThumbnail(encoded.ToArray());
        var small = DownloadCoverService.CropThumbnail(CoverFixtures.Image(640, 360));

        Assert.That((cropped?.Image.Width, cropped?.Image.Height), Is.EqualTo((1200, 1200)));
        Assert.That(small?.Image.Side, Is.EqualTo(360));
        Assert.That(DownloadCoverService.CropThumbnail(encoded.ToArray()[..100]), Is.Null);
        using var output = SKBitmap.Decode(cropped!.Value.Bytes);
        Assert.That(output.GetPixel(10, 600).Green, Is.GreaterThan(220));
        Assert.That(output.GetPixel(1189, 600).Green, Is.GreaterThan(220));
    }

    [Test]
    public async Task DistinctSourceEditionsOfOneArtistShareAnArtworkRowOnlyForEqualBytes()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Image("/edition-a", 720);
        rig.Image("/edition-b", 800);
        rig.Image("/edition-c", 720);
        var jobs = new List<long>();
        foreach (var suffix in new[] { "a", "b", "c" })
        {
            var item = DownloadHarness.Item("video" + suffix, "Single " + suffix, album: "Self Titled") with
            { Artwork = new("YouTubeMusic", "MPREb_" + suffix, "https://yt3.googleusercontent.com/edition-" + suffix, 1) };
            jobs.Add(await rig.Download.Coordinator.EnqueueAsync(new(DownloadKind.Track, item)));
        }

        await rig.Download.RunAsync();

        var tracks = await Task.WhenAll(jobs.Select(rig.Download.JobAsync));
        var covers = tracks.Select(j => rig.Cover(j.TrackId!.Value)).ToArray();
        Assert.That(covers.Select(c => c.Id).Distinct().Count(), Is.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(covers[0].ArtworkId, Is.Not.EqualTo(covers[1].ArtworkId));
            Assert.That(covers[0].ArtworkId, Is.EqualTo(covers[2].ArtworkId));
            Assert.That(covers[0].Sha256, Is.EqualTo(covers[2].Sha256));
        });
    }

    [Test]
    public async Task Image404LeavesAnImportedJobAndNextMaintenanceRetriesWithConsent()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Metadata.Services.SetCoverFromSourcesAsync(false);
        var id = await rig.Search.DownloadAsync(ReadSearch());
        await rig.Download.RunAsync();

        var missing = await rig.Download.JobAsync(id);
        var release = rig.Cover(missing.TrackId!.Value).Id;
        Assert.That((missing.State, missing.CoverMissing), Is.EqualTo((DownloadState.Imported, true)));
        Assert.That(rig.Cover(missing.TrackId.Value).ArtworkId, Is.Null);

        rig.Image(VideoImage(Video), 850, 600);
        rig.Metadata.Network.Requests.Clear();
        await rig.RunMaintenanceAsync();
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);

        await rig.Metadata.Services.SetCoverFromSourcesAsync(true);
        await rig.RunMaintenanceAsync();
        Assert.That((await rig.Download.JobAsync(id)).CoverMissing, Is.False);
        Assert.That(rig.Cover(missing.TrackId.Value).Id, Is.EqualTo(release));
        Assert.That((await rig.Metadata.Journal.ReadAsync()).Any(e => e.Operation == OutboundOperation.CoverFromSources), Is.True);
    }

    [Test]
    public async Task DownloadCoverRepairUsesTheGrantCapturedByItsMaintenancePortion()
    {
        await using var rig = await Rig.CreateAsync();
        var id = await rig.Search.DownloadAsync(ReadSearch());
        await rig.Download.RunAsync();
        var job = await rig.Download.JobAsync(id);
        Assert.That(job.CoverMissing, Is.True);
        var release = rig.Cover(job.TrackId!.Value).Id;
        rig.Image(VideoImage(Video), 1280, 720);
        rig.Metadata.Network.Requests.Clear();

        await rig.Maintenance.PrepareAsync(default);
        Assert.That(await rig.Maintenance.NextAsync(null, 50, default), Does.Contain(release));
        await rig.Metadata.Services.SetCoverFromSourcesAsync(false);
        await rig.Metadata.Services.SetCoverFromSourcesAsync(true);
        await rig.Maintenance.ProcessAsync(release, default);
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);

        rig.Metadata.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        await rig.RunMaintenanceAsync();
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
        Assert.That((await rig.Download.JobAsync(id)).CoverMissing, Is.True);

        rig.Metadata.Services.SetEnabled(OutboundProvider.YouTubeMusic, true);
        await rig.RunMaintenanceAsync();
        Assert.That((await rig.Download.JobAsync(id)).CoverMissing, Is.False);
    }

    [Test]
    public async Task TemporaryThumbnailFailureDuringRepairDoesNotCacheAMissingCover()
    {
        await using var rig = await Rig.CreateAsync();
        var failed = true;
        var bytes = CoverFixtures.Image(1280, 720);
        rig.Metadata.Network.Route(uri => uri.Host == "i.ytimg.com", request =>
            failed ? new(HttpStatusCode.ServiceUnavailable) : request.RequestUri!.AbsolutePath == VideoImage(Video)
                ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } : new(HttpStatusCode.NotFound));
        var job = await rig.Search.DownloadAsync(ReadSearch());
        await rig.Download.RunAsync();
        await rig.RunMaintenanceAsync();
        Assert.That((await rig.Download.JobAsync(job)).CoverMissing, Is.True);

        failed = false;
        await rig.RunMaintenanceAsync();

        Assert.That((await rig.Download.JobAsync(job)).CoverMissing, Is.False);
    }

    [Test]
    public async Task DownloadedAlbumCanUseTheArchiveWithSourceConsentOff()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        await rig.Metadata.Services.SetCoverFromSourcesAsync(false);
        var (_, track, _) = await rig.Metadata.ImportAsync("Song", "Artist", "Album", source: ProvenanceSource.Download);
        await rig.RecordImportedAsync(DownloadHarness.Item(Video, "Song", album: "Album"), track);
        var release = rig.Cover(track).Id;
        await rig.Download.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE release SET mbid=@mbid WHERE id=@id",
            ("@mbid", CoverPolicyTests.Release), ("@id", release)));
        rig.Image($"/release/{CoverPolicyTests.Release}/front-1200", 1200);

        await rig.RunMaintenanceAsync();

        Assert.That(rig.Cover(track).Provider, Is.EqualTo("caa"));
        var entry = (await rig.Metadata.Journal.ReadAsync()).Single();
        Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.FileEnrichment));
    }

    [Test]
    public async Task DownloadedAlbumWithoutSavedReleaseArtFallsBackToVerifiedSourceSearch()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, track, _) = await rig.Metadata.ImportAsync("Song", "Artist", "Album", source: ProvenanceSource.Download);
        await rig.RecordImportedAsync(DownloadHarness.Item(Video, "Song", album: "Album") with { Link = new(LinkType.Track) }, track);
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/search"), Fixture("search"))
            .Json(FakeWeb.Path("/youtubei/v1/browse"), Fixture("browse"));
        rig.Image("/album-art=w1200-h1200", 1200);

        await rig.RunMaintenanceAsync();

        Assert.That(rig.Cover(track).Provider, Is.EqualTo("ytmusic"));
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[]
        {
            "/youtubei/v1/search", "/youtubei/v1/browse", "/album-art=w1200-h1200",
        }));
    }

    [Test]
    public async Task SearchSingleDoesNotClaimALocalAlbumWithTheSameTitle()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, localTrack, _) = await rig.Metadata.ImportAsync("Local Track", "Fixture Artist", "First Single");
        var localRelease = rig.Cover(localTrack).Id;
        var id = await rig.Search.DownloadAsync(ReadSearch());
        await rig.Download.RunAsync();

        var single = await rig.Download.JobAsync(id);
        Assert.That(rig.Cover(single.TrackId!.Value).Id, Is.Not.EqualTo(localRelease));
        Assert.That(rig.Download.Library.Read(c => c.Scalar<string>("SELECT download_source_key FROM release WHERE id=@id",
            ("@id", localRelease))), Is.Null);

        var track = DownloadHarness.Item("NextVideo01", "Next Track", album: "First Single") with
        {
            Artist = "Fixture Artist",
            Artwork = new("YouTubeMusic", "MPREb_full", TrackCount: 2),
        };
        var full = await rig.Download.Coordinator.EnqueueAsync(new(DownloadKind.Track, track));
        await rig.Download.RunAsync();

        Assert.That(rig.Cover((await rig.Download.JobAsync(full)).TrackId!.Value).Id, Is.EqualTo(localRelease));
        Assert.That(rig.Download.Library.Count("SELECT count(*) FROM release"), Is.EqualTo(2));
    }

    // The runner names the album of a song after the song itself; the file may name the real one.
    private static async Task<long> PublishSongAsync(Rig rig, string title, string? album, int number)
    {
        var path = Library.AudioFiles.Tagged(Path.Combine(rig.Download.Safety.Directories.StagingDirectory, title + ".mp3"), title, "Fixture Artist", album);
        var result = await rig.Download.Safety.Publisher.PublishAsync(new PublishRequest(PublishKind.Download, path, Staging: true,
            ProvenanceSourceId: "SoundCloud:" + number, Hints: new TagHints(title, "Fixture Artist", title, number, AlbumArtist: "Fixture Artist")
            {
                ReleaseSourceKey = "track:SoundCloud:" + number,
            }));
        Assert.That(result.IsSuccess, Is.True);
        return result.TrackId!.Value;
    }

    [Test]
    public async Task SongsOfOneAlbumDownloadedAloneAreOneAlbum()
    {
        await using var rig = await Rig.CreateAsync();
        var first = await PublishSongAsync(rig, "First", "Mixtape", 5);
        var second = await PublishSongAsync(rig, "Second", "Mixtape", 9);
        var alone = await PublishSongAsync(rig, "Alone", null, 11);

        Assert.That(rig.Cover(second).Id, Is.EqualTo(rig.Cover(first).Id));
        Assert.That(rig.Cover(alone).Id, Is.Not.EqualTo(rig.Cover(first).Id));
        Assert.That(rig.Download.Library.Read(c => c.Query("SELECT title || '|' || coalesce(download_source_key,'-') FROM release ORDER BY id", r => r.GetString(0))),
            Is.EqualTo(new[] { "Mixtape|-", "Alone|track:SoundCloud:11" }));
    }

    [TestCase(0, 1)]
    [TestCase(1, 1)]
    [TestCase(2, 5)]
    public async Task AlbumsThatFellApartAreGatheredOnce(int others, int albums)
    {
        await using var rig = await Rig.CreateAsync();
        var lib = rig.Download.Library;
        var tracks = new List<long>();
        for (var i = 1; i <= 3 + others; i++)
            tracks.Add(await PublishSongAsync(rig, "Song " + i, "Mixtape", i));
        // As the version before left it: an album for every song; the others came from the pages of albums.
        await lib.Writer.ExecuteAsync(c =>
        {
            var release = c.Scalar<long>("SELECT id FROM release");
            for (var i = 0; i < tracks.Count; i++)
            {
                var part = i == 0 ? release : c.Insert("""
                    INSERT INTO release(title,title_norm,album_artist_id,disc_count,created_at,release_group_id)
                    SELECT title,title_norm,album_artist_id,1,0,release_group_id FROM release WHERE id=@r
                    """, ("@r", release));
                c.Execute("UPDATE track SET release_id=@r WHERE id=@t", ("@r", part), ("@t", tracks[i]));
                c.Execute("UPDATE release SET download_source_key=@k WHERE id=@r", ("@r", part), ("@k", i < 3 ? "track:SoundCloud:" + i : "SoundCloud:" + i));
            }

            return c.Execute("DELETE FROM app_state WHERE key='download_artwork.split_albums'");
        });

        await rig.RunMaintenanceAsync();

        Assert.That(lib.Count("SELECT count(*) FROM release"), Is.EqualTo(albums));
        Assert.That(lib.Count("SELECT count(*) FROM track WHERE state='active' AND release_id IS NOT NULL"), Is.EqualTo(tracks.Count));
        if (albums == 1)
        {
            Assert.That(lib.Read(c => c.Scalar<string>("SELECT download_source_key FROM release")), Is.EqualTo(others == 0 ? null : "SoundCloud:3"));
            Assert.That(await PublishSongAsync(rig, "Later", "Mixtape", 40), Is.GreaterThan(0));
            Assert.That(lib.Count("SELECT count(*) FROM release"), Is.EqualTo(1), "the next song goes there too");
        }

        Assert.That(lib.Database.Read(c => c.Query("PRAGMA foreign_key_check", r => r.GetString(0))), Is.Empty);
    }

    [Test]
    public async Task ASongThatNamesItsAlbumIsNotPutIntoASingleOrAnyOfTwoEditions()
    {
        await using var rig = await Rig.CreateAsync();
        var lib = rig.Download.Library;
        var single = await PublishSongAsync(rig, "Live", null, 1);
        var first = await PublishSongAsync(rig, "First", "Live", 2);
        Assert.That(rig.Cover(first).Id, Is.Not.EqualTo(rig.Cover(single).Id));

        // Two pages of one name, each with a song: the next song gets an album of its own, and the one after it joins that.
        var other = await PublishSongAsync(rig, "Other", "Live", 5);
        await lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE release SET download_source_key='SoundCloud:a' WHERE download_source_key IS NULL");
            var page = c.Insert("""
                INSERT INTO release(title,title_norm,album_artist_id,disc_count,created_at,download_source_key)
                SELECT title,title_norm,album_artist_id,1,0,'SoundCloud:b' FROM release WHERE download_source_key='SoundCloud:a'
                """);
            return c.Execute("UPDATE track SET release_id=@r WHERE id=@t", ("@r", page), ("@t", other));
        });
        var second = await PublishSongAsync(rig, "Second", "Live", 3);
        var third = await PublishSongAsync(rig, "Third", "Live", 4);

        Assert.That(lib.Read(c => c.Scalar<string>("SELECT coalesce(download_source_key,'-') FROM release WHERE id=@id", ("@id", rig.Cover(second).Id))), Is.EqualTo("-"));
        Assert.That(rig.Cover(third).Id, Is.EqualTo(rig.Cover(second).Id));
    }

    // The album the songs of the other source are in, and one more song that is an album by itself under the same name.
    [TestCase("Mixtape", null, null, 1, TestName = "A song whose download had another name goes to its album")]
    [TestCase("Mixtape", "Mixtape", null, 2, TestName = "A renamed single stays an album")]
    [TestCase("Mixtape", "", null, 2, TestName = "A song nothing is known about stays an album")]
    [TestCase("Other", null, null, 2, TestName = "A song whose file names another album stays an album")]
    [TestCase("Mixtape", null, "other", 2, TestName = "Two albums of MusicBrainz stay two")]
    public async Task OnlyASongOfTheAlbumIsGathered(string fileAlbum, string? download, string? group, int albums)
    {
        await using var rig = await Rig.CreateAsync();
        var lib = rig.Download.Library;
        var whole = await PublishSongAsync(rig, "First", "Mixtape", 1);
        var song = await PublishSongAsync(rig, "Second", "Mixtape", 2);
        var target = rig.Cover(whole).Id;
        if (download != "")
            await rig.RecordImportedAsync(DownloadHarness.Item("song2", download ?? "Second"), song);
        var part = await lib.Writer.ExecuteAsync(c =>
        {
            var release = c.Insert("""
                INSERT INTO release(title,title_norm,album_artist_id,disc_count,created_at,download_source_key)
                SELECT title,title_norm,album_artist_id,1,0,'track:SoundCloud:2' FROM release WHERE id=@r
                """, ("@r", target));
            c.Execute("UPDATE track SET release_id=@r WHERE id=@t", ("@r", release), ("@t", song));
            c.Execute("UPDATE file SET fact_album_norm=@a WHERE id IN (SELECT file_id FROM track_file WHERE track_id=@t)", ("@a", NameNormalizer.Normalize(fileAlbum)), ("@t", song));
            if (group is not null)
            {
                foreach (var (id, mbid) in new[] { (target, "one"), (release, group) })
                {
                    var g = c.Insert("INSERT INTO release_group(mbid,title,artist_id) SELECT @m,title,album_artist_id FROM release WHERE id=@r", ("@m", mbid), ("@r", id));
                    c.Execute("UPDATE release SET release_group_id=@g WHERE id=@r", ("@g", g), ("@r", id));
                }
            }

            c.Execute("INSERT INTO resume_point(object_type,object_id,track_id,source_index,updated_at_utc,radio_title) VALUES('album_radio',@r,@t,0,1,'Mixtape')", ("@r", release), ("@t", song));
            c.Execute("""
                INSERT OR REPLACE INTO playback_state(id,position_ms,shuffle,shuffle_seed,repeat_mode,source_type,source_id,updated_at) VALUES(1,0,0,0,0,'radio','album:' || @r,0)
                """, ("@r", release));
            c.Execute("DELETE FROM app_state WHERE key='download_artwork.split_albums'");
            return release;
        });

        await rig.RunMaintenanceAsync();

        var left = albums == 1 ? target : part;
        Assert.That(lib.Count("SELECT count(*) FROM release"), Is.EqualTo(albums));
        Assert.That(rig.Cover(song).Id, Is.EqualTo(left));
        Assert.That(lib.Read(c => c.Scalar<long>("SELECT object_id FROM resume_point WHERE object_type='album_radio'")), Is.EqualTo(left));
        Assert.That(lib.Read(c => c.Scalar<string>("SELECT source_id FROM playback_state")), Is.EqualTo("album:" + left));
    }

    [Test]
    public async Task TheOnlySongOfAnAlbumIsFoundByTheNextOne()
    {
        await using var rig = await Rig.CreateAsync();
        var lib = rig.Download.Library;
        var first = await PublishSongAsync(rig, "First", "Mixtape", 1);
        await rig.RecordImportedAsync(DownloadHarness.Item("song1", "First"), first);
        await lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE release SET download_source_key='track:SoundCloud:1'");
            return c.Execute("DELETE FROM app_state WHERE key='download_artwork.split_albums'");
        });

        await rig.RunMaintenanceAsync();
        var second = await PublishSongAsync(rig, "Second", "Mixtape", 2);

        Assert.That(rig.Cover(second).Id, Is.EqualTo(rig.Cover(first).Id));
    }

    [TestCase("SoundCloud:1", true)]
    [TestCase("YouTube:1", false)]
    public async Task TheCoverOfASoundCloudSongServesItsAlbum(string reference, bool stays)
    {
        await using var rig = await Rig.CreateAsync();
        var lib = rig.Download.Library;
        var first = await PublishSongAsync(rig, "First", "Mixtape", 1);
        var release = rig.Cover(first).Id;
        await lib.Writer.ExecuteAsync(c =>
        {
            var art = c.Insert("INSERT INTO artwork(sha256,mime,width,height,source_path,source_kind) VALUES('aa','image/jpeg',500,500,'/a.jpg','folder')");
            c.Execute("INSERT INTO cover_origin(release_id,artwork_id,provider,ref,width,height,sha256,requested_size,app_managed) VALUES(@r,@a,'download-thumbnail',@ref,500,500,'aa',0,1)",
                ("@r", release), ("@a", art), ("@ref", reference));
            return c.Execute("UPDATE release SET artwork_id=@a WHERE id=@r", ("@a", art), ("@r", release));
        });

        await PublishSongAsync(rig, "Second", "Mixtape", 2);

        Assert.That(lib.Read(c => c.Scalar<long?>("SELECT artwork_id FROM release WHERE id=@r", ("@r", release))) is not null, Is.EqualTo(stays));
    }

    [Test]
    public async Task LegacyGroupingUsesTheSameSingleEvidenceAcrossSources()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Metadata.Services.SetCoverFromSourcesAsync(false);
        var singles = new List<long>();
        var videos = new List<long>();
        for (var i = 0; i < 2; i++)
        {
            var source = i == 0 ? "YouTubeMusic" : "SoundCloud";
            var (_, single, _) = await rig.Metadata.ImportAsync("Single " + i, "Artist", subfolder: "Singles", source: ProvenanceSource.Download);
            var (_, video, _) = await rig.Metadata.ImportAsync("Video " + i, "Artist", subfolder: "Singles", source: ProvenanceSource.Download);
            await rig.RecordImportedAsync(DownloadHarness.Item("LegacySong" + i, "Single " + i) with
            { Source = source, Link = new(LinkType.Track, Matched: true) }, single);
            await rig.RecordImportedAsync(DownloadHarness.Item("LegacyClip" + i, "Video " + i) with
            { Source = source, Link = new(LinkType.Track) }, video);
            singles.Add(single);
            videos.Add(video);
        }

        await rig.RunMaintenanceAsync();

        Assert.That(singles.Select(t => rig.Cover(t).Title), Is.EqualTo(new[] { "Single 0", "Single 1" }));
        Assert.That(videos.Select(t => rig.Cover(t).Title), Is.EqualTo(new[] { "Video 0", "Video 1" }));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task RepairKeepsAnOwnerSelectedCoverFromAnotherEdition()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        var tracks = new List<CoverTrack>();
        var mbids = new[] { CoverPolicyTests.Release, "f5213b19-e660-42c6-950e-88211783d268" };
        rig.Image($"/release-group/{CoverPolicyTests.Group}/front-250", 250);
        await rig.Metadata.Covers.GetGroupFrontAsync(CoverPolicyTests.Group, OutboundIntent.ArtistDiscography, default);
        for (var i = 0; i < mbids.Length; i++)
        {
            var title = "Edition " + i;
            var release = await CoverPolicyTests.AlbumAsync(rig.Metadata, album: title, mbid: mbids[i]);
            var track = rig.Download.Library.Read(c => CoverAlbum.Read(c, release))!.Tracks.Single();
            tracks.Add(track);
            await rig.RecordImportedAsync(DownloadHarness.Item("TestVideo0" + (i + 1), track.Title, album: title) with
            { Artwork = new("YouTubeMusic", "MPREb_owner" + i, "https://yt3.googleusercontent.com/owner-" + i, 1) }, track.Id);
            Assert.That(await rig.Policy.UseOtherEditionAsync(release), Is.EqualTo(AlbumCoverActionResult.Applied));
            rig.Image($"/release/{mbids[i]}/front-1200", 1200);
            rig.Image("/owner-" + i, 1200);
        }

        var artwork = rig.Cover(tracks[0].Id).ArtworkId;
        Assert.That(rig.Cover(tracks[1].Id).ArtworkId, Is.EqualTo(artwork));
        rig.Metadata.Network.Requests.Clear();

        await rig.RunMaintenanceAsync();

        Assert.That(tracks.Select(t => rig.Cover(t.Id).ArtworkId), Is.All.EqualTo(artwork));
        Assert.That(tracks.Select(t => rig.Cover(t.Id).Provider), Is.All.EqualTo("caa-group"));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task MaintenanceRetriesAnArchiveMissForAKnownDownloadEdition()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/search"), """{"tabbedSearchResultsRenderer":{"tabs":[]}}""");
        const string mbid = "f5213b19-e660-42c6-950e-88211783d268";
        var edition = new DiscographyEdition(mbid, null!, "Fixture Album", "Fixture Artist", null, null, true,
            [new(1, 1, 1, "First Single", null)], Types: ReleaseTypes.Album);
        var track = new AlbumCopyTrack(1, Video, "First Single", null);
        var copy = new AlbumCopy(AlbumId, edition.Title, edition.Artist, [track], 1, IsPlaylist: false);
        var candidate = new AlbumCandidate(copy, new Dictionary<int, AlbumCopyTrack> { [1] = track }, 1);
        var id = await rig.Download.Coordinator.EnqueueAsync(DiscographyDownloads.Request(
            new(edition, new(new Dictionary<int, OwnedTrack>(), 1), [candidate]), false));
        await rig.Download.RunAsync();

        var child = (await rig.Download.ChildrenAsync(id)).Single();
        Assert.That((child.State, child.CoverMissing), Is.EqualTo((DownloadState.Imported, true)));
        Assert.That(rig.Metadata.Network.CoverArtCalls, Is.EqualTo(3));

        await rig.RunMaintenanceAsync();
        Assert.That(rig.Metadata.Network.CoverArtCalls, Is.EqualTo(6));
        var archiveOperations = (await rig.Metadata.Journal.ReadAsync())
            .Where(e => e.Provider == OutboundProvider.CoverArtArchive).Select(e => e.Operation);
        Assert.That(archiveOperations, Does.Contain(OutboundOperation.FileEnrichment));
        Assert.That(archiveOperations, Does.Not.Contain(OutboundOperation.CoverFromSources));
        rig.Image("/release/" + mbid + "/front-1200", 1200);
        var previous = rig.Metadata.Network.Requests.Count;
        await rig.RunMaintenanceAsync();
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(previous));

        rig.Download.Library.Time.Advance(rig.Metadata.Tuning.MissingCoverTtl + TimeSpan.FromSeconds(1));
        await rig.RunMaintenanceAsync();

        Assert.That(rig.Cover(child.TrackId!.Value).Provider, Is.EqualTo("caa"));
        Assert.That((await rig.Download.JobAsync(child.Id)).CoverMissing, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PublicationResumesAfterRenameAndOnlyAttachesAnAvailableAsset(bool available)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Image(AlbumImage, 800);
        var cover = await rig.Artwork.PrepareAsync(new("YouTubeMusic", AlbumId, "https://yt3.googleusercontent.com" + AlbumImage, 2),
            null, "YouTubeMusic", Video, false, OutboundIntent.SelectedDownload(false), default);
        Assert.That(cover, Is.Not.Null);
        await rig.Policy.PrepareRefreshAsync(default);
        Assert.That(File.Exists(cover!.Path), Is.True, "a recent asset may still be awaiting its journal row");
        var safety = rig.Download.Safety;
        var path = safety.Stage("First Single", "Fixture Artist", "Fixture Album", 1);
        safety.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));
        Assert.ThrowsAsync<SimulatedCrash>(() => safety.Publisher.PublishAsync(
            new PublishRequest(PublishKind.Download, path, Staging: true, ProvenanceSourceId: "YouTubeMusic:" + Video,
                Hints: new TagHints("First Single", "Fixture Artist", "Fixture Album", 1) { Cover = cover, ReleaseSourceKey = AlbumId })));
        Assert.That(rig.Download.Library.Count("SELECT count(*) FROM track"), Is.Zero);

        File.SetLastWriteTimeUtc(cover.Path, DateTime.UtcNow.AddHours(-1));
        await rig.Policy.PrepareRefreshAsync(default);
        Assert.That(File.Exists(cover.Path), Is.True, "an older asset still belongs to the unfinished publication");
        if (!available)
            File.Delete(cover.Path);
        rig.Metadata.Network.Requests.Clear();
        safety.Restart();
        await safety.Reconciler.ReconcileAsync(default);

        Assert.That(rig.Download.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
        Assert.That(rig.Download.Library.Count("SELECT count(*) FROM release WHERE artwork_id IS NOT NULL"), Is.EqualTo(available ? 1 : 0));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task AStageSearchCollaborationWithAnAlbumTitleRecoversByVideoId()
    {
        await using var rig = await Rig.CreateAsync();
        const string title = "Song (feat. Guest)";
        var (_, track, _) = await rig.Metadata.ImportAsync(title, "Artist, Guest", title, source: ProvenanceSource.Download);
        await rig.RecordImportedAsync(DownloadHarness.Item(Video, title, album: title), track);
        rig.Image(VideoImage(Video), 1280, 720);

        await rig.RunMaintenanceAsync();

        Assert.That((rig.Cover(track).Provider, rig.Cover(track).Side), Is.EqualTo(("download-thumbnail", 720)));
    }

    [Test]
    public async Task UpgradeRecoversTwoMissingSinglesAndRechecksThreeSharedCoversWithoutReplacingOwnerArt()
    {
        await using var rig = await Rig.CreateAsync();
        var tracks = new List<long>();
        for (var i = 0; i < 6; i++)
        {
            var title = "Synthetic Single " + i;
            var album = i == 0 ? null : title;
            var (file, track, _) = await rig.Metadata.ImportAsync(title, "Fixture Artist", album, subfolder: album is null ? "Singles" : null, source: ProvenanceSource.Download);
            tracks.Add(track);
            var id = "OldVideo00" + i;
            await rig.Download.Library.Writer.ExecuteAsync(c => c.Execute(
                "UPDATE provenance SET source_id=@source,url=@url WHERE file_id=@file",
                ("@source", "YouTubeMusic:" + id), ("@url", "https://music.youtube.com/watch?v=" + id), ("@file", file)));
            if (i == 0)
            {
                var oldSearch = DownloadHarness.Item(id, title) with { Link = new(LinkType.Track, Matched: true) };
                await rig.RecordImportedAsync(oldSearch, track);
                rig.Image(VideoImage(id), 800, 600);
            }
            if (i == 1)
            {
                const string savedUrl = "https://lh3.googleusercontent.com/legacy-single=w1200-h1200";
                var item = DownloadHarness.Item(id, title, album: album) with
                {
                    Cover = new("MPREb_saved", savedUrl, [new(1, id, title, null)]),
                };
                await rig.RecordImportedAsync(item, track);
                rig.Image("/legacy-single=w1200-h1200", 620);
            }
        }

        var ids = tracks.Skip(2).Select(t => rig.Cover(t).Id).ToArray();
        var old = CoverFixtures.Image(900);
        var oldPath = Path.Combine(rig.Download.Library.Root, "old-cover.jpg");
        File.WriteAllBytes(oldPath, old);
        await rig.Download.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO artwork (id,sha256,source_kind,source_path,width,height,mime) VALUES (17,@sha,'folder',@path,900,900,'image/jpeg')",
                ("@sha", CoverImageFacts.ContentHash(old)), ("@path", oldPath));
            for (var i = 0; i < ids.Length; i++)
            {
                c.Execute("UPDATE release SET artwork_id=17 WHERE id=@id", ("@id", ids[i]));
                c.Execute("""
                    INSERT INTO cover_origin (release_id,artwork_id,provider,ref,sha256,app_managed)
                    VALUES (@release,17,@provider,@source,@sha,@managed)
                    """, ("@release", ids[i]), ("@source", "MPREb_old" + i), ("@sha", CoverImageFacts.ContentHash(old)),
                    ("@provider", i < 3 ? "ytmusic" : "owner"), ("@managed", i < 3));
            }
        });
        rig.Metadata.Network.Route(FakeWeb.Path("/youtubei/v1/browse"), request =>
        {
            using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var album = json.RootElement.GetProperty("browseId").GetString()!;
            return FakeWeb.JsonAnswer(Fixture("download-album-browse").Replace("fixture-album", album, StringComparison.Ordinal));
        });
        for (var i = 0; i < 3; i++)
            rig.Image("/MPREb_old" + i + "=w1200-h1200", 700 + i);

        await rig.RunMaintenanceAsync();

        var results = tracks.Select(rig.Cover).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(results.Take(5).Select(c => c.ArtworkId), Has.None.Null.And.None.EqualTo(17));
            Assert.That(results.Take(5).Select(c => c.ArtworkId).Distinct().Count(), Is.EqualTo(5));
            Assert.That(results[5].ArtworkId, Is.EqualTo(17));
            Assert.That(results[5].Provider, Is.EqualTo("owner"));
        });
        Assert.That((await rig.Metadata.Journal.ReadAsync()).Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.CoverFromSources));
        rig.Metadata.Network.Requests.Clear();
        await rig.RunMaintenanceAsync();
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task RestorationReplacesAnOldArtistPhotoEvenWhenNoOtherReleaseSharesIt(bool provisional, bool hasBrowseArt)
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Metadata.Services.SetCoverFromSourcesAsync(false);
        var search = DiscographyRig.SearchPage("rick-albums.json");
        using var searchResponse = JsonDocument.Parse(search);
        var result = InnerTubeSearchParser.Parse(searchResponse.RootElement).First(row =>
            row.Kind == RawKind.Album && row.Title == "Hold Me in Your Arms");
        var page = JsonNode.Parse(DiscographyRig.SearchPage("hold-album-page.json"))!;
        var header = page["contents"]!["twoColumnBrowseResultsRenderer"]!["tabs"]![0]!["tabRenderer"]!
            ["content"]!["sectionListRenderer"]!["contents"]![0]!["musicResponsiveHeaderRenderer"]!.AsObject();
        static string ImageUrl(JsonNode renderer) =>
            renderer["musicThumbnailRenderer"]!["thumbnail"]!["thumbnails"]!.AsArray().Last()!["url"]!.GetValue<string>();
        var artistPhoto = ImageUrl(header["straplineThumbnail"]!);
        var albumImage = hasBrowseArt ? ImageUrl(header["thumbnail"]!) : result.ThumbnailUrl!;
        if (!hasBrowseArt)
        {
            header.Remove("thumbnail");
            rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/search"), search);
        }
        var old = rig.Image(new Uri(artistPhoto).AbsolutePath, 900);
        var album = rig.Image(new Uri(albumImage).AbsolutePath, 640);
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), page.ToJsonString());
        var browse = result.Id;
        var (_, track, _) = await rig.Metadata.ImportAsync("Hold Me in Your Arms", "Rick Astley", "Hold Me in Your Arms",
            source: ProvenanceSource.Download);
        var release = rig.Cover(track).Id;
        var path = Path.Combine(rig.Download.Library.Root, "artist.jpg");
        File.WriteAllBytes(path, old);
        await rig.Download.Library.Writer.ExecuteAsync(c =>
        {
            var hash = CoverImageFacts.ContentHash(old);
            var art = LibraryIndexer.EnsureArtwork(c, new(hash, "image/jpeg", 900, 900), "folder", path);
            c.Execute("UPDATE release SET artwork_id=@art, edition_artwork_id=@edition, source_edition=@source WHERE id=@id",
                ("@art", art), ("@edition", provisional ? art : (long?)null), ("@source", "YouTubeMusic:" + browse), ("@id", release));
            if (!provisional)
                c.Execute("""
                    INSERT INTO cover_origin (release_id,artwork_id,provider,ref,sha256,app_managed)
                    VALUES (@id,@art,'download-release',@ref,@sha,1)
                    """, ("@id", release), ("@art", art), ("@ref", "YouTubeMusic:" + browse), ("@sha", hash));
            c.Execute(MigrationRunner.LoadEmbedded().Single(m => m.Name == "recheck_youtube_album_artwork").Sql);
        });

        await rig.RunMaintenanceAsync();
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);

        await rig.Metadata.Services.SetCoverFromSourcesAsync(true);
        await rig.RunMaintenanceAsync();

        Assert.That(rig.Cover(track).Sha256, Is.EqualTo(CoverImageFacts.ContentHash(album)));
        Assert.That(rig.Cover(track).Side, Is.EqualTo(640));
        Assert.That(rig.Download.Library.Count("SELECT count(*) FROM release WHERE download_cover_repair IS NOT NULL OR edition_artwork_id IS NOT NULL"), Is.Zero);
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath), Does.Contain("/youtubei/v1/browse")
            .And.Contain(new Uri(albumImage).AbsolutePath).And.Not.Contain(new Uri(artistPhoto).AbsolutePath));
        Assert.That(rig.Metadata.Network.Requests.Count(r => r.Uri.AbsolutePath == "/youtubei/v1/search"), Is.EqualTo(hasBrowseArt ? 0 : 1));
        rig.Metadata.Network.Requests.Clear();
        await rig.RunMaintenanceAsync();
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    private static NormalizedCopy ReadSearch(string fixture = "download-single-search")
    {
        using var json = JsonDocument.Parse(Fixture(fixture));
        return ResultNormalizer.Normalize(InnerTubeSearchParser.Parse(json.RootElement).Single());
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "cover-sources", name + ".json"));

    private static string VideoImage(string id) => "/vi/" + id + "/maxresdefault.jpg";

    private static async IAsyncEnumerable<EngineEvent> Webm(DownloadUnit unit, string root, [EnumeratorCancellation] CancellationToken token)
    {
        var job = unit.Tracks.Single();
        var folder = YtDlpProtocol.TrackFolder(unit, root, job);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, job.SourceId + ".f251.webm");
        File.Copy(AudioFiles.Fixture(DownloadContainerTests.CuedWebm), path);
        yield return new ItemStarted("251", "webm", null, null, "Opus 160") { SourceId = job.SourceId };
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        yield return new ItemFinished(path, "251") { SourceId = job.SourceId };
    }

    private static async IAsyncEnumerable<EngineEvent> Transfer(DownloadUnit unit, string root, Func<DownloadJob, ItemStarted> start,
        [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var job in unit.Tracks)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            foreach (var item in FakeEngine.Track(unit, root, job, "251"))
                yield return item is ItemStarted ? start(job) : item;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(DownloadHarness download)
        {
            Download = download;
            var lib = download.Library;
            Metadata = MetadataRig.Over(lib);
            Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
            var boundary = new OutboundBoundary(Metadata.Journal, Metadata.Services, () => download.Network.IsUnmetered, lib.Log.For<OutboundBoundary>());
            var yt = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(lib.Writer, lib.Time), _ => Metadata.Network);
            var albums = new YouTubeAlbums(yt, lib.Log.For<YouTubeAlbums>());
            var search = new YouTubeMusicSearch(yt, null!, Metadata.Services, lib.Log.For<YouTubeMusicSearch>());
            var publisher = new AlbumCoverPublisher(lib.Writer, download.Safety.Files, lib.Thumbnails, lib.Events,
                lib.Log.For<AlbumCoverPublisher>(), download.Safety.Directories, lib.Tags);
            Artwork = new DownloadCoverService(Metadata.Covers, albums, publisher, lib.Log.For<DownloadCoverService>(), search);
            var repair = new DownloadCoverRepair(lib.Writer, Metadata.Services, Artwork, publisher, lib.Events, download.Store, Metadata.Covers);
            var searchImages = new YouTubeArtwork(new OutboundHttpClientFactory(boundary), lib.Log.For<YouTubeArtwork>(), _ => Metadata.Network);
            var youtube = new YouTubeCoverSource(lib.Writer, Metadata.Covers, search, albums, searchImages,
                download.Safety.Files, download.Safety.Directories, lib.Log.For<YouTubeCoverSource>());
            Policy = new CoverPolicy(lib.Writer, Metadata.Covers, publisher, Metadata.Services, download.Safety.Files,
                lib.Log.For<CoverPolicy>(), youtube, lib.Storage, repair);
            Maintenance = new CoverRefreshWork(Policy, Metadata.Playing);
            Search = new NetworkTrackDownloads(search, albums, download.Coordinator, lib.Log.For<NetworkTrackDownloads>());
            Use(download.Engine);
        }

        public DownloadHarness Download { get; }
        public MetadataRig Metadata { get; }
        public DownloadCoverService Artwork { get; }
        public CoverPolicy Policy { get; }
        public CoverRefreshWork Maintenance { get; }
        public NetworkTrackDownloads Search { get; }

        public static async Task<Rig> CreateAsync() => new(await DownloadHarness.CreateAsync());

        public void Use(IDownloadEngine engine)
        {
            Download.Runner = new DownloadRunner(Download.Store, engine, Download.Verifier, Download.Publishing,
                Download.Library.Storage, Download.Network, Download.Files, Download.Safety.Directories,
                Download.Library.Log.For<DownloadRunner>(), DownloadHarness.Fast, downloadCovers: Artwork);
        }

        public byte[] Image(string path, int width, int? height = null)
        {
            var bytes = CoverFixtures.Image(width, height);
            CoverPolicyTests.Image(Metadata, path, bytes);
            return bytes;
        }

        public CoverAlbum Cover(long track) => Download.Library.Read(c => CoverAlbum.Read(c,
            c.Scalar<long>("SELECT release_id FROM track WHERE id=@track", ("@track", track))))!;

        public async Task RecordImportedAsync(DownloadItem item, long track)
        {
            var job = await Download.Coordinator.EnqueueAsync(new(DownloadKind.Track, item));
            await Download.Library.Writer.ExecuteAsync(c => c.Execute(
                "UPDATE download_job SET state='imported',reason=NULL,track_id=@track WHERE id=@job",
                ("@track", track), ("@job", job)));
        }

        public async Task RunMaintenanceAsync()
        {
            await Maintenance.PrepareAsync(default);
            foreach (var id in await Maintenance.NextAsync(null, 50, default))
                await Maintenance.ProcessAsync(id, default);
        }

        public async ValueTask DisposeAsync()
        {
            await Metadata.DisposeAsync();
            await Download.DisposeAsync();
        }
    }
}
