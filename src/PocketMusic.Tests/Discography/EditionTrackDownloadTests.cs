using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Discography;

public sealed class EditionTrackDownloadTests
{
    private static DiscographyEdition SourceAlbum(string id = "release-a") =>
        new(id, id, "Two discs", "Artist", "2008", null, true,
            [new(1, 1, 1, "Opening", 120000, VideoId: id + "-1"), new(2, 2, 1, "Finale", 120000, VideoId: id + "-2")],
            DiscCount: 2, CoverUrl: "https://i.ytimg.com/vi/front/default.jpg");

    [Test]
    public async Task SingleSurvivesRestartThenMissingTracksJoinItsEditionWithTheSameCover()
    {
        await using var rig = new DiscographyRig(await Acquisition.DownloadHarness.CreateAsync(), withCoverSources: true);
        var edition = SourceAlbum() with { Id = "MPREb_release_a" };
        rig.Metadata.Network.Route(uri => uri.Host == "i.ytimg.com", _ => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))),
        });
        var cover = await rig.Catalog.EditionCoverAsync(edition, default);
        Assert.That(cover, Is.Not.Null);
        rig.Work.Verifier.Probe = _ => new(true, 120000);
        var single = (await rig.Downloads.StartTrackAsync(edition, 2))!.Value;
        Assert.That(await rig.Downloads.StartTrackAsync(edition, 2), Is.EqualTo(single));
        var stored = await rig.Work.JobAsync(single);
        Assert.That(stored.Discography!.Edition!.Id, Is.EqualTo(edition.Id));
        Assert.That(stored.Discography.Track!.Disc, Is.EqualTo(2));
        await rig.Work.Store.ApplyAsync(single, DownloadTrigger.Start);
        rig.Work.BuildRunner(trackSearch: rig.Search, downloadCovers: rig.DownloadCovers);
        await rig.Work.RunAsync();
        var first = await rig.Work.JobAsync(single);
        Assert.That(first.State, Is.EqualTo(DownloadState.Imported), first.ErrorDetail);
        var missing = await rig.Downloads.PrepareAsync(edition, true, default);
        Assert.That(missing.Missing, Is.EqualTo(new[] { 1 }));
        await rig.Downloads.StartAsync(new(edition.Artist), null, [missing], false, true);
        await rig.Work.RunAsync();

        Assert.That(rig.Work.Engine.Units.SelectMany(u => u.Tracks).Select(j => j.SourceId),
            Is.EqualTo(new[] { "release-a-2", "release-a-1" }));
        var coverHash = CoverImageFacts.ContentHash(File.ReadAllBytes(cover!));
        Assert.That(rig.Work.Library.Read(c => c.Query("""
            SELECT t.disc_no,t.track_no,al.date,a.name,art.sha256,p.source_id
            FROM track t JOIN release al ON al.id=t.release_id JOIN artist a ON a.id=al.album_artist_id
            JOIN artwork art ON art.id=al.artwork_id JOIN track_file tf ON tf.track_id=t.id JOIN provenance p ON p.file_id=tf.file_id
            ORDER BY t.disc_no
            """, r => (r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)))),
            Is.EqualTo(new[] { (1, 1, "2008", "Artist", coverHash, "YouTubeMusic:release-a-1"),
                (2, 1, "2008", "Artist", coverHash, "YouTubeMusic:release-a-2") }));
        Assert.That(rig.Work.Library.Count("SELECT count(*) FROM release"), Is.EqualTo(1));
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task CompletingTakesTheAlbumsOwnSoulseekFolder_ForTheBatchAndForOneTrack()
    {
        await using var rig = new DiscographyRig(await Acquisition.DownloadHarness.CreateAsync());
        var edition = SourceAlbum();
        AlbumCandidate Folder(string peer, int kbps) => new(
            new AlbumCopy(peer + "-folder", edition.Title, edition.Artist,
                [new(1, peer + "-1", "Opening", 120000, 4_000_000), new(2, peer + "-2", "Finale", 120000, 4_000_000)], 1,
                new AudioFormat("mp3", kbps), SourceIds.Soulseek, IsPlaylist: false) { Files = true },
            new Dictionary<int, AlbumCopyTrack>
            {
                [1] = new(1, peer + "-1", "Opening", 120000, 4_000_000),
                [2] = new(2, peer + "-2", "Finale", 120000, 4_000_000),
            }, 2);
        var other = Folder("other-peer", 128);
        var own = Folder("own-peer", 320);
        var sameProfile = Folder("third-peer", 320);
        var album = new PocketMusic.Core.Library.Health.AlbumCompletionTarget(1, edition.Title, edition.Artist, 1, null, null, null, SourceIds.Soulseek, "mp3")
        {
            Copy = SourceIds.Soulseek + ":own-peer-folder",
            BitrateKbps = 320,
        };

        // The sources gave the other peer's MP3 128 first: the album's own folder goes first, then MP3 320 of another peer.
        var batch = PocketMusic.Core.Library.Health.AlbumCompletion.Prefer([other, sameProfile, own], album);
        var lost = album with { Copy = null };
        Assert.Multiple(() =>
        {
            Assert.That(batch.Select(c => c.Copy.Id), Is.EqualTo(new[] { "own-peer-folder", "third-peer-folder", "other-peer-folder" }));
            Assert.That(PocketMusic.Core.Library.Health.AlbumCompletion.Prefer([other, sameProfile], lost).Select(c => c.Copy.Id),
                Is.EqualTo(new[] { "third-peer-folder", "other-peer-folder" }), "without its folder, MP3 320 before MP3 128");
            Assert.That(PocketMusic.Core.Library.Health.AlbumCompletion.TrackCopy([other], lost, 2), Is.Null,
                "a copy of another kind is not taken for one track");
        });

        // «Скачать трек» of a missing track takes it from the album's own folder too.
        var from = PocketMusic.Core.Library.Health.AlbumCompletion.TrackCopy([other, sameProfile, own], album, 2);
        var id = (await rig.Downloads.StartTrackAsync(edition, 2, from: from))!.Value;
        var job = await rig.Work.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That((job.Source, job.SourceId), Is.EqualTo((SourceIds.Soulseek, "own-peer-2")));
            Assert.That(job.Discography!.Position, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task SingleTrackRetainsTheEditionCoverUntilTheCollectionCoverIsPublished()
    {
        await using var rig = new DiscographyRig(await Acquisition.DownloadHarness.CreateAsync(), withCoverSources: true);
        var album = SourceAlbum();
        var duration = rig.Metadata.DurationOf(AudioFiles.Fixture("plain.mp3"));
        var edition = album with
        {
            Id = "MPREb_fixture", CoverUrl = "https://lh3.googleusercontent.com/album-art=w544-h544",
            Tracks = album.Tracks.Select(track => track with { DurationMs = duration }).ToList(),
        };
        rig.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        await rig.Metadata.Services.SetCoverFromSourcesAsync(true);
        CoverPolicyTests.Image(rig.Metadata, "/album-art=w544-h544", CoverFixtures.Image(544));
        Assert.That(await rig.Catalog.EditionCoverAsync(edition, default), Is.Not.Null);

        rig.Work.Verifier.Probe = _ => new(true, duration);
        var job = (await rig.Downloads.StartTrackAsync(edition, 2))!.Value;
        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(job)).State, Is.EqualTo(DownloadState.Imported));
        var release = rig.Work.Library.Read(c => c.Scalar<long>("""
            SELECT r.id FROM release r JOIN cover_origin o ON o.artwork_id=r.artwork_id AND o.release_id=r.id
            WHERE o.provider='download-release' AND o.small=1
            """));
        Assert.That(release, Is.Positive);
        Assert.That(rig.Work.Library.Read(c => c.Scalar<string>("SELECT album_id FROM download_cover WHERE job_id=@id AND bytes IS NOT NULL", ("@id", job))),
            Is.EqualTo(edition.Id));

        rig.Metadata.Network.Requests.Clear();
        CoverPolicyTests.Image(rig.Metadata, "/album-art=w1200-h1200", CoverFixtures.Image(1200));
        await rig.CoverPolicy.RefreshAsync([release]);
        Assert.That(rig.Work.Library.Read(c => c.Scalar<int?>("""
            SELECT o.width FROM release r JOIN cover_origin o ON o.release_id=r.id AND o.artwork_id=r.artwork_id
            WHERE r.id=@id AND o.small=0
            """, ("@id", release))), Is.EqualTo(1200));
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { "/album-art=w1200-h1200" }));
    }

    [Test]
    public async Task AlbumPagePublishesA1200PixelImageWhenTheSourceHasOne()
    {
        await using var rig = new DiscographyRig(await Acquisition.DownloadHarness.CreateAsync(), withCoverSources: true);
        rig.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        var edition = SourceAlbum() with { Id = "MPREb_large", CoverUrl = "https://lh3.googleusercontent.com/large=w544-h544" };
        CoverPolicyTests.Image(rig.Metadata, "/large=w544-h544", CoverFixtures.Image(544));
        CoverPolicyTests.Image(rig.Metadata, "/large=w1200-h1200", CoverFixtures.Image(1200));
        Assert.That(await rig.Catalog.EditionCoverAsync(edition, default), Is.Not.Null);
        rig.Work.Verifier.Probe = _ => new(true, 120000);

        var job = (await rig.Downloads.StartTrackAsync(edition, 2))!.Value;
        await rig.Work.RunAsync();

        Assert.That((await rig.Work.JobAsync(job)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.Work.Library.Read(c => c.Scalar<int>("SELECT width FROM cover_origin")), Is.EqualTo(1200));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RecordedAlbumPagePublishesItsOwnCoverEvenWithAnArtistPhotoInTheOldCache(bool hasBrowseArt)
    {
        await using var rig = new DiscographyRig(await Acquisition.DownloadHarness.CreateAsync(), withCoverSources: true);
        rig.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        using var search = JsonDocument.Parse(DiscographyRig.SearchPage("rick-albums.json"));
        var result = InnerTubeSearchParser.Parse(search.RootElement).First(row =>
            row.Kind == RawKind.Album && row.Title == "Hold Me in Your Arms");
        var page = JsonNode.Parse(DiscographyRig.SearchPage("hold-album-page.json"))!;
        var header = page["contents"]!["twoColumnBrowseResultsRenderer"]!["tabs"]![0]!["tabRenderer"]!
            ["content"]!["sectionListRenderer"]!["contents"]![0]!["musicResponsiveHeaderRenderer"]!.AsObject();
        var artistPhoto = header["straplineThumbnail"]!["musicThumbnailRenderer"]!["thumbnail"]!["thumbnails"]!.AsArray().Last()!["url"]!.GetValue<string>();
        var art = hasBrowseArt
            ? header["thumbnail"]!["musicThumbnailRenderer"]!["thumbnail"]!["thumbnails"]!.AsArray().Last()!["url"]!.GetValue<string>()
            : result.ThumbnailUrl!;
        if (!hasBrowseArt)
            header.Remove("thumbnail");

        var artistBytes = CoverFixtures.Image(900);
        CoverPolicyTests.Image(rig.Metadata, new Uri(artistPhoto).AbsolutePath, artistBytes);
        var size = YouTubeCoverSource.RequestedSize(art) ?? 0;
        var staleKey = CoverArtClient.CacheFileKey("youtube-album-art", result.Id, size);
        Directory.CreateDirectory(rig.Metadata.CoversFolder);
        File.WriteAllBytes(Path.Combine(rig.Metadata.CoversFolder, staleKey + ".jpg"), artistBytes);
        await rig.Metadata.Cache.PutAsync("youtube-album-art", FormattableString.Invariant($"{result.Id}:{size}"),
            CoverImageFacts.ContentHash(artistBytes), null, default);

        var artBytes = CoverFixtures.Image(544);
        CoverPolicyTests.Image(rig.Metadata, new Uri(art).AbsolutePath, artBytes);
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), page.ToJsonString());
        var edition = (await rig.Catalog.EditionsAsync(new(result.Artists[0]),
            new(result.Id, result.Title, ReleaseTypes.None, CoverUrl: result.ThumbnailUrl), null, true, default)).Single();
        Assert.That(edition.CoverUrl, Is.EqualTo(hasBrowseArt ? art : null));
        var cover = await rig.Catalog.EditionCoverAsync(edition, default);
        Assert.That(cover, Is.Not.Null);
        Assert.That(File.ReadAllBytes(cover!), Is.EqualTo(artBytes));
        var track = edition.Tracks[0];
        rig.Work.Verifier.Probe = _ => new(true, track.DurationMs);
        var job = (await rig.Downloads.StartTrackAsync(edition, track.Position, cover: cover))!.Value;
        await rig.Work.RunAsync();

        Assert.That((await rig.Work.JobAsync(job)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.Work.Library.Read(c => c.Scalar<string>("SELECT sha256 FROM cover_origin WHERE provider='download-release'")),
            Is.EqualTo(CoverImageFacts.ContentHash(artBytes)));
        Assert.That(rig.Metadata.Network.Requests.Select(r => r.Uri.AbsolutePath),
            Does.Contain("/youtubei/v1/browse").And.Contain(new Uri(art).AbsolutePath).And.Not.Contain(new Uri(artistPhoto).AbsolutePath));
    }

    [Test]
    public async Task BrowsePageAndReleasePlaylistShareTheSamePosition()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), DiscographyRig.SearchPage("ok-computer-album-page.json"));
        var browse = (await rig.Catalog.EditionsAsync(new("Radiohead"), new("MPREb_okcomputer", "OK Computer", ReleaseTypes.None), null, true, default)).Single();
        var playlist = browse.PlaylistId!;
        Assert.That(playlist, Does.StartWith("OLAK5uy"));
        var channel = (await rig.Catalog.EditionsAsync(new("Radiohead"), new(playlist, browse.Title, ReleaseTypes.None), null, true, default)).Single();
        var single = (await rig.Downloads.StartTrackAsync(browse, 1))!.Value;
        Assert.That(await rig.Downloads.StartTrackAsync(channel, 1), Is.EqualTo(single));
        Assert.That((await rig.Work.Store.GetEditionOverviewAsync(channel, default)).Single().Id, Is.EqualTo(single));
        rig.Work.Verifier.Probe = _ => new(true, browse.Tracks[0].DurationMs);
        await rig.Work.RunAsync();
        Assert.That((await rig.Downloads.PresenceAsync(channel)).Tracks.Keys, Is.EqualTo(new[] { 1 }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LegacySearchAlbumIsRecognizedAndExtendedFromTheReleasePlaylist(bool clearDownloadHistory)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        // This playlist has no usable link back to its browse page.
        var page = DiscographyRig.SearchPage("ok-computer-album-page.json").Replace("MPREb_", "other_");
        rig.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), page);
        var artist = new DiscographyArtist("Radiohead");
        var browse = (await rig.Catalog.EditionsAsync(artist, new("MPREb_legacy", "OK Computer", ReleaseTypes.None), null, true, default)).Single();
        var playlist = browse.PlaylistId!;
        var legacy = browse with { PlaylistId = null };
        var prepared = await rig.Downloads.PrepareAsync(legacy, true, default);
        var album = (await rig.Downloads.StartAsync(artist, null, [prepared], false, true))!.Value;
        foreach (var child in (await rig.Work.ChildrenAsync(album)).Where(j => j.Discography!.Position != 1))
            await rig.Work.Coordinator.CancelAsync(child.Id);
        rig.Work.Verifier.Probe = _ => new(true, legacy.Tracks[0].DurationMs);
        await rig.Work.RunAsync();
        var original = (await rig.Downloads.PresenceAsync(legacy)).Tracks[1];
        Assert.That(rig.Work.Library.Read(c => c.Scalar<string>("SELECT source_edition FROM release")), Is.EqualTo("YouTubeMusic:MPREb_legacy"));

        var otherTracks = browse.Tracks.ToArray();
        otherTracks[1] = otherTracks[1] with { VideoId = "different-recording" };
        var otherEdition = browse with { Id = "OLAK5uy_other", PlaylistId = "OLAK5uy_other", Tracks = otherTracks };
        Assert.That(await rig.Store.LegacyBrowseIdAsync(otherEdition, default), Is.Null,
            "The same title and opening recording do not override the stored edition track list.");
        if (clearDownloadHistory)
            await rig.Work.Coordinator.RemoveAsync([album]);
        var reopened = (await rig.Catalog.EditionsAsync(artist, new(playlist, browse.Title, ReleaseTypes.None), null, true, default)).Single();
        Assert.That((await rig.Downloads.PresenceAsync(reopened)).Tracks[1].Id, Is.EqualTo(original.Id));
        var jobs = await rig.Work.Store.GetEditionOverviewAsync(reopened, default);
        Assert.That(jobs.Any(j => j.Id == album), Is.EqualTo(!clearDownloadHistory));
        rig.Work.Verifier.Probe = _ => new(true, reopened.Tracks[1].DurationMs);
        await rig.Downloads.StartTrackAsync(reopened, 2);
        await rig.Work.RunAsync();
        Assert.That((await rig.Downloads.PresenceAsync(reopened)).Tracks.Keys, Is.EquivalentTo(new[] { 1, 2 }));
        Assert.That(rig.Work.Library.Count("SELECT count(*) FROM release"), Is.EqualTo(1));
        Assert.That(rig.Work.Library.Read(c => c.Scalar<string>("SELECT source_edition FROM release")), Is.EqualTo("YouTubeMusic:" + playlist));
    }

    [Test]
    public async Task DisabledSourceBeforeRecordingLookupWaitsWithoutSendingARequest()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var id = (await rig.Downloads.StartTrackAsync(EditionAndCandidateTests.Edition(1), 1))!.Value;
        rig.Metadata.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        await rig.Work.RunAsync();
        var job = await rig.Work.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.SourceDisabled)));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
        Assert.That(rig.Work.Engine.Units, Is.Empty);
    }

    [Test]
    public async Task RecordingLookupServiceFailureOffersRetry()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/youtubei/v1/search"), HttpStatusCode.ServiceUnavailable);
        var id = (await rig.Downloads.StartTrackAsync(EditionAndCandidateTests.Edition(1), 1))!.Value;
        await rig.Work.RunAsync();
        var job = await rig.Work.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Failed, DownloadReason.Blocked)));
        Assert.That(DownloadActions.For(job), Does.Contain(DownloadAction.Retry));
        Assert.That(rig.Metadata.Network.Requests, Is.Not.Empty);
        Assert.That(rig.Work.Engine.Units, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ConcurrentAlbumAndSingleShareOneTransferAndKeepIndependentCancellation(bool cancelAlbum)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = SourceAlbum();
        rig.Work.Verifier.Probe = _ => new(true, 120000);
        var prepared = await rig.Downloads.PrepareAsync(edition, true, default);
        var single = (await rig.Downloads.StartTrackAsync(edition, 2))!.Value;
        var gate = rig.Work.Engine.PinGate = new();
        var run = rig.Work.Runner.RunAsync();
        try
        {
            await Acquisition.DownloadHarness.WaitUntilAsync(() => rig.Work.Engine.Pins > 0, "the single track to start");
            var album = (await rig.Downloads.StartAsync(new(edition.Artist), null, [prepared], false, true))!.Value;
            if (cancelAlbum) await rig.Work.Coordinator.CancelAsync(album);
        }
        finally { gate.TrySetResult(); }
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That((await rig.Work.JobAsync(single)).State, Is.EqualTo(DownloadState.Imported));
        var transferred = rig.Work.Engine.Units.SelectMany(u => u.Tracks).ToList();
        Assert.That(transferred.Count(j => j.SourceId == edition.Tracks[1].VideoId), Is.EqualTo(1));
        Assert.That(rig.Work.Library.Count("SELECT count(*) FROM file"), Is.EqualTo(cancelAlbum ? 1 : 2));
        Assert.That(rig.Work.Library.Count("SELECT count(*) FROM track WHERE disc_no=2 AND track_no=1"), Is.EqualTo(1));
    }

    [Test]
    public async Task SameNamedEditionsKeepTheirOwnPositionsAndCoversWhenTheyShareAudioBytes()
    {
        await using var rig = new DiscographyRig(await Acquisition.DownloadHarness.CreateAsync(), withCoverSources: true);
        rig.Work.Verifier.Probe = _ => new(true, 120000);
        var hashes = new List<string>();
        foreach (var (name, side) in new[] { ("release-a", 640), ("release-b", 720) })
        {
            var path = "/" + name + "=w1200-h1200";
            var edition = SourceAlbum(name) with { Id = "MPREb_" + name, CoverUrl = "https://lh3.googleusercontent.com" + path };
            var bytes = CoverFixtures.Image(side);
            CoverPolicyTests.Image(rig.Metadata, path, bytes);
            hashes.Add(CoverImageFacts.ContentHash(bytes));

            var id = (await rig.Downloads.StartTrackAsync(edition, 2))!.Value;
            await rig.Work.RunAsync();
            Assert.That((await rig.Work.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        }

        Assert.That(rig.Work.Library.Count("SELECT count(*) FROM file"), Is.EqualTo(1));
        Assert.That(rig.Work.Library.Count("SELECT count(DISTINCT release_id) FROM track"), Is.EqualTo(2));
        Assert.That(rig.Work.Library.Read(c => c.Query("SELECT sha256 FROM cover_origin ORDER BY release_id", r => r.GetString(0))), Is.EqualTo(hashes));
    }

    [TestCase(false, false, DownloadReason.NoNetwork)]
    [TestCase(true, false, DownloadReason.WifiRequired)]
    public async Task RecordingLookupWaitsForAllowedNetworkThenMatchesOnlyTheSelectedTrack(bool connected, bool wifi, DownloadReason reason)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = EditionAndCandidateTests.Edition();
        edition = edition with { Tracks = [.. edition.Tracks.Take(11), edition.Tracks[11] with { Title = "Creep", DurationMs = 239000 }] };
        await rig.Work.Coordinator.SetWifiOnlyAsync(true);
        rig.Work.Network.IsConnected = connected;
        rig.Work.Network.IsUnmetered = wifi;
        rig.RecordingSearch();
        rig.Work.Verifier.Probe = _ => new(true, 239000);
        var id = (await rig.Downloads.StartTrackAsync(edition, 12))!.Value;
        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(id)).Reason, Is.EqualTo(reason));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
        rig.Work.Network.IsConnected = rig.Work.Network.IsUnmetered = true;
        await rig.Work.RunAsync();
        var job = await rig.Work.JobAsync(id);
        Assert.That(job.SourceId, Is.EqualTo("9RfVp-GhKfs"));
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported), job.ErrorDetail);
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(2));
        Assert.That((await rig.Metadata.Journal.ReadAsync()).All(e => e.Operation == OutboundOperation.CopyLookup), Is.True);
    }

    [TestCase("Creep", 195000)]
    [TestCase("Missing track", 90000)]
    [TestCase("Karma Police", 261000)]
    public async Task WrongLengthAbsentOrLiveCopiesNeverStartATransfer(string title, long duration)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = EditionAndCandidateTests.Edition(1);
        edition = edition with { Tracks = [edition.Tracks[0] with { Title = title, DurationMs = duration }] };
        rig.RecordingSearch("live-videos.json");
        var id = (await rig.Downloads.StartTrackAsync(edition, 1))!.Value;
        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.NoMatchingCopy));
        Assert.That(rig.Work.Engine.Units, Is.Empty);
    }

    [Test]
    public async Task TwoPlausibleCopiesWaitForTheOwnersChoice()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = EditionAndCandidateTests.Edition(1);
        edition = edition with { Tracks = [edition.Tracks[0] with { Title = "Creep", DurationMs = 239000 }] };
        rig.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var songs = DiscographyRig.SearchPage("radiohead-songs.json");
            var first = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("EgWKAQIIAWoM", StringComparison.Ordinal);
            return FakeWeb.JsonAnswer(first ? songs.Replace("3:59", "3:57") :
                songs.Replace("3:59", "4:01").Replace("9RfVp-GhKfs", "second-copy"));
        });
        var id = (await rig.Downloads.StartTrackAsync(edition, 1))!.Value;
        await rig.Work.RunAsync();
        var job = await rig.Work.JobAsync(id);
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
        var choices = DownloadCandidates.Read(job.CandidatesJson);
        Assert.That(choices, Has.Count.EqualTo(2));
        await rig.Work.Coordinator.ChooseAsync(id, choices[1]);
        rig.Work.Verifier.Probe = _ => new(true, 239000);
        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task LossOfWifiKeepsThePartialTrackAndResumesInItsEdition()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = SourceAlbum();
        await rig.Work.Coordinator.SetWifiOnlyAsync(true);
        var id = (await rig.Downloads.StartTrackAsync(edition, 2))!.Value;
        rig.Work.Verifier.Probe = _ => new(true, 120000);
        var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Work.Engine.Scripts.Enqueue(Acquisition.DownloadHarness.Endless("251", () => partial.TrySetResult()));
        var run = rig.Work.Runner.RunAsync();
        try
        {
            await partial.Task.WaitAsync(TimeSpan.FromSeconds(20));
            rig.Work.Network.IsUnmetered = false;
            await rig.Work.Coordinator.RecheckAsync();
            await rig.Work.WaitForStateAsync(id, DownloadState.WaitingForNetwork);
            Assert.That((await rig.Work.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.WifiRequired));
            Assert.That(File.Exists(rig.Work.PartOf(id, edition.Tracks[1].VideoId!)), Is.True);
        }
        finally
        {
            rig.Work.Network.IsUnmetered = true;
            await rig.Work.Coordinator.RecheckAsync();
        }
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That((await rig.Work.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await rig.Downloads.PresenceAsync(edition)).Tracks.Keys, Is.EqualTo(new[] { 2 }));
    }

    [Test]
    public async Task SelectedRecordingUsesAnAlreadyMatchedAlbumPositionWithoutSearching()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = EditionAndCandidateTests.Edition(2);
        var album = DiscographyDownloadsTests.Prepare(edition, EditionAndCandidateTests.Copy(edition, "recording"));
        var root = (await rig.Downloads.StartAsync(new(edition.Artist), null, [album], false, true))!.Value;
        await rig.Work.Coordinator.CancelAsync(root);
        var id = (await rig.Downloads.StartTrackAsync(edition, 2))!.Value;
        var job = await rig.Work.JobAsync(id);
        Assert.That(job.SourceId, Is.EqualTo("recording_2"));
        Assert.That(job.Discography!.Position, Is.EqualTo(2));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    private static DiscographyEdition Creep()
    {
        var edition = EditionAndCandidateTests.Edition(1);
        return edition with { Tracks = [edition.Tracks[0] with { Title = "Creep", DurationMs = 239000 }] };
    }

    [Test]
    public async Task PageLookupFindsTheCopyOfAnUnlistedPositionAndItsDownloadDoesNotLookAgain()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.RecordingSearch();
        var edition = Creep();
        var cover = AudioFiles.Fixture("cover-blue.png");

        var found = await rig.Downloads.FindTrackCopyAsync(edition, 1, default);
        Assert.That(found.Outcome, Is.EqualTo(Core.Search.Matching.TargetOutcome.Accept));
        var requests = rig.Metadata.Network.Requests.Count;
        var id = (await rig.Downloads.StartTrackAsync(edition, 1, found, cover))!.Value;
        var job = await rig.Work.JobAsync(id);

        Assert.Multiple(() =>
        {
            Assert.That(job.SourceId, Is.EqualTo(found.Options[0].Copy.Raw.Id));
            Assert.That(job.Discography!.Edition!.CachedCover, Is.EqualTo(cover));
            Assert.That(job.Discography.Position, Is.EqualTo(1));
            Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(requests));
        });
    }

    [Test]
    public async Task PageLookupWithTwoCopiesHandsTheChoiceToTheDownloadWithoutAnotherLookup()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var songs = DiscographyRig.SearchPage("radiohead-songs.json");
            var first = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("EgWKAQIIAWoM", StringComparison.Ordinal);
            return FakeWeb.JsonAnswer(first ? songs.Replace("3:59", "3:57") :
                songs.Replace("3:59", "4:01").Replace("9RfVp-GhKfs", "second-copy"));
        });
        var edition = Creep();
        var found = await rig.Downloads.FindTrackCopyAsync(edition, 1, default);
        Assert.That(found.Outcome, Is.EqualTo(Core.Search.Matching.TargetOutcome.Choose));
        var requests = rig.Metadata.Network.Requests.Count;

        var id = (await rig.Downloads.StartTrackAsync(edition, 1, found))!.Value;
        await rig.Work.RunAsync();
        var job = await rig.Work.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
            Assert.That(DownloadCandidates.Read(job.CandidatesJson), Has.Count.EqualTo(2));
            Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(requests));
        });
    }

    [Test]
    public async Task PageLookupThatCannotReachTheSourceFindsNothing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/youtubei/v1/search"), HttpStatusCode.ServiceUnavailable);

        var found = await rig.Downloads.FindTrackCopyAsync(Creep(), 1, default);
        Assert.That(found.Outcome, Is.EqualTo(Core.Search.Matching.TargetOutcome.None));
    }
}
