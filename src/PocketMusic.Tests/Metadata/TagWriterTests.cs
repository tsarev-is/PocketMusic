using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Metadata;

public sealed class TagWriterTests
{
    internal static readonly TagEdit Edit = new()
    {
        Title = "Paranoid Android",
        Artist = "Radiohead",
        Album = "OK Computer",
        AlbumArtist = "Radiohead",
        Date = "1997-05-21",
        TrackNumber = 2,
        DiscNumber = 1,
        DiscTotal = 1,
        RecordingMbid = "8f3471b5-7e6a-48da-86a9-c1c07a0f47ae",
        ReleaseMbid = "b1392450-e666-3926-a536-22c65f834433",
        ReleaseGroupMbid = "b1392450-e666-3926-a536-22c65f834434",
        ReleaseType = "album",
        ArtistMbid = "a74b1b7f-71a5-4011-9441-d0b5e4122711",
        AlbumArtistMbid = "a74b1b7f-71a5-4011-9441-d0b5e4122711",
    };

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    [TestCase("plain.m4a")]
    public void WrittenTagsAndIdentifiersReadBackFromTheFile(string fixture)
    {
        var path = AudioFiles.Copy(fixture, Path.Combine(Path.GetTempPath(), "pm-tagw-" + Guid.NewGuid().ToString("N"), fixture));
        try
        {
            new TagWriter(NullLogger<TagWriter>.Instance, new Core.Platform.LocalFileSystem()).Write(path, Edit);
            var tags = new TagReader(NullLogger<TagReader>.Instance, new Core.Platform.LocalFileSystem()).Read(path, ContainerSniffer.Sniff(path));
            Assert.Multiple(() =>
            {
                Assert.That(tags.Title, Is.EqualTo("Paranoid Android"));
                Assert.That(tags.Artists, Is.EqualTo(new[] { "Radiohead" }));
                Assert.That(tags.Album, Is.EqualTo("OK Computer"));
                Assert.That(tags.AlbumArtist, Is.EqualTo("Radiohead"));
                Assert.That(tags.Year, Is.EqualTo(1997));
                Assert.That(tags.TrackNumber, Is.EqualTo(2));
                Assert.That(tags.RecordingMbid, Is.EqualTo(Edit.RecordingMbid));
                Assert.That(tags.ReleaseMbid, Is.EqualTo(Edit.ReleaseMbid));
                Assert.That(tags.ReleaseGroupMbid, Is.EqualTo(Edit.ReleaseGroupMbid));
                Assert.That(tags.ArtistMbid, Is.EqualTo(Edit.ArtistMbid));
                Assert.That(tags.AlbumArtistMbid, Is.EqualTo(Edit.AlbumArtistMbid));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    [TestCase("plain.m4a")]
    public void AJointCreditKeepsItsArtistsApartAndAnotherArtistForgetsThem(string fixture)
    {
        var path = AudioFiles.Copy(fixture, Path.Combine(Path.GetTempPath(), "pm-tagw-" + Guid.NewGuid().ToString("N"), fixture));
        try
        {
            var writer = new TagWriter(NullLogger<TagWriter>.Instance, new Core.Platform.LocalFileSystem());
            TagSnapshot Read() => new TagReader(NullLogger<TagReader>.Instance, new Core.Platform.LocalFileSystem()).Read(path, ContainerSniffer.Sniff(path));
            CreditedArtist[] artists = [new("Nick Cave", Guid.NewGuid().ToString()), new("Kylie Minogue", Guid.NewGuid().ToString())];
            var before = Read();
            var edit = Edit with { Artist = "Nick Cave & Kylie Minogue", ArtistMbid = artists[0].Mbid, CreditedArtists = artists };
            writer.Write(path, edit);
            var tags = Read();
            Assert.Multiple(() =>
            {
                Assert.That(tags.Artists, Is.EqualTo(new[] { "Nick Cave & Kylie Minogue" }), "the credit as it is written");
                Assert.That(tags.CreditedArtists, Is.EqualTo(artists));
                Assert.That(tags.ArtistMbid, Is.EqualTo(artists[0].Mbid));
                Assert.That(tags.CreditedAlbumArtists, Is.Empty);
                Assert.That((tags with { Title = "x" }).Digest(), Is.EqualTo((edit.ApplyTo(before) with { Title = "x", Year = tags.Year, Date = tags.Date }).Digest()), "the library and the file agree");
            });

            writer.Write(path, new TagEdit { Artist = "Somebody", Clear = [TagEdit.ArtistIdentity] });
            tags = Read();
            Assert.Multiple(() =>
            {
                Assert.That(tags.Artists, Is.EqualTo(new[] { "Somebody" }));
                Assert.That(tags.CreditedArtists, Is.Empty);
                Assert.That(tags.ArtistMbid, Is.Null);
                Assert.That(tags.AlbumArtistMbid, Is.EqualTo(Edit.AlbumArtistMbid));
                Assert.That(tags.RecordingMbid, Is.EqualTo(Edit.RecordingMbid));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }
}
