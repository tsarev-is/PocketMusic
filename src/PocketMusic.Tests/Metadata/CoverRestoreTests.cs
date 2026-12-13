using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Metadata;

public sealed class CoverRestoreTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task RestoreWithoutNetworkUsesFolderCopyOrLeavesPlaceholder(bool keepCopy)
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1, password: false);
        var library = fixture.Data.Library;
        var id = library.Read(c => c.Scalar<long>("SELECT id FROM release"));
        var image = Path.Combine(library.Root, "cover.jpg");
        File.WriteAllBytes(image, CoverFixtures.Image(1200));
        var publisher = new AlbumCoverPublisher(library.Writer, fixture.Data.Files, library.Thumbnails, library.Events,
            NullLogger<AlbumCoverPublisher>.Instance, fixture.Data.Directories);
        var facts = publisher.ReadImage(image, 600)!;
        Assert.That(await publisher.PublishManagedAsync(id, new CoverSource("ytmusic", "MPREb_fixture", 1200, image, facts) { VerifiedReleaseId = id }, null, default), Is.True);
        var album = library.Read(c => CoverAlbum.Read(c, id))!;
        var services = new ExternalServices(new HookedSettings(), library.Writer);
        await services.SetCoverFromSourcesAsync(false);
        var snapshot = await fixture.Service.RunNowAsync();
        Assert.That(snapshot.Open.Written, Is.True);

        File.Delete(album.SourcePath!);
        if (!keepCopy)
            File.Delete(album.FolderFile!);
        var restore = RestoreRig.For(fixture);
        Assert.That(await restore.Service.RestoreAsync(restore.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));

        var restored = library.Read(c => CoverAlbum.Read(c, id))!;
        Assert.That(restored.Provider, Is.EqualTo("ytmusic"));
        Assert.That(restored.OriginSha256, Is.EqualTo(facts.Sha256));
        Assert.That(restored.Sha256, Is.EqualTo(keepCopy ? facts.Sha256 : null));
        Assert.That(services.CoverFromSourcesEnabled, Is.False);
        Assert.That(await new OutboundJournal(library.Writer, library.Time).ReadAsync(), Is.Empty);
        if (keepCopy)
            Assert.That(fixture.Data.Files.ComputeSha256(restored.SourcePath!), Is.EqualTo(facts.Sha256));
    }
}
