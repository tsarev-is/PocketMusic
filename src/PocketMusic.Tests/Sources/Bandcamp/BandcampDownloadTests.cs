using System.Net;
using System.Net.Http.Headers;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Player;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.Sources.Bandcamp.BandcampFixture;

namespace PocketMusic.Tests.Sources.Bandcamp;

public sealed class BandcampDownloadTests
{
    [Test]
    public async Task SingleAlbumRowUsesBandcampStreamAndClosedTracksCannotBeQueued()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Release("103"), Read("release-purchase-only"));
        var client = fixture.Client();
        var bandcamp = new BandcampDiscography(client);
        await using var rig = new DiscographyRig(work, bandcamp);
        UseBandcamp(work, client);
        var edition = (await bandcamp.EditionAsync(new("Bandcamp:a:103", "Lunar Recordings", ReleaseTypes.None)
        {
            Source = "Bandcamp", SourceId = "103", SourcePageId = "12", SourceType = "a",
        }, default))!;
        var playable = edition.Tracks.Single(t => t.StreamAvailable == true);
        var closed = edition.Tracks.First(t => t.StreamAvailable == false);
        Assert.That(await rig.Downloads.StartTrackAsync(edition, closed.Position), Is.Null);
        var unaddressed = edition with { Tracks = [playable with { SourceUrl = null }] };
        Assert.That(await rig.Downloads.StartTrackAsync(unaddressed, playable.Position), Is.Null);
        var bytes = Mp3(work, "Stream");
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        work.Verifier.Probe = _ => new(true, playable.DurationMs);
        var id = (await rig.Downloads.StartTrackAsync(edition, playable.Position))!.Value;
        await work.RunAsync();
        var job = await work.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported), job.ErrorDetail);
        Assert.That(job.Quality, Is.EqualTo("MP3 128"));
        Assert.That(job.ProvenanceId, Is.EqualTo("Bandcamp:" + playable.VideoId));
        Assert.That(job.Link!.ReleaseId, Is.EqualTo("103"));
        Assert.That((await rig.Downloads.PresenceAsync(edition)).Tracks.Keys, Is.EqualTo(new[] { playable.Position }));
    }

    [Test]
    public async Task PurchaseOnlyTracksStayOutOfTheAlbumAndProvenanceDeduplicatesByTrackId()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-empty"))
            .Json(Release("103"), Read("release-purchase-only"));
        var client = fixture.Client();
        var catalog = new BandcampDiscography(client);
        var edition = (await catalog.EditionAsync(new("Bandcamp:a:103", "Lunar Recordings", ReleaseTypes.None)
        {
            Source = "Bandcamp", SourceId = "103", SourcePageId = "12", SourceType = "a",
        }, CancellationToken.None))!;
        var playable = edition.Tracks.Single(t => t.StreamAvailable == true);
        var bytes = Mp3(work, "without Bandcamp tags");
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        UseBandcamp(work, client);
        work.Verifier.Probe = _ => new(true, playable.DurationMs);
        await Collect(client.SearchAsync("private query", SearchIntent(), CancellationToken.None));

        var candidates = BandcampDiscography.Candidates(edition);
        var album = await work.Coordinator.EnqueueAsync(DiscographyDownloads.Request(new(edition, new(new Dictionary<int, OwnedTrack>(), 9), candidates), false));
        await work.RunAsync();

        var child = (await work.ChildrenAsync(album)).Single();
        Assert.That(child.State, Is.EqualTo(DownloadState.Imported), child.ErrorDetail);
        var details = (await new ShellQueries(work.Library.Database).GetTrackDetailsAsync(child.TrackId!.Value))!;
        var origin = TrackInfo.Build(details, null, LoudnessMode.Off);
        var tags = work.Library.Tags.Read(details.Path, work.Library.Tags.Sniff(details.Path));
        var releaseId = await work.Library.Database.ReadAsync(c =>
            c.Scalar<string>("SELECT json_extract(verification_json,'$.releaseId') FROM provenance WHERE source_id=@id", ("@id", child.ProvenanceId)));

        Assert.Multiple(() =>
        {
            Assert.That(child.Source, Is.EqualTo("Bandcamp"));
            Assert.That(child.Quality, Is.EqualTo("MP3 128"));
            Assert.That(candidates.Single().Total, Is.EqualTo(9));
            Assert.That(candidates.Single().Matches, Has.Count.EqualTo(1));
            Assert.That(details.OriginId, Is.EqualTo("Bandcamp:" + playable.VideoId));
            Assert.That(details.SourcePage, Is.EqualTo("https://artist-12.bandcamp.com"));
            Assert.That(releaseId, Is.EqualTo("103"));
            Assert.That(origin.Origin, Does.Contain("Bandcamp · artist-12.bandcamp.com").And.Contain("поток · MP3 128"));
            Assert.That(origin.SourceUri?.AbsoluteUri, Is.EqualTo(playable.SourceUrl));
            Assert.That(tags.Album, Is.EqualTo(edition.Title));
            Assert.That(tags.Title, Is.EqualTo(playable.Title));
        });

        var before = fixture.Web.Requests.Count;
        var again = await work.Coordinator.EnqueueAsync(NetworkDownloads.Track(Copy(playable.VideoId!, "12", "103", playable.SourceUrl!)));
        await work.RunAsync();
        var reused = await work.JobAsync(again);
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        var entries = await fixture.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(reused.TrackId, Is.EqualTo(child.TrackId));
            Assert.That(fixture.Web.Requests, Has.Count.EqualTo(before));
            Assert.That(work.Library.Count("SELECT COUNT(*) FROM file"), Is.EqualTo(1));
            Assert.That(entries.Where(i => i.Provider == OutboundProvider.Bandcamp).Select(i => i.Operation),
                Is.EquivalentTo(new[] { OutboundOperation.Download, OutboundOperation.ArtistCatalog, OutboundOperation.SourceSearch }));
            Assert.That(entries.All(i => i.Ok), Is.True);
        });

        Assert.That(await work.WebmCheck().NextAsync(null, 50, default), Is.Empty,
            "Bandcamp's normal MP3 downloads do not need a WebM check");
    }

    [Test]
    public async Task BandcampWebmRepairKeepsItsCatalogReferenceAndWifiPreference()
    {
        await using var work = await DownloadHarness.CreateAsync();
        const string url = "https://artist-11.bandcamp.com/track/track-10101";
        var originalJob = await work.Coordinator.EnqueueAsync(NetworkDownloads.Track(Copy("10101", "11", "101", url)));
        var source = AudioFiles.Fixture(DownloadContainerTests.CuedWebm);
        var damaged = Path.Combine(work.Safety.Directories.StagingDirectory, "older.webm");
        Directory.CreateDirectory(work.Safety.Directories.StagingDirectory);
        File.WriteAllBytes(damaged, [.. File.ReadAllBytes(source), 0]);
        var published = await work.Safety.Publisher.PublishAsync(new PublishRequest(PublishKind.Download,
            damaged, Staging: true, ProvenanceSourceId: "Bandcamp:10101", ProvenanceUrl: url));
        Assert.That(published.Outcome, Is.EqualTo(PublishOutcome.Published));
        await work.Store.ApplyAsync(originalJob, DownloadTrigger.Start);
        await work.Store.ApplyAsync(originalJob, DownloadTrigger.Downloaded);
        await work.Store.ApplyAsync(originalJob, DownloadTrigger.Verified);
        await work.Store.ApplyAsync(originalJob, DownloadTrigger.Published,
            update: j => j with { TrackId = published.TrackId, PublishJobId = published.JobId });

        await work.Coordinator.SetWifiOnlyAsync(true);
        work.Network.IsUnmetered = false;
        var check = work.WebmCheck();
        var file = (await check.NextAsync(null, 50, default)).Single();
        await check.ProcessAsync(file, default);
        var repair = (await work.Store.GetAllAsync()).Single(j => j.RepairFileId == file);
        Assert.Multiple(() =>
        {
            Assert.That(repair.SourceId, Is.EqualTo("10101"));
            Assert.That(repair.Link?.BandId, Is.EqualTo("11"));
            Assert.That(repair.Link?.ReleaseId, Is.EqualTo("101"));
            Assert.That(repair.State, Is.EqualTo(DownloadState.WaitingForNetwork));
            Assert.That(repair.Reason, Is.EqualTo(DownloadReason.WifiRequired));
        });

        var fixture = new BandcampFixture(work);
        var catalog = Read("release-paid").Replace("35.9999", "2.008", StringComparison.Ordinal);
        fixture.Web.Json(Release("101"), catalog)
            .Route(FakeWeb.Path("/stream_redirect"), _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(source)) });
        UseBandcamp(work, fixture.Client());
        work.Verifier.Probe = _ => new(true, 2008);
        work.Network.IsUnmetered = true;
        await work.Coordinator.RecheckAsync();
        await work.RunAsync();

        var repaired = await work.JobAsync(repair.Id);
        Assert.That(repaired.State, Is.EqualTo(DownloadState.Imported),
            $"{repaired.Reason}: {repaired.ErrorDetail} (expected {repaired.ExpectedDurationMs} ms)");
        Assert.That(repaired.TrackId, Is.EqualTo(published.TrackId));
        // The repair is a logical replacement: the track's primary file is the new copy under its own name.
        var primary = work.Library.Read(c => c.Scalar<string>(
            "SELECT path FROM v_track_playable_file WHERE track_id=@track", ("@track", published.TrackId)))!;
        Assert.That(work.Files.Sha256(primary), Is.EqualTo(work.Files.Sha256(source)));
        Assert.That((await fixture.Journal.ReadAsync()).Select(e => e.Operation),
            Does.Contain(OutboundOperation.Download));
    }

    [Test]
    public async Task AllAvailableTracksPublishToOneAlbum()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Release("101"), Read("release-paid"));
        var client = fixture.Client();
        UseBandcamp(work, client);
        var catalog = new BandcampDiscography(client);
        var edition = (await catalog.EditionAsync(new("Bandcamp:a:101", "Signal Atlas", ReleaseTypes.None)
        {
            Source = "Bandcamp", SourceId = "101", SourcePageId = "11", SourceType = "a",
        }, CancellationToken.None))!;
        var firstAudio = Mp3(work, "Stream one");
        var secondAudio = Mp3(work, "Stream two");
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), request => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(request.RequestUri!.Query.Contains("track_id=10101", StringComparison.Ordinal) ? firstAudio : secondAudio),
        });
        var durations = edition.Tracks.ToDictionary(t => t.VideoId!, t => t.DurationMs);
        work.Verifier.Probe = path => new(true, durations[Path.GetFileName(path).Split('.')[0]]);
        var album = await work.Coordinator.EnqueueAsync(DiscographyDownloads.Request(
            new(edition, new(new Dictionary<int, OwnedTrack>(), 2), BandcampDiscography.Candidates(edition)), false));

        await work.RunAsync();

        var children = await work.ChildrenAsync(album);
        var releases = work.Library.Count("SELECT COUNT(DISTINCT release_id) FROM track");
        Assert.Multiple(() =>
        {
            Assert.That(children, Has.Count.EqualTo(2));
            Assert.That(children.All(t => t.State == DownloadState.Imported), Is.True);
            Assert.That(releases, Is.EqualTo(1));
            Assert.That(work.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task ATrackTheRegionDoesNotGetIsSkippedAndTheAlbumGoesOn()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Release("101"), Read("release-paid"));
        var client = fixture.Client();
        UseBandcamp(work, client);
        var edition = (await new BandcampDiscography(client).EditionAsync(new("Bandcamp:a:101", "Signal Atlas", ReleaseTypes.None)
        {
            Source = "Bandcamp", SourceId = "101", SourcePageId = "11", SourceType = "a",
        }, CancellationToken.None))!;
        var audio = Mp3(work, "Stream two");
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), request => request.RequestUri!.Query.Contains("track_id=10101", StringComparison.Ordinal)
            ? new(HttpStatusCode.UnavailableForLegalReasons) : new(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) });
        var durations = edition.Tracks.ToDictionary(t => t.VideoId!, t => t.DurationMs);
        work.Verifier.Probe = path => new(true, durations[Path.GetFileName(path).Split('.')[0]]);
        var album = await work.Coordinator.EnqueueAsync(DiscographyDownloads.Request(
            new(edition, new(new Dictionary<int, OwnedTrack>(), 2), BandcampDiscography.Candidates(edition)), false));

        await work.RunAsync();

        Assert.That((await work.ChildrenAsync(album)).Select(t => (t.State, t.Reason)), Is.EqualTo(new[]
        {
            (DownloadState.Failed, DownloadReason.RegionRestricted), (DownloadState.Imported, DownloadReason.None),
        }));
    }

    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task InterruptedTransferWaitsAndResumesWithRangeAcrossTheCdnRedirect(bool wifiOnly, bool supportsRange)
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Release("101"), Read("release-paid"));
        var client = fixture.Client();
        UseBandcamp(work, client);
        var audio = Mp3(work, "transfer");
        var partial = audio.Length / 2;
        long? range = null;
        var requests = 0;
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ =>
            new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://t4.bcbits.com/stream/abc/mp3-128/10101") } });
        fixture.Web.Route(u => u.IdnHost == "t4.bcbits.com", request =>
        {
            if (++requests == 1)
            {
                return new(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new ConnectionLost(audio[..partial], () =>
                    {
                        if (wifiOnly) work.Network.IsUnmetered = false;
                        else work.Network.IsConnected = false;
                        work.Network.Raise();
                    })) { Headers = { ContentLength = audio.Length } },
                };
            }

            range = request.Headers.Range?.Ranges.Single().From;
            if (!supportsRange)
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) };
            return new(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(audio[partial..]) { Headers = { ContentRange = new ContentRangeHeaderValue(partial, audio.Length - 1, audio.Length) } },
            };
        });
        if (wifiOnly)
            await work.Coordinator.SetWifiOnlyAsync(true);
        var id = await work.Coordinator.EnqueueAsync(NetworkDownloads.Track(Copy("10101", "11", "101", "https://artist-11.bandcamp.com/track/track-10101")));
        work.Verifier.Probe = _ => new(true, 36_000);

        await work.RunAsync();
        var stopped = await work.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(stopped.State, Is.EqualTo(DownloadState.WaitingForNetwork), stopped.ErrorDetail);
            Assert.That(stopped.Reason, Is.EqualTo(wifiOnly ? DownloadReason.WifiRequired : DownloadReason.NoNetwork));
            Assert.That(stopped.BytesDone, Is.EqualTo(partial));
        });

        work.Network.IsConnected = work.Network.IsUnmetered = true;
        await work.Coordinator.ScheduleAsync();
        await work.RunAsync();

        var imported = await work.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(range, Is.EqualTo(partial));
            Assert.That(imported.State, Is.EqualTo(DownloadState.Imported), imported.ErrorDetail);
            Assert.That(work.Library.Count("SELECT COUNT(*) FROM file"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task MediaRedirectToAnotherHostIsBlocked()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ =>
            new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://example.com/audio") } });
        Assert.ThrowsAsync<OutboundBlockedException>(() => fixture.Client().OpenMediaAsync(
            "https://bandcamp.com/stream_redirect?enc=mp3-128&track_id=10101", 0, null,
            OutboundIntent.SelectedDownload(false), CancellationToken.None));
        Assert.That(fixture.Web.Requests, Has.Count.EqualTo(1));
    }

    private static NormalizedCopy Copy(string id, string band, string album, string url) =>
        ResultNormalizer.Normalize(new(RawKind.Track, "Bandcamp", id, "Track 1", ["Atlas Field"], "Signal Atlas", null, 1)
        {
            ArtistId = band, AlbumId = album, Url = url, StreamAvailable = true,
        });

    private static void UseBandcamp(DownloadHarness work, BandcampClient client) => work.BuildRunner(engine:
        new YtDlpDownloadEngine(new DiscographyRig.CatalogRuntime(), work.Library.Log.For<YtDlpDownloadEngine>(),
            [new BandcampSource(client, work.Files)]));

    private static byte[] Mp3(DownloadHarness work, string title) =>
        File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(work.Library.Root, "media.mp3"), title, "Artist", "Album"));

    private sealed class ConnectionLost(byte[] head, Action disconnect) : MemoryStream(head)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position < Length)
                return await base.ReadAsync(buffer, token);
            disconnect();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        }
    }
}
