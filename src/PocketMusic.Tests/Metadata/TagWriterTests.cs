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
    public void TheNumberOfTracksAndTheCompilationFlagAreWrittenAndTakenBack(string fixture)
    {
        var path = AudioFiles.Copy(fixture, Path.Combine(Path.GetTempPath(), "pm-tagw-" + Guid.NewGuid().ToString("N"), fixture));
        try
        {
            var writer = new TagWriter(NullLogger<TagWriter>.Instance, new Core.Platform.LocalFileSystem());
            TagSnapshot Read() => new TagReader(NullLogger<TagReader>.Instance, new Core.Platform.LocalFileSystem()).Read(path, ContainerSniffer.Sniff(path));
            var edit = new TagEdit { TrackNumber = 2, TrackTotal = 12, DiscNumber = 1, DiscTotal = 2, Compilation = true };
            writer.Write(path, edit);
            var tags = Read();
            Assert.That((tags.TrackNumber, tags.TrackTotal, tags.DiscNumber, tags.DiscTotal, tags.IsCompilation), Is.EqualTo(((int?)2, (int?)12, (int?)1, (int?)2, true)));
            Assert.That(edit.IsAlreadyIn(tags));

            writer.Write(path, new TagEdit { Compilation = false, Clear = ["track", "trackTotal", "disc", "discTotal"] });
            tags = Read();
            Assert.That((tags.TrackNumber, tags.TrackTotal, tags.DiscNumber, tags.DiscTotal, tags.IsCompilation), Is.EqualTo(((int?)null, (int?)null, (int?)null, (int?)null, false)));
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

    /// <summary>
    /// The pictures of a file: what they show, how they are described, and their bytes.
    /// </summary>
    internal static List<(ATL.PictureInfo.PIC_TYPE Type, string Description, string Sha)> PicturesOf(string path) =>
        [.. new ATL.Track(path).EmbeddedPictures.Select(p => (p.PicType, p.Description ?? string.Empty, Sha(p.PictureData)))];

    internal static string Sha(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    /// <summary>
    /// Gives a file a booklet, a front cover with a description and a back cover. MP4 does not name them: the front is the first there.
    /// </summary>
    internal static void AddPictures(string path, int front = 300)
    {
        var track = new ATL.Track(path);
        track.EmbeddedPictures.Clear();
        var cover = (front, ATL.PictureInfo.PIC_TYPE.Front, "The cover, first pressing");
        var booklet = (410, ATL.PictureInfo.PIC_TYPE.Leaflet, "Page 1");
        (int Side, ATL.PictureInfo.PIC_TYPE Type, string Description)[] pictures = path.EndsWith(".m4a", StringComparison.Ordinal) ? [cover, booklet] : [booklet, cover];
        foreach (var (side, type, description) in (IEnumerable<(int, ATL.PictureInfo.PIC_TYPE, string)>)[.. pictures, (420, ATL.PictureInfo.PIC_TYPE.Back, "The back"), (430, ATL.PictureInfo.PIC_TYPE.Leaflet, "Page 2")])
        {
            var picture = ATL.PictureInfo.fromBinaryData(CoverFixtures.Image(side), type);
            picture.Description = description;
            track.EmbeddedPictures.Add(picture);
        }

        Assert.That(track.Save());
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    [TestCase("plain.m4a")]
    public void ANewFrontCoverLeavesTheOtherPicturesAndComesBackAsItWas(string fixture)
    {
        var directory = Path.Combine(Path.GetTempPath(), "pm-tagw-" + Guid.NewGuid().ToString("N"));
        var path = AudioFiles.Copy(fixture, Path.Combine(directory, fixture));
        try
        {
            AddPictures(path);
            var before = PicturesOf(path);
            Assert.That(before, Has.Count.EqualTo(4));
            var writer = new TagWriter(NullLogger<TagWriter>.Instance, new Core.Platform.LocalFileSystem());
            SavedCover? former;
            using (var stream = File.OpenRead(path))
            {
                former = FrontCover.Keep(stream, ContainerSniffer.Sniff(path), (bytes, _) =>
                {
                    File.WriteAllBytes(Path.Combine(directory, "former"), bytes);
                    return Path.Combine(directory, "former");
                });
            }

            var front = CoverFixtures.Image(1200);
            File.WriteAllBytes(Path.Combine(directory, "front"), front);
            writer.Write(path, new TagEdit { CoverPath = Path.Combine(directory, "front"), CoverSha256 = Sha(front) });

            var after = PicturesOf(path);
            var old = Sha(CoverFixtures.Image(300));
            Assert.That(after.Where(p => p.Sha != Sha(front)), Is.EqualTo(before.Where(p => p.Sha != old)), "the booklet and the back");
            Assert.That(after, Has.Count.EqualTo(4));

            writer.Write(path, new TagEdit { FormerCover = former });
            Assert.That(PicturesOf(path), Is.EqualTo(before));

            writer.Write(path, new TagEdit { RemoveCover = true });
            Assert.That(PicturesOf(path), Is.EqualTo(before.Where(p => p.Sha != old)), "only the front cover goes");
            if (fixture != "plain.m4a")
            {
                writer.Write(path, new TagEdit { RemoveCover = true });
                Assert.That(PicturesOf(path), Has.Count.EqualTo(3), "a booklet is no front cover");
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    [TestCase("plain.m4a")]
    public void ClearedNumbersAndIdentifiersLeaveTheFileAndAYearStaysAYear(string fixture)
    {
        var directory = Path.Combine(Path.GetTempPath(), "pm-tagw-" + Guid.NewGuid().ToString("N"));
        var path = AudioFiles.Tagged(Path.Combine(directory, fixture), "Song", "Artist", "Album", year: 1989, basis: fixture);
        try
        {
            var writer = new TagWriter(NullLogger<TagWriter>.Instance, new Core.Platform.LocalFileSystem());
            TagSnapshot Read() => new TagReader(NullLogger<TagReader>.Instance, new Core.Platform.LocalFileSystem()).Read(path, ContainerSniffer.Sniff(path));
            var before = Read();
            Assert.That(before.Date, Is.EqualTo("1989"));

            writer.Write(path, new TagEdit
            {
                TrackNumber = 3, DiscNumber = 1, DiscTotal = 2, RecordingMbid = Edit.RecordingMbid, ReleaseMbid = Edit.ReleaseMbid,
                ReleaseGroupMbid = Edit.ReleaseGroupMbid, ReleaseType = "album",
            });
            Assert.That(Read(), Has.Property(nameof(TagSnapshot.TrackNumber)).EqualTo(3).And.Property(nameof(TagSnapshot.Date)).EqualTo("1989"));

            TagEdit undo = new() { Clear = ["track", "disc", "discTotal", TagEdit.RecordingIdentity, TagEdit.ReleaseIdentity] };
            writer.Write(path, undo);

            Assert.That(undo.IsAlreadyIn(Read()), Is.True);
            Assert.That(Read().Digest(), Is.EqualTo(before.Digest()));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// The fields are named by what the file is, not by its name: other programs look for them there.
    /// </summary>
    [TestCase("plain.flac", "song.mp3", "MUSICBRAINZ_TRACKID")]
    public void AFileWithTheExtensionOfAnotherFormatTakesTheIdentifiersUnderItsOwnNames(string fixture, string name, string field)
    {
        var path = AudioFiles.Copy(fixture, Path.Combine(Path.GetTempPath(), "pm-tagw-" + Guid.NewGuid().ToString("N"), name));
        try
        {
            new TagWriter(NullLogger<TagWriter>.Instance, new Core.Platform.LocalFileSystem()).Write(path, Edit);
            using var stream = File.OpenRead(path);
            var sniff = ContainerSniffer.Sniff(stream);
            stream.Position = 0;
            var fields = new ATL.Track(stream, sniff.MimeType).AdditionalFields;
            Assert.That(fields.Keys, Does.Contain(field));
            Assert.That(fields[field], Is.EqualTo(Edit.RecordingMbid));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }
}
