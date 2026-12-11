using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Discography;

public sealed class TransferredArtistFollowTests
{
    [Test]
    public async Task ExplicitFollowUsesArtistLookupAndPreservesAnExistingAutomaticFollow()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """
            {"artists":[
              {"id":"11111111-1111-4111-8111-111111111111","name":"Example Artist","score":100},
              {"id":"22222222-2222-4222-8222-222222222222","name":"Example Artist","score":95}
            ]}
            """);
        var library = rig.Work.Library;
        var follow = new TransferredArtistFollow(rig.Metadata.Client, library.Writer);
        var artist = new TransferredArtist("synthetic", "Example Artist", null, "spotify:artist:privateSynthetic", false);
        Assert.That(await follow.HasConsentAsync(), Is.False);
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);

        var matches = await follow.FindAsync(artist);
        Assert.That(matches, Has.Count.EqualTo(2));
        await follow.FollowAsync("spotify", artist, matches[1]);
        var id = library.Read(c => c.Scalar<long>("SELECT id FROM artist WHERE followed=1 AND mbid=@mbid", ("@mbid", matches[1].Id)));
        Assert.That(id, Is.Positive);
        Assert.That(library.Read(c => c.Scalar<int>("SELECT follow_auto_download FROM artist WHERE id=@id", ("@id", id))), Is.Zero);
        Assert.That(await follow.HasConsentAsync(), Is.True);
        Assert.That(rig.Metadata.Network.Requests.Single().Uri.Query, Does.Not.Contain("privateSynthetic"));
        Assert.That((await rig.Metadata.Journal.ReadAsync()).Single().Operation, Is.EqualTo(OutboundOperation.ArtistCatalog));

        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE artist SET follow_auto_download=1 WHERE id=@id", ("@id", id)));
        await follow.FollowAsync("spotify", artist with { LocalId = id }, matches[1]);
        Assert.That(library.Read(c => c.Scalar<int>("SELECT follow_auto_download FROM artist WHERE id=@id", ("@id", id))), Is.EqualTo(1));
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(1));
    }
}
