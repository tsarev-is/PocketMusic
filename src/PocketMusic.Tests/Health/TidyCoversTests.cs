using System.Net;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The poor covers of identified albums: which are replaced, with what, and «Вернуть как было».
/// </summary>
public sealed class TidyCoversTests
{
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await MetadataRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private TidyCovers Covers() => new(_rig.Library.Writer, _rig.Covers, new AlbumCoverPublisher(_rig.Library.Writer, _rig.Files, _rig.Library.Thumbnails,
        _rig.Library.Events, _rig.Library.Log.For<AlbumCoverPublisher>(), tags: _rig.Library.Tags), _rig.Services, _rig.Library.Events, _rig.Library.Time,
        _rig.Library.Log.For<TidyCovers>());

    private Task<bool> CheckAsync(long release) => Covers().CheckAsync(release, OutboundIntent.AutomaticEnrichment(() => true, wifiOnly: true), default);

    private CoverAlbum AlbumOf(long release) => _rig.Library.Read(c => CoverAlbum.Read(c, release))!;

    private string? StateOf(long release) =>
        _rig.Library.Read(c => c.Scalar<string>("SELECT state || ':' || reason FROM tidy_cover WHERE release_id = @r", ("@r", release)));

    private IReadOnlyList<HealthItem> Fixed() => _rig.Library.Read(c => HealthQueries.Items(c, HealthCategory.AutoFixed, default));

    private void Front(int side) => CoverPolicyTests.Image(_rig, $"/release/{CoverPolicyTests.Release}/front-1200", CoverFixtures.Image(side));

    [TestCase(300, 300, "small")]
    [TestCase(1280, 720, "video")]
    public async Task APoorCoverGivesWayToTheFrontOfTheEditionAndUndoBringsItBack(int width, int height, string reason)
    {
        Front(1200);
        var release = await CoverPolicyTests.AlbumAsync(_rig, picture: CoverFixtures.Image(width, height));
        var before = AlbumOf(release);
        var file = before.Tracks.Single().Path;
        var bytes = _rig.Files.ComputeSha256(file);

        Assert.That(await CheckAsync(release), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(AlbumOf(release), Has.Property(nameof(CoverAlbum.Side)).EqualTo(1200).And.Property(nameof(CoverAlbum.Managed)).True);
            Assert.That(StateOf(release), Is.EqualTo("fixed:" + reason));
            Assert.That(Fixed().Single().ReleaseId, Is.EqualTo(release));
            Assert.That(_rig.Files.ComputeSha256(file), Is.EqualTo(bytes), "the picture in the file stays");
        });

        Assert.That(await Covers().UndoAsync(release), Is.EqualTo(TidyUndoResult.Restored));

        Assert.Multiple(() =>
        {
            Assert.That(AlbumOf(release).Sha256, Is.EqualTo(before.Sha256));
            Assert.That(StateOf(release), Is.EqualTo("undone:" + reason));
            Assert.That(Fixed(), Is.Empty);
        });
        Assert.That(await CheckAsync(release), Is.False, "and the next pass leaves it");
    }

    [Test]
    public async Task TracksWithDifferentCoversGetOne()
    {
        Front(1200);
        var release = await CoverPolicyTests.AlbumAsync(_rig, title: "One", picture: CoverFixtures.Image(800));
        await _rig.ImportAsync("Two", "Artist", "Album", subfolder: "Album", picture: CoverFixtures.Image(900));
        Assume.That(AlbumOf(release).Tracks.Select(t => t.Id).Distinct().Count(), Is.EqualTo(2));

        Assert.That(await CheckAsync(release), Is.True);
        Assert.That(StateOf(release), Is.EqualTo("fixed:mixed"));
        Assert.That(AlbumOf(release).Side, Is.EqualTo(1200));
    }

    [Test]
    public async Task AGoodCoverIsNotAskedAbout()
    {
        Front(1200);
        var release = await CoverPolicyTests.AlbumAsync(_rig, picture: CoverFixtures.Image(600));

        Assert.That(await CheckAsync(release), Is.False);
        Assert.That(_rig.Network.CoverArtCalls, Is.Zero);
    }

    [Test]
    public async Task AnAlbumWithoutAnEditionIsNotAskedAbout()
    {
        var release = await CoverPolicyTests.AlbumAsync(_rig, mbid: null, picture: CoverFixtures.Image(300));

        Assert.That(await CheckAsync(release), Is.False);
        Assert.That(_rig.Network.CoverArtCalls, Is.Zero);
    }

    [Test]
    public async Task TheOwnersWordStands()
    {
        Front(1200);
        var release = await CoverPolicyTests.AlbumAsync(_rig, picture: CoverFixtures.Image(300));
        // As after a restore: the state of the enrichment is not in a backup.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_item; INSERT INTO owner_edit (file_id, revision, updated_at) SELECT id, 1, 1 FROM file"));
        Assert.That(await CheckAsync(release), Is.False, "the owner edited the tags of the album");

        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM owner_edit");
            c.Execute("UPDATE cover_origin SET provider = 'owner' WHERE release_id = @r", ("@r", release));
            c.Execute("INSERT OR IGNORE INTO cover_origin (release_id, artwork_id, provider) SELECT id, artwork_id, 'owner' FROM release WHERE id = @r", ("@r", release));
        });
        Assert.That(await CheckAsync(release), Is.False, "the owner chose the cover");
        Assert.That(_rig.Network.CoverArtCalls, Is.Zero);
    }

    [Test]
    public async Task AnArchiveWithoutTheCoverIsAskedOnceAndOneThatIsSilentAgain()
    {
        var release = await CoverPolicyTests.AlbumAsync(_rig, picture: CoverFixtures.Image(300));
        _rig.Network.Offline = true;
        Assert.That(await CheckAsync(release), Is.False);
        Assert.That(StateOf(release), Is.Null, "it keeps its turn");

        _rig.Network.Offline = false;
        _rig.Network.Status(uri => uri.Host == "coverartarchive.org", HttpStatusCode.NotFound);
        _rig.Library.Time.Advance(TimeSpan.FromHours(1));
        Assert.That(await CheckAsync(release), Is.False);
        Assert.That(StateOf(release), Is.EqualTo("checked:small"));
    }
}
