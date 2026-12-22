using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios «Поддерживаемые контейнеры» and «Повреждённые файлы» at the level of content sniffing.
/// </summary>
public sealed class ContainerSnifferTests
{
    private readonly List<string> _temporary = [];

    [TearDown]
    public void DeleteTemporaryFiles()
    {
        foreach (var path in _temporary)
        {
            File.Delete(path);
        }

        _temporary.Clear();
    }

    [TestCase("id3v23-utf16.mp3", ContainerKind.Mp3, "mp3")]
    [TestCase("plain.mp3", ContainerKind.Mp3, "mp3")]
    [TestCase("aac.m4a", ContainerKind.Mp4, "aac")]
    [TestCase("flac.flac", ContainerKind.Flac, "flac")]
    [TestCase("opus.opus", ContainerKind.Ogg, "opus")]
    [TestCase("vorbis.ogg", ContainerKind.Ogg, "vorbis")]
    [TestCase("webm-opus.webm", ContainerKind.WebM, "opus")]
    [TestCase("broken-tags.mp3", ContainerKind.Mp3, "mp3")]
    public void SupportedFormats_AreRecognised(string fixture, ContainerKind container, string codec)
    {
        var result = ContainerSniffer.Sniff(AudioFiles.Fixture(fixture));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SniffStatus.Supported));
            Assert.That(result.Container, Is.EqualTo(container));
            Assert.That(result.Codec, Is.EqualTo(codec));
        });
    }

    [Test]
    public void FlacNamedMp3_IsFlac()
    {
        var result = ContainerSniffer.Sniff(AudioFiles.Fixture("flac-as.mp3"));

        Assert.That((result.Status, result.Container), Is.EqualTo((SniffStatus.Supported, (ContainerKind?)ContainerKind.Flac)));
    }

    [TestCase("alac.m4a", "ALAC")]
    [TestCase("pcm.wav", "WAV")]
    [TestCase("ogg-flac.oga", "Ogg FLAC")]
    [TestCase("audio.wma", "WMA")]
    public void UnsupportedFormats_AreRejectedWithReason(string fixture, string format)
    {
        var result = ContainerSniffer.Sniff(AudioFiles.Fixture(fixture));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SniffStatus.Unsupported));
            Assert.That(result.Reason, Does.StartWith("формат не поддерживается").And.Contain(format));
        });
    }

    [Test]
    public void TruncatedFile_IsUnreadable()
    {
        var result = ContainerSniffer.Sniff(AudioFiles.Fixture("truncated.mp3"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SniffStatus.Unreadable));
            Assert.That(result.Reason, Does.StartWith("файл не читается"));
        });
    }

    [Test]
    public void Mp3FrameCutBeforeItsEnd_IsNotAccepted()
    {
        var plain = File.ReadAllBytes(AudioFiles.Fixture("plain.mp3"));
        var path = Temp(".mp3", plain[..100]);

        Assert.That(ContainerSniffer.Sniff(path).Status, Is.EqualTo(SniffStatus.Unreadable));
    }

    [TestCase(0x6B, 2, "MP3 in MP4")]
    [TestCase(0x40, 34, "MPEG-4 audio object type 34 (MPEG-1 Layer 3)")]
    [TestCase(0x40, 36, "MPEG-4 audio object type 36 (ALS)")]
    public void Mp4aThatIsNotAac_IsRejected(int objectTypeIndication, int audioObjectType, string what)
    {
        var bytes = File.ReadAllBytes(AudioFiles.Fixture("aac.m4a"));
        PatchEsds(bytes, objectTypeIndication, audioObjectType);
        var result = ContainerSniffer.Sniff(Temp(".m4a", bytes));

        Assert.That(result.Status, Is.EqualTo(SniffStatus.Unsupported), what);
    }

    [Test]
    public void Mp4aWithAacLowComplexity_IsAccepted()
    {
        var bytes = File.ReadAllBytes(AudioFiles.Fixture("aac.m4a"));
        PatchEsds(bytes, 0x40, 2);

        Assert.That(ContainerSniffer.Sniff(Temp(".m4a", bytes)).Codec, Is.EqualTo("aac"));
    }

    private static void PatchEsds(byte[] bytes, int objectTypeIndication, int audioObjectType)
    {
        var esds = bytes.AsSpan().IndexOf("esds"u8);
        Assert.That(esds, Is.GreaterThan(0), "aac.m4a has an esds box.");
        var decoderConfig = bytes.AsSpan(esds).IndexOf((byte)0x04) + esds;
        var p = decoderConfig + 1;
        while ((bytes[p] & 0x80) != 0)
        {
            p++;
        }

        p++;
        bytes[p] = (byte)objectTypeIndication;
        var specific = p + 13;
        Assert.That(bytes[specific], Is.EqualTo(0x05), "DecoderSpecificInfo follows DecoderConfigDescriptor.");
        p = specific + 1;
        while ((bytes[p] & 0x80) != 0)
        {
            p++;
        }

        p++;
        if (audioObjectType < 31)
        {
            bytes[p] = (byte)(audioObjectType << 3 | (bytes[p] & 0x07));
        }
        else
        {
            var extended = audioObjectType - 32;
            bytes[p] = (byte)(31 << 3 | extended >> 3);
            bytes[p + 1] = (byte)((extended & 0x07) << 5 | (bytes[p + 1] & 0x1F));
        }
    }

    private string Temp(string extension, byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-sniff-" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllBytes(path, content);
        _temporary.Add(path);
        return path;
    }

    [TestCase("cover-red.jpg")]
    [TestCase("cover-blue.png")]
    public void Images_AreNotAudio(string fixture)
    {
        Assert.That(ContainerSniffer.Sniff(AudioFiles.Fixture(fixture)).Status, Is.EqualTo(SniffStatus.NotAudio));
    }

    [Test]
    public void WebM_ReportsSampleRateAndChannelsFromTheContainer()
    {
        var result = ContainerSniffer.Sniff(AudioFiles.Fixture("webm-opus.webm"));

        Assert.Multiple(() =>
        {
            Assert.That(result.SampleRate, Is.EqualTo(48000));
            Assert.That(result.Channels, Is.EqualTo(1));
        });
    }

    [Test]
    public void TextAndEmptyFiles_AreUnreadable()
    {
        using var text = new MemoryStream("just some text, not audio"u8.ToArray());
        using var empty = new MemoryStream();

        Assert.Multiple(() =>
        {
            Assert.That(ContainerSniffer.Sniff(text).Status, Is.EqualTo(SniffStatus.Unreadable));
            Assert.That(ContainerSniffer.Sniff(empty).Status, Is.EqualTo(SniffStatus.Unreadable));
        });
    }

    [Test]
    public void Mp4BoxWithAnImpossibleLength_IsRejectedWithoutAnException()
    {
        byte[] bytes =
        [
            0, 0, 0, 16, .. "ftypM4A "u8, 0, 0, 0, 0,
            0, 0, 0, 1, .. "moov"u8, 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0,
            .. new byte[64],
        ];

        Assert.That(ContainerSniffer.Sniff(new MemoryStream(bytes)).Status, Is.Not.EqualTo(SniffStatus.Supported));
    }

    [TestCase(true, new byte[] { 0, 0, 0, 1, 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0 })]
    [TestCase(false, new byte[] { 0, 0, 0, 1, 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0 })]
    [TestCase(false, new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 8 }, Description = "Shorter than its own long header.")]
    [TestCase(false, new byte[] { 0, 0, 0, 4 }, Description = "Shorter than its own header.")]
    public void Mp4BoxWithAnImpossibleLength_RejectsTheFileWhereverItStands(bool before, byte[] length)
    {
        byte[] song = File.ReadAllBytes(AudioFiles.Fixture("aac.m4a"));
        byte[] box = [.. length[..4], .. "free"u8, .. length[4..]];
        var first = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(song);
        byte[] bytes = before ? [.. song[..first], .. box, .. song[first..]] : [.. song, .. box];

        Assert.That(ContainerSniffer.Sniff(new MemoryStream(bytes)).Status, Is.EqualTo(SniffStatus.Unreadable));
    }

    [Test]
    public void Mp4FollowedByATagOfAnotherFormat_IsStillTaken()
    {
        byte[] bytes = [.. File.ReadAllBytes(AudioFiles.Fixture("aac.m4a")), .. "TAG"u8, .. new byte[125]];

        Assert.That(ContainerSniffer.Sniff(new MemoryStream(bytes)).Status, Is.EqualTo(SniffStatus.Supported));
    }

    [TestCase("plain.mp3", ContainerKind.Mp3)]
    [TestCase("plain.flac", ContainerKind.Flac)]
    public void SeveralTagsInFrontOfTheAudio_AreSkipped(string fixture, ContainerKind container)
    {
        // Two taggers one after the other; the second tag is larger than the window searched for the first frame.
        byte[] small = [.. "ID3"u8, 3, 0, 0, 0, 0, 0, 20, .. new byte[20]];
        byte[] large = [.. "ID3"u8, 3, 0, 0, 0, 8, 0, 0, .. new byte[8 << 14]];
        byte[] bytes = [.. small, .. large, .. File.ReadAllBytes(AudioFiles.Fixture(fixture))];

        var result = ContainerSniffer.Sniff(new MemoryStream(bytes));

        Assert.That((result.Status, result.Container), Is.EqualTo((SniffStatus.Supported, (ContainerKind?)container)));
    }
}
