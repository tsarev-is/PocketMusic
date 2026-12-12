using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Tests.Follow;
using static PocketMusic.Tests.Imports.AccountTransferTests;

namespace PocketMusic.Tests.Discography;

public sealed class TransferredArtistFollowTests
{
    [Test]
    public async Task FollowKeepsTheLibraryArtistWhenTheChannelUsesAnotherAlphabet()
    {
        await using var rig = await FollowRig.CreateAsync();
        var library = rig.Metadata.Library;
        var service = new AccountTransferService(library.Database, library.Writer, new WishlistStore(library.Writer, library.Time),
            new IdleImportNetworkFactory(), library.Log.For<AccountTransferService>());
        var plan = await service.PlanAsync(Export(artists: [new("Zemfira", "UCsynthetic")], kind: ExportArchiveKind.Takeout));
        await service.ApplyAsync(plan, Select(plan, removed: true));
        var row = (await service.ArtistsAsync()).Single();
        await library.IndexAsync(library.Lib("track.mp3"), new TagSnapshot { Artists = ["Земфира"], Title = "Song" });
        var followed = await rig.Follows.FollowAsync(row.Target);
        await service.RecordFollowAsync(row, followed.Id);
        Assert.That(library.Count("SELECT related_artist_id FROM transfer_item"), Is.EqualTo(library.Count("SELECT id FROM artist WHERE followed=1")));
        Assert.That((await service.ArtistsAsync()).Single().LocalId, Is.EqualTo(followed.Id));
        Assert.That(library.Count("SELECT count(*) FROM artist"), Is.EqualTo(1));
    }

    [Test]
    public async Task TakeoutChannelStaysLocalUntilAnArtistOfMusicBrainzIsChosen()
    {
        await using var rig = await FollowRig.CreateAsync();
        var library = rig.Metadata.Library;
        var service = new AccountTransferService(library.Database, library.Writer, new WishlistStore(library.Writer, library.Time),
            new IdleImportNetworkFactory(), library.Log.For<AccountTransferService>());
        var plan = await service.PlanAsync(Export(artists: [new("Channel", "UCsynthetic")], kind: ExportArchiveKind.Takeout));
        var batch = (await service.ApplyAsync(plan, Select(plan, removed: true)))!;
        var row = (await service.ArtistsAsync()).Single();
        Assert.That(await service.HasFollowDisclosureAsync(), Is.False);
        Assert.That(rig.Web.Requests, Is.Empty);

        var followed = await rig.Follows.FollowAsync(row.Target);
        await service.RecordFollowAsync(row, followed.Id);
        Assert.That(await service.HasFollowDisclosureAsync(), Is.True);
        Assert.That(followed.SourceId, Is.EqualTo("UCsynthetic"));
        Assert.That(followed.Mode, Is.EqualTo(FollowMode.RadarOnly));
        Assert.That((await service.ArtistsAsync()).Single().LocalId, Is.Null);
        Assert.That((await service.PreviewRemovalAsync(batch.Batch)).Subscriptions, Is.EqualTo(1));
        await service.RemoveAsync(batch.Batch);
        Assert.That(await service.ArtistsAsync(), Is.Empty);

        await rig.Check.RunAsync(default);
        Assert.That(rig.Follows.Find(followed.Id)?.CheckState, Is.EqualTo(FollowCheckState.NeedsChoice));
        Assert.That(rig.Web.Requests, Is.Empty);
        Assert.That(await rig.Metadata.Journal.ReadAsync(), Is.Empty);

        await rig.Follows.ChooseArtistAsync(followed.Id, FollowAnswers.Radiohead);
        FollowAnswers.ReleaseGroups(rig.Web, []);
        await rig.Check.RunAsync(default);
        var uri = rig.Web.Requests.Single().Uri;
        Assert.That(uri.Query, Does.Contain("artist=" + FollowAnswers.Radiohead));
        Assert.That(uri.Query, Does.Not.Contain("UCsynthetic").And.Not.Contain("Channel"));
    }
}
