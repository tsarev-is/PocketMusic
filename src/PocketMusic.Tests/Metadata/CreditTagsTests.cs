using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The tags of a joint credit of MusicBrainz or of a source: the credit as it is written, and each artist with the own identifier.
/// </summary>
public sealed class CreditTagsTests
{
    private static readonly MbCredit A = new("A", "A-ID", " & ");
    private static readonly MbCredit B = new("B", "B-ID", "");
    private static readonly MbReleaseGroup Group = new("G", "Album", "Album", [], null);

    private static MbTrack Track(params MbCredit[] credits) => new("T", 1, "Song", 1000, "R", credits);

    private static MbRelease Release(IReadOnlyList<MbCredit> credits, MbTrack track) => new("E", "Album", "Official", "2001", null, Group, credits, [new MbMedium(1, 1, [track])]);

    [Test]
    public void IdentificationAndDiscographyGiveEachArtistTheOwnIdentifier()
    {
        var release = Release([new("A", "A-ID", "")], Track(A, B));
        var identified = new Identification(new("R", "Song", 1000, null, [A, B], [release], null), release, release.Media[0].Tracks[0]).ToTagEdit();
        var edition = DiscographyCatalog.FromMusicBrainz(release, new("G", "Album", ReleaseTypes.Album), new("A"), "A-ID");
        var downloaded = DiscographyDownloads.Tags(new DownloadJob { Discography = new(edition, 1) }, edition)!;
        foreach (var edit in new[] { identified, downloaded })
        {
            Assert.Multiple(() =>
            {
                Assert.That(edit.Artist, Is.EqualTo("A & B"));
                Assert.That(edit.CreditedArtists, Is.EqualTo(new CreditedArtist[] { new("A", "A-ID"), new("B", "B-ID") }));
                Assert.That((edit.AlbumArtist, edit.AlbumArtistMbid, edit.CreditedAlbumArtists), Is.EqualTo(("A", "A-ID", (IReadOnlyList<CreditedArtist>?)null)));
            });
        }
    }

    [Test]
    public void AMissingIdentifierIsNotTakenFromAnotherArtist()
    {
        var release = Release([new("A", "A-ID", "")], Track(new MbCredit("C", null, " feat. "), B));
        var identified = new Identification(new("R", "Song", 1000, null, [], [release], null), release, release.Media[0].Tracks[0]).ToTagEdit();
        Assert.That(identified.ArtistMbid, Is.Null);
        Assert.That(identified.CreditedArtists!.Select(a => a.Mbid), Is.All.Null);

        release = Release([new("A", "A-ID", "")], Track(new MbCredit("C", null, "")));
        var edition = DiscographyCatalog.FromMusicBrainz(release, new("G", "Album", ReleaseTypes.Album), new("A"), "A-ID");
        Assert.That(DiscographyDownloads.Tags(new DownloadJob { Discography = new(edition, 1) }, edition)!.ArtistMbid, Is.Null, "the artist of the album is another one");
    }

    [Test]
    public void ALaterEditOfTheArtistTakesTheArtistsOfTheCreditAway()
    {
        var older = new TagEdit { Artist = "A & B", ArtistMbid = "A-ID", CreditedArtists = [new("A", "A-ID"), new("B", "B-ID")] };
        var merged = TagEdit.Merge(older, new TagEdit { Artist = "C", Clear = [TagEdit.ArtistIdentity] });
        var tags = merged.ApplyTo(new TagSnapshot { Artists = ["A"], ArtistMbid = "A-ID" });
        Assert.That((tags.Artists[0], tags.ArtistMbid, tags.CreditedArtists.Count), Is.EqualTo(("C", (string?)null, 0)));
        merged = TagEdit.Merge(merged, older);
        tags = merged.ApplyTo(new TagSnapshot());
        Assert.That((tags.ArtistMbid, tags.CreditedArtists.Count), Is.EqualTo(("A-ID", 2)));
    }

    [TestCase(null)]
    [TestCase("A, B")]
    public void ADownloadKeepsTheArtistsTheSourceNamed(string? inFile)
    {
        var hints = new TagHints("Song", "A" + TagHints.ArtistSeparator + "B", null, null);
        var tags = hints.Fill(new TagSnapshot { Artists = inFile is null ? [] : [inFile] });
        Assert.That(tags.Artists, Is.EqualTo(new[] { "A, B" }));
        Assert.That(tags.CreditedArtists.Select(a => a.Name), Is.EqualTo(new[] { "A", "B" }));
        Assert.That(hints.Fill(new TagSnapshot { Artists = ["C"] }).CreditedArtists, Is.Empty);
    }
}
