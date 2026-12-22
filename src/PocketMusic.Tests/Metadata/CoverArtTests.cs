using System.Net;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Covers from Cover Art Archive: only for an album without a cover of its own, through the publication protocol.
/// </summary>
public sealed class CoverArtTests
{
    private MetadataRig _rig = null!;
    private static readonly string FrontPath = "/release/" + MusicBrainzAnswers.OkComputerRelease + "/front-1200";

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _rig.DisposeAsync();
    }

    private static byte[] Red => File.ReadAllBytes(Library.AudioFiles.Fixture("cover-red.jpg"));

    private async Task<(long FileId, long TrackId, string Path)> ImportAsync(byte[]? picture = null)
    {
        var imported = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009, picture: picture);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(imported.Path));
        return imported;
    }

    private string PathOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId))!);

    private long? ArtworkOf(long trackId) => _rig.Library.Read(c => c.Scalar<long?>("SELECT artwork_id FROM release WHERE id = (SELECT release_id FROM track WHERE id = @t)", ("@t", trackId)));

    private string OutcomeOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", fileId))!);

    [Test]
    public async Task AlbumWithoutACover_GetsTheFrontFromTheArchive_PublishedNextToTheTracks()
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Network.Route(u => u.Host == "coverartarchive.org" && u.AbsolutePath == FrontPath, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Red) });

        await _rig.Engine.EnrichAsync(fileId, default);

        var folder = Path.GetDirectoryName(PathOf(fileId))!;
        Assert.Multiple(() =>
        {
            Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
            Assert.That(_rig.Network.CoverArtCalls, Is.EqualTo(1));
            Assert.That(File.Exists(Path.Combine(folder, "cover.jpg")), Is.True, "the cover is a file of the album folder");
            Assert.That(File.ReadAllBytes(Path.Combine(folder, "cover.jpg")), Is.EqualTo(Red));
            Assert.That(ArtworkOf(trackId), Is.Not.Null, "the album shows it");
            Assert.That(Directory.EnumerateFiles(_rig.CoversFolder).Select(Path.GetFileName), Is.EqualTo(new[] { "caa-" + MusicBrainzAnswers.OkComputerRelease + "-1200.jpg" }), "no part is left");
        });
        Assert.That((await _rig.Journal.ReadAsync()).Where(e => e.Provider == OutboundProvider.CoverArtArchive).Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.FileEnrichment));
    }

    [Test]
    public async Task AlbumWithACoverOfItsOwn_AsksNothing()
    {
        var (fileId, trackId, _) = await ImportAsync(picture: Red);
        Assert.That(ArtworkOf(trackId), Is.Not.Null, "the file has its own cover");

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That(_rig.Network.CoverArtCalls, Is.Zero, "no request to Cover Art Archive");
        Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(PathOf(fileId))!, "cover.jpg")), Is.False);
    }

    [Test]
    public async Task ArchiveWithoutTheCover_TheTrackStaysFound_AndTheMissIsRememberedForAWhile()
    {
        var (fileId, trackId, _) = await ImportAsync();

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"), "a missing cover is no failure");
        Assert.That(_rig.Network.CoverArtCalls, Is.EqualTo(3));
        Assert.That(ArtworkOf(trackId), Is.Null);
        Assert.That(Directory.Exists(_rig.CoversFolder) ? Directory.EnumerateFiles(_rig.CoversFolder) : [], Is.Empty);

        await _rig.Store.RequeueFileAsync(fileId);
        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(_rig.Network.CoverArtCalls, Is.EqualTo(3), "a 404 is not asked again within the term");
        _rig.Library.Time.Advance(TimeSpan.FromDays(31));
        await _rig.Store.RequeueFileAsync(fileId);
        await _rig.Engine.EnrichAsync(fileId, default);
        Assert.That(_rig.Network.CoverArtCalls, Is.EqualTo(6), "and is asked again after it");
    }

    [Test]
    public async Task ArchiveRedirectingToTheStorage_IsFollowed()
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Network.Route(u => u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://ia800000.us.archive.org/1/items/mbid-x/mbid-x-front-500.jpg") },
        });
        _rig.Network.Route(u => u.Host.StartsWith("ia800000", StringComparison.Ordinal), _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Red) });

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(ArtworkOf(trackId), Is.Not.Null);
    }

    [Test]
    public async Task CoverDoesNotDecode_IsNotPublished()
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Network.Route(u => u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(Library.AudioFiles.Fixture("broken.jpg"))) });

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That(ArtworkOf(trackId), Is.Null);
        Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(PathOf(fileId))!, "cover.jpg")), Is.False);
    }

    [Test]
    public async Task ArchiveUnavailable_NothingIsChanged_AndTheNextPortionCompletesTheTrack()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var before = _rig.TagsOf(path).Digest();
        _rig.Network.Status(u => u.Host == "coverartarchive.org", HttpStatusCode.InternalServerError);

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(OutcomeOf(fileId), Is.EqualTo("unavailable"));
            Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before), "the file keeps its tags until the whole step can be done");
            Assert.That(PathOf(fileId), Is.EqualTo(path));
            Assert.That(_rig.Library.Read(c => c.Scalar<string?>("SELECT mbid FROM recording WHERE id = (SELECT recording_id FROM track WHERE id = @t)", ("@t", trackId))), Is.Null, "the library is as it was");
            Assert.That(ArtworkOf(trackId), Is.Null);
        });

        _rig.Network.Route(u => u.Host == "coverartarchive.org" && u.AbsolutePath == FrontPath, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Red) });
        await _rig.Store.RequeueAsync(EnrichmentOutcome.Unavailable);
        await _rig.RunPortionAsync();

        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That(_rig.TagsOf(PathOf(fileId)).Album, Is.EqualTo("OK Computer"));
        Assert.That(ArtworkOf(trackId), Is.Not.Null);
    }

    [Test]
    public async Task OversizedBodyWithoutALength_IsStoppedAtTheLimit_AndRememberedAsNoCover()
    {
        await _rig.DisposeAsync();
        _rig = await MetadataRig.CreateAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.Zero, MaxCoverBytes = 4096 });
        var (fileId, trackId, _) = await ImportAsync();
        var served = 0L;
        _rig.Network.Route(u => u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new EndlessContent(n => served = n) });

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(OutcomeOf(fileId), Is.EqualTo("found"), "a cover that is too big is no failure of the track");
            Assert.That(ArtworkOf(trackId), Is.Null);
            Assert.That(served, Is.LessThan(64 * 1024), "the body was not read to its end");
            Assert.That(Directory.Exists(_rig.CoversFolder) ? Directory.EnumerateFiles(_rig.CoversFolder) : [], Is.Empty);
        });
    }

    [Test]
    public async Task TruncatedImage_IsNotKept_AndTheTrackIsTriedAgainLater()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var whole = Red;
        _rig.Network.Route(u => u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(whole[..^10]) });

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(OutcomeOf(fileId), Is.EqualTo("unavailable"));
            Assert.That(ArtworkOf(trackId), Is.Null);
            Assert.That(_rig.TagsOf(path).Album, Is.EqualTo("OK Computer (Remastered)"), "the tags wait for the whole step");
            Assert.That(Directory.Exists(_rig.CoversFolder) ? Directory.EnumerateFiles(_rig.CoversFolder) : [], Is.Empty, "no half image is cached");
        });

        _rig.Network.Route(u => u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(whole) });
        await _rig.Store.RequeueAsync(EnrichmentOutcome.Unavailable);
        await _rig.RunPortionAsync();

        Assert.That(ArtworkOf(trackId), Is.Not.Null, "the whole image arrived the second time");
    }

    [Test]
    public void TheEndOfAnImage_IsTheEndOfItsFormat()
    {
        var png = File.ReadAllBytes(Library.AudioFiles.Fixture("cover-blue.png"));
        Assert.Multiple(() =>
        {
            Assert.That(PocketMusic.Core.Metadata.CoverArt.CoverArtClient.IsComplete(Red, "image/jpeg"), Is.True);
            Assert.That(PocketMusic.Core.Metadata.CoverArt.CoverArtClient.IsComplete(Red[..^2], "image/jpeg"), Is.False);
            Assert.That(PocketMusic.Core.Metadata.CoverArt.CoverArtClient.IsComplete(png, "image/png"), Is.True);
            Assert.That(PocketMusic.Core.Metadata.CoverArt.CoverArtClient.IsComplete(png[..^12], "image/png"), Is.False);
        });
    }

    [Test]
    public async Task ArchiveSwitchedOff_NothingIsAskedAndSwitchingItOnFetchesTheCover()
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Network.Route(u => u.Host == "coverartarchive.org" && u.AbsolutePath == FrontPath, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Red) });
        await _rig.Coordinator.StartAsync();
        _rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.That(_rig.Network.CoverArtCalls, Is.Zero);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"), "MusicBrainz still works");
        Assert.That(ArtworkOf(trackId), Is.Null);

        _rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        for (var i = 0; i < 300 && !await _rig.Store.HasPendingAsync(); i++)
        {
            await Task.Delay(10);
        }

        await _rig.RunPortionAsync();
        Assert.That(ArtworkOf(trackId), Is.Not.Null, "the cover arrived after the switch was turned on");
        Assert.That(_rig.Network.CoverArtCalls, Is.EqualTo(1));
    }

    [TestCase(HttpStatusCode.Gone)]
    [TestCase(HttpStatusCode.UnavailableForLegalReasons)]
    public async Task ACoverTheArchiveRefusesForGood_IsNoCover_AndHoldsNothingUp(HttpStatusCode status)
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Network.Status(u => u.Host == "coverartarchive.org", status);

        await _rig.Engine.EnrichAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
            Assert.That(ArtworkOf(trackId), Is.Null);
        });
        Assert.That(await _rig.Store.GetRetryAfterAsync(), Is.EqualTo(DateTimeOffset.MinValue), "the other files do not wait");
    }

    [Test]
    public async Task ACoverTheArchiveRefusesNow_HoldsNothingUp_AndIsAskedForAgainLater()
    {
        var (fileId, _, _) = await ImportAsync();
        _rig.Network.Status(u => u.Host == "coverartarchive.org", HttpStatusCode.Forbidden);
        await _rig.Engine.EnrichAsync(fileId, default);
        Assert.That(OutcomeOf(fileId), Is.EqualTo("found"));
        Assert.That(await _rig.Store.GetRetryAfterAsync(), Is.EqualTo(DateTimeOffset.MinValue), "the other files do not wait");
        _rig.Network.Route(u => u.Host == "coverartarchive.org" && u.AbsolutePath == FrontPath, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Red) });
        async Task<bool> HasCoverAsync() => await _rig.Covers.GetFrontAsync(MusicBrainzAnswers.OkComputerRelease, OutboundIntent.AfterImport, default) is not null;

        Assert.That(await HasCoverAsync(), Is.False, "not at once");
        _rig.Library.Time.Advance(TimeSpan.FromHours(7));

        Assert.That(await HasCoverAsync(), Is.True);
    }
}
