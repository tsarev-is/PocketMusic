using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Import;

public sealed class ImportTypeTests
{
    private string _folder = null!;
    private ImportTypeDetector _detector = null!;

    [SetUp]
    public void Create()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pocketmusic-type-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _detector = new ImportTypeDetector(new TagReader(NullLogger<TagReader>.Instance, new Core.Platform.LocalFileSystem()), NullLogger<ImportTypeDetector>.Instance);
    }

    [TearDown]
    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    private string Copy(string fixture, string? asName = null)
    {
        return AudioFiles.Copy(fixture, Path.Combine(_folder, asName ?? fixture));
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.m4a")]
    [TestCase("aac.m4a")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("vorbis.ogg")]
    [TestCase("plain.opus")]
    [TestCase("opus.opus")]
    [TestCase("webm-opus.webm")]
    [TestCase("id3v24-utf8.mp3")]
    [TestCase("cp1251-id3v1.mp3")]
    public void Detect_SupportedContainer_IsAudio(string fixture)
    {
        var type = _detector.Detect(Copy(fixture));

        Assert.Multiple(() =>
        {
            Assert.That(type.Kind, Is.EqualTo(ImportKind.Audio));
            Assert.That(type.Reason, Is.Null);
        });
    }

    [TestCase("audio.wma")]
    [TestCase("pcm.wav")]
    [TestCase("alac.m4a")]
    [TestCase("ogg-flac.oga")]
    public void Detect_RecognisedButNotAccepted_IsUnsupportedFormat(string fixture)
    {
        var type = _detector.Detect(Copy(fixture));

        Assert.Multiple(() =>
        {
            Assert.That(type.Kind, Is.EqualTo(ImportKind.Other));
            Assert.That(type.Reason, Is.EqualTo(ImportReasons.UnsupportedFormat));
        });
    }

    [Test]
    public void Detect_TruncatedMp3_IsUnreadable()
    {
        Assert.That(_detector.Detect(Copy("truncated.mp3")).Reason, Is.EqualTo(ImportReasons.Unreadable));
    }

    [Test]
    public void Detect_Mp3WithABinExtension_IsRecognisedByContent()
    {
        Assert.That(_detector.Detect(Copy("plain.mp3", "document.bin")).Kind, Is.EqualTo(ImportKind.Audio));
    }

    [Test]
    public void Detect_FlacInsideAnMp3Name_IsAudioByContent()
    {
        Assert.That(_detector.Detect(Copy("flac-as.mp3")).Kind, Is.EqualTo(ImportKind.Audio));
    }

    [Test]
    public void Detect_Zip_ByItsSignatureNotItsName()
    {
        var path = Path.Combine(_folder, "album.dat");
        File.WriteAllBytes(path, ZipBuilder.Create(("a.txt", "x"u8.ToArray())));

        Assert.That(_detector.Detect(path).Kind, Is.EqualTo(ImportKind.Zip));
    }

    [Test]
    public void Detect_Images_JpegPngWebp()
    {
        var webp = Path.Combine(_folder, "c.webp");
        File.WriteAllBytes(webp, "RIFF\0\0\0\0WEBPVP8 "u8.ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(_detector.Detect(Copy("cover-red.jpg")), Is.EqualTo(new ImportType(ImportKind.Image, null, ".jpg")));
            Assert.That(_detector.Detect(Copy("cover-blue.png")), Is.EqualTo(new ImportType(ImportKind.Image, null, ".png")));
            Assert.That(_detector.Detect(webp).Kind, Is.EqualTo(ImportKind.Image));
            Assert.That(_detector.Detect(webp).ImageExtension, Is.Null, "recognised, but the library shows only JPEG and PNG covers");
        });
    }

    [Test]
    public void Detect_ArbitraryBytes_AreNotAudio()
    {
        var path = Path.Combine(_folder, "noise.mp3");
        File.WriteAllBytes(path, Enumerable.Range(0, 4096).Select(i => (byte)(i * 31 % 251)).ToArray());

        Assert.That(_detector.Detect(path).IsUsable, Is.False);
    }

    [Test]
    public void Detect_MissingFile_IsUnreadable()
    {
        Assert.That(_detector.Detect(Path.Combine(_folder, "nothing.mp3")).Reason, Is.EqualTo(ImportReasons.Unreadable));
    }
}
