using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The proof that a file with new tags has the sound and every untouched tag of the file before it.
/// </summary>
public sealed class RewriteProofTests
{
    private const string Mbid = "11111111-1111-4111-8111-111111111111";

    private readonly LocalFileSystem _files = new();
    private string _folder = null!;

    // The first reader sets up the tag library for the whole process, as in the app: not in the middle of a test, by a test that runs beside it.
    [OneTimeSetUp]
    public void SetUpTheTagLibrary() => _ = new TagReader(NullLogger<TagReader>.Instance, _files);

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("pocketmusic-proof-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private static AudioContent? ContentOf(string path)
    {
        using var stream = File.OpenRead(path);
        return AudioContent.Read(stream, ContainerSniffer.Sniff(stream).Container);
    }

    private string? Rewrite(string path, TagEdit edit)
    {
        var before = ContentOf(path);
        new TagWriter(NullLogger<TagWriter>.Instance, _files).Write(path, edit);
        return RewriteProof.Missing(before, ContentOf(path), edit, ContainerSniffer.Sniff(path).Container);
    }

    private string Tagged(string fixture) => AudioFiles.Tagged(Path.Combine(_folder, fixture), "Title", "Artist", "Album", "Album artist", trackNo: 3, discNo: 1, year: 2009, basis: fixture,
        picture: File.ReadAllBytes(AudioFiles.Fixture("cover-red.jpg")), comment: "Words");

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    [TestCase("plain.m4a")]
    public void AnOrdinaryRewriteKeepsTheSoundAndTheOtherTags(string fixture)
    {
        var cover = AudioFiles.Fixture("cover-blue.png");
        Assert.That(Rewrite(Tagged(fixture), new TagEdit { RecordingMbid = Mbid, ReleaseMbid = Mbid }), Is.Null);
        Assert.That(Rewrite(Tagged(fixture), new TagEdit { Title = "Other", TrackNumber = 4 }), Is.Null);
        Assert.That(Rewrite(Tagged(fixture), new TagEdit { CoverPath = cover, CoverSha256 = _files.ComputeSha256(cover) }), Is.Null);
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    [TestCase("plain.m4a")]
    public void OtherSoundIsNoProof(string fixture)
    {
        var path = Tagged(fixture);
        var before = ContentOf(path)!;
        var bytes = File.ReadAllBytes(path);
        var place = fixture == "plain.m4a" ? bytes.AsSpan().IndexOf("mdat"u8) + 20 : bytes.Length - 20;
        bytes[place] ^= 0x01;
        File.WriteAllBytes(path, bytes);

        // The pages of an Ogg carry a checksum, so a damaged one is not even read.
        Assert.That(RewriteProof.Missing(before, ContentOf(path), new TagEdit(), ContainerSniffer.Sniff(path).Container),
            Is.EqualTo(Path.GetExtension(fixture) is ".ogg" or ".opus" ? "structure" : "sound"));
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    [TestCase("plain.m4a")]
    public void AChangeNobodyAskedForIsNoProof(string fixture)
    {
        var path = Tagged(fixture);
        var before = ContentOf(path);
        var asked = new TagEdit { Title = "Other" };
        var container = ContainerSniffer.Sniff(path).Container;
        void Write(TagEdit edit) => new TagWriter(NullLogger<TagWriter>.Instance, _files).Write(path, edit);

        Write(asked with { Album = "Not asked" });
        Assert.That(RewriteProof.Missing(before, ContentOf(path), asked, container), Is.Not.Null);
        Write(asked with { Album = "Album" });
        Assert.That(RewriteProof.Missing(before, ContentOf(path), asked, container), Is.Null);
        Write(new TagEdit { RemoveCover = true });
        Assert.That(RewriteProof.Missing(before, ContentOf(path), asked, container), Is.EqualTo(TagField.Picture));
    }

    // The tag library writes these frames back with other bytes.
    [TestCase("PRIV", "owner\0\u0001\u0002")]
    [TestCase("UFID", "http://musicbrainz.org\0" + Mbid)]
    public void AFrameTheTagLibraryDamagesIsFound(string frame, string body)
    {
        var path = Path.Combine(_folder, "framed.mp3");
        var bytes = Encoding.Latin1.GetBytes(body);
        byte[] tag = [.. Encoding.ASCII.GetBytes(frame), 0, 0, 0, (byte)bytes.Length, 0, 0, .. bytes, .. new byte[64]];
        File.WriteAllBytes(path, [.. "ID3"u8, 3, 0, 0, 0, 0, (byte)(tag.Length >> 7), (byte)(tag.Length & 127), .. tag, .. File.ReadAllBytes(AudioFiles.Fixture("plain.mp3"))]);

        Assert.That(Rewrite(path, new TagEdit { Title = "Other" }), Is.EqualTo(frame));
    }

    [TestCase("hls-fmp4.m4a")]
    [TestCase("broken-tags.mp3")]
    public void AFileThatIsNotPlainProvesNothing(string fixture)
    {
        var path = AudioFiles.Copy(fixture, Path.Combine(_folder, fixture));
        Assert.That(RewriteProof.Missing(ContentOf(path), ContentOf(path), new TagEdit(), ContainerSniffer.Sniff(path).Container), Is.EqualTo("structure"));
    }
}
