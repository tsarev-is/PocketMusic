using System.Text;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Worker;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios «Чтение тегов», «Теги в cp1251» and «Повреждённые файлы» on the committed fixtures.
/// </summary>
/// <param name="worker">
/// Whether another process reads the files, as on Android.
/// </param>
[TestFixture(false)]
[TestFixture(true)]
[Category("Smoke")]
public sealed class TagReaderTests(bool worker)
{
    private const string Title = "Звезда по имени Солнце";

    private readonly TestLog _log = new();
    private readonly WorkerProcess _process = new();
    private WorkerClient? _client;
    private RemoteFileFacts? _facts;

    [OneTimeSetUp]
    public void StartTheWorker()
    {
        if (worker)
        {
            _client = new WorkerClient(_process, _log, TimeProvider.System);
            _facts = new RemoteFileFacts(_client, new Core.Platform.LocalFileSystem(), _log);
        }
    }

    [OneTimeTearDown]
    public void EndTheWorker()
    {
        _client?.Dispose();
        Assert.That((_process.Starts, _process.WaitForEnd(TimeSpan.FromSeconds(20))), Is.EqualTo((worker ? 1 : 0, true)));
    }

    [TestCase("id3v23-utf16.mp3")]
    [TestCase("id3v24-utf8.mp3")]
    [TestCase("flac.flac")]
    [TestCase("aac.m4a")]
    [TestCase("opus.opus")]
    [TestCase("vorbis.ogg")]
    public void CyrillicInUnicodeTags_IsReadIntact(string fixture)
    {
        var tags = Read(fixture);

        Assert.Multiple(() =>
        {
            Assert.That(tags.Title, Is.EqualTo(Title));
            Assert.That(tags.Artists[0], Is.EqualTo("Кино"));
        });
    }

    [Test]
    public void Id3v23_ReadsEveryField()
    {
        var tags = Read("id3v23-utf16.mp3");

        Assert.Multiple(() =>
        {
            Assert.That(tags.Album, Is.EqualTo(Title));
            Assert.That(tags.AlbumArtist, Is.EqualTo("Кино"));
            Assert.That(tags.TrackNumber, Is.EqualTo(6));
            Assert.That(tags.DiscNumber, Is.EqualTo(1));
            Assert.That(tags.DiscTotal, Is.EqualTo(1));
            Assert.That(tags.Year, Is.EqualTo(1989));
            Assert.That(tags.Date, Is.EqualTo("1989"));
            Assert.That(tags.Genres, Is.EqualTo(new[] { "Рок" }));
            Assert.That(tags.Isrc, Is.EqualTo("SUA018900006"));
            Assert.That(tags.RecordingMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000001"));
            Assert.That(tags.ReleaseMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000002"));
            Assert.That(tags.ReleaseGroupMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000003"));
            Assert.That(tags.ArtistMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000004"));
            Assert.That(tags.RgTrackGain, Is.EqualTo(-7.5).Within(1e-9));
            Assert.That(tags.RgTrackPeak, Is.EqualTo(0.988).Within(1e-9));
            Assert.That(tags.RgAlbumGain, Is.EqualTo(-8.2).Within(1e-9));
            Assert.That(tags.RgAlbumPeak, Is.EqualTo(1.0).Within(1e-9));
            Assert.That(tags.Artwork?.Mime, Is.EqualTo("image/jpeg"));
            Assert.That(tags.Artwork?.Width, Is.EqualTo(32));
            Assert.That(tags.ProblemCode, Is.Null);
        });
    }

    [Test]
    public void Id3v24_ReadsSeveralArtistsDiscsCompilationAndFrontCoverFirst()
    {
        var tags = Read("id3v24-utf8.mp3");
        var red = Sha("cover-red.jpg");

        Assert.Multiple(() =>
        {
            Assert.That(tags.Artists, Is.EqualTo(new[] { "Кино", "Виктор Цой" }));
            Assert.That(tags.DiscNumber, Is.EqualTo(2));
            Assert.That(tags.DiscTotal, Is.EqualTo(2));
            Assert.That(tags.IsCompilation, Is.True);
            Assert.That(tags.Artwork?.Sha256, Is.EqualTo(red), "The front cover wins over a picture listed before it.");
        });
    }

    [Test]
    public void Flac_ReadsMusicBrainzReplayGainAndCover()
    {
        var tags = Read("flac.flac");

        Assert.Multiple(() =>
        {
            Assert.That(tags.RecordingMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000001"));
            Assert.That(tags.ReleaseMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000002"));
            Assert.That(tags.ReleaseGroupMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000003"));
            Assert.That(tags.Isrc, Is.EqualTo("SUA018900001"));
            Assert.That(tags.RgTrackGain, Is.EqualTo(-3.1).Within(1e-9));
            Assert.That(tags.Artwork?.Sha256, Is.EqualTo(Sha("cover-red.jpg")));
            Assert.That(tags.SampleRate, Is.EqualTo(8000));
            Assert.That(tags.BitDepth, Is.EqualTo(16));
            Assert.That(tags.Channels, Is.EqualTo(1));
            Assert.That(tags.DurationMs, Is.EqualTo(500).Within(20));
        });
    }

    [Test]
    public void Mp4_ReadsCompilationReplayGainAndMusicBrainz()
    {
        var tags = Read("aac.m4a");

        Assert.Multiple(() =>
        {
            Assert.That(tags.IsCompilation, Is.True);
            Assert.That(tags.TrackNumber, Is.EqualTo(3));
            Assert.That(tags.RgTrackGain, Is.EqualTo(-6.0).Within(1e-9));
            Assert.That(tags.RecordingMbid, Is.EqualTo("a1b2c3d4-0000-4000-8000-000000000001"));
            Assert.That(tags.Bitrate, Is.GreaterThan(0));
        });
    }

    [Test]
    public void OpusR128_IsConvertedToReplayGainReference()
    {
        var tags = Read("opus.opus");

        Assert.Multiple(() =>
        {
            Assert.That(tags.RgTrackGain, Is.EqualTo(-2560 / 256.0 + 5).Within(1e-9));
            Assert.That(tags.RgAlbumGain, Is.EqualTo(-512 / 256.0 + 5).Within(1e-9));
            Assert.That(tags.SampleRate, Is.EqualTo(48000));
        });
    }

    [Test]
    public void VorbisCompilationFlag_IsRead()
    {
        Assert.That(Read("vorbis.ogg").IsCompilation, Is.True);
    }

    [Test]
    public void WebM_HasTechnicalDataWithoutTags()
    {
        var tags = Read("webm-opus.webm");

        Assert.Multiple(() =>
        {
            Assert.That(tags.Title, Is.Null);
            Assert.That(tags.SampleRate, Is.EqualTo(48000));
            Assert.That(tags.Channels, Is.EqualTo(1));
            Assert.That(tags.DurationMs, Is.EqualTo(1000).Within(50));
        });
    }

    [Test]
    public void DamagedTagBlock_GivesUntaggedSnapshotWithCode()
    {
        var tags = Read("broken-tags.mp3");

        Assert.Multiple(() =>
        {
            Assert.That(tags.Title, Is.Null);
            Assert.That(tags.Artists, Is.Empty);
            Assert.That(tags.ProblemCode, Is.EqualTo(LibraryCodes.TagsUnreadable));
            Assert.That(tags.DurationMs, Is.GreaterThan(0), "The sound is intact.");
            Assert.That(_log.WithCode(LibraryCodes.TagsUnreadable), Is.Not.Empty);
        });
    }

    [Test]
    public void Cp1251InIso88591Frames_IsDecodedToCyrillic()
    {
        var tags = Read("cp1251-id3v23.mp3");

        Assert.Multiple(() =>
        {
            Assert.That(tags.Title, Is.EqualTo("Группа крови"));
            Assert.That(tags.Artists, Is.EqualTo(new[] { "Кино" }));
            Assert.That(tags.Album, Is.EqualTo("Группа крови"));
            Assert.That(tags.Genres, Is.EqualTo(new[] { "Рок" }));
        });
    }

    [Test]
    public void Cp1251InId3v1_IsDecodedToCyrillic()
    {
        var tags = Read("cp1251-id3v1.mp3");

        Assert.Multiple(() =>
        {
            Assert.That(tags.Artists, Is.EqualTo(new[] { "Аквариум" }));
            Assert.That(tags.Title, Is.EqualTo("Город золотой"));
            Assert.That(tags.Album, Is.EqualTo("Десять стрел"));
        });
    }

    [Test]
    public void GenuineLatin1_StaysUnchanged()
    {
        var tags = Read("latin1-id3v23.mp3");

        Assert.Multiple(() =>
        {
            Assert.That(tags.Artists, Is.EqualTo(new[] { "Motörhead" }));
            Assert.That(tags.Album, Is.EqualTo("Café del Mar"));
            Assert.That(tags.Title, Is.EqualTo("Ace of Spades"));
        });
    }

    [Test]
    public void AtlDecodesSingleByteFramesAsLatin1()
    {
        // The decoder restores the field's bytes with the encoding ATL used; this pins that encoding to ISO-8859-1.
        var track = new ATL.Track(AudioFiles.Fixture("cp1251-id3v23.mp3"));
        var v1 = new ATL.Track(AudioFiles.Fixture("cp1251-id3v1.mp3"));

        Assert.Multiple(() =>
        {
            Assert.That(Encoding.Latin1.GetBytes(track.Artist), Is.EqualTo(CodePages().GetBytes("Кино")));
            Assert.That(Encoding.Latin1.GetBytes(v1.Artist), Is.EqualTo(CodePages().GetBytes("Аквариум")));
        });
    }

    [TestCase((byte)4, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF })]
    [TestCase((byte)3, new byte[] { 0x7F, 0xFF, 0xFF, 0xFF })]
    [TestCase((byte)3, new byte[] { 0x00, 0x00, 0x10, 0x00 })]
    public void DamagedExtendedHeader_GivesUntaggedSnapshotWithCode(byte major, byte[] extendedSize)
    {
        var body = new byte[20];
        extendedSize.CopyTo(body, 0);
        var header = new byte[] { (byte)'I', (byte)'D', (byte)'3', major, 0, 0x40, 0, 0, 0, (byte)body.Length };
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-ext-" + Guid.NewGuid().ToString("N") + ".mp3");
        File.WriteAllBytes(path, [.. header, .. body, .. File.ReadAllBytes(AudioFiles.Fixture("plain.mp3"))]);
        try
        {
            var sniff = ContainerSniffer.Sniff(path);
            var tags = Reader().Read(path, sniff);

            Assert.Multiple(() =>
            {
                Assert.That(sniff.Status, Is.EqualTo(SniffStatus.Supported));
                Assert.That(tags.ProblemCode, Is.EqualTo(LibraryCodes.TagsUnreadable));
                Assert.That(tags.Title, Is.Null);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("plain.flac")]
    [TestCase("plain.mp3")]
    [TestCase("plain.m4a")]
    [TestCase("plain.opus")]
    public void FullDateOnJanuaryFirst_KeepsMonthAndDay_YearOnlyStaysYear(string basis)
    {
        var extension = Path.GetExtension(basis);
        var full = Path.Combine(Path.GetTempPath(), "pocketmusic-date-" + Guid.NewGuid().ToString("N") + extension);
        var yearOnly = Path.Combine(Path.GetTempPath(), "pocketmusic-year-" + Guid.NewGuid().ToString("N") + extension);
        try
        {
            AudioFiles.Copy(basis, full);
            var fullTrack = new ATL.Track(full) { Date = new DateTime(2001, 1, 1) };
            Assert.That(fullTrack.Save(), Is.True);
            AudioFiles.Tagged(yearOnly, title: "Song", year: 1988, basis: basis);

            var reader = Reader();
            var fullTags = reader.Read(full, ContainerSniffer.Sniff(full));
            var yearTags = reader.Read(yearOnly, ContainerSniffer.Sniff(yearOnly));

            Assert.Multiple(() =>
            {
                Assert.That(fullTags.Date, Is.EqualTo("2001-01-01"));
                Assert.That(fullTags.Year, Is.EqualTo(2001));
                Assert.That(yearTags.Date, Is.EqualTo("1988"));
                Assert.That(yearTags.Year, Is.EqualTo(1988));
            });
        }
        finally
        {
            File.Delete(full);
            File.Delete(yearOnly);
        }
    }

    private TagReader Reader() => new(_log.For<TagReader>(), new Core.Platform.LocalFileSystem(), _facts);

    private static Encoding CodePages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1251);
    }

    private TagSnapshot Read(string fixture)
    {
        var path = AudioFiles.Fixture(fixture);
        var sniff = ContainerSniffer.Sniff(path);
        Assert.That(sniff.Status, Is.EqualTo(SniffStatus.Supported), fixture);
        return Reader().Read(path, sniff);
    }

    private static string Sha(string fixture)
    {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(AudioFiles.Fixture(fixture))));
    }

    // 255 letters and the byte of the encoding make 256: read the standard way that is 128, where more letters look like a frame.
    [TestCase(199, "")]
    [TestCase(5, "TCOM")]
    public void Id3v24WithPlainFrameSizes_KeepsItsTags(int length, string longFrame)
    {
        // Old iTunes wrote the sizes of version 2.4 frames as plain numbers: they differ from the standard ones above 127 bytes.
        var title = new string('T', length);
        byte[] body = [.. Frame("TIT2", title), .. Frame("TPE1", "Artist"), .. Frame("TALB", "Album"),
            .. longFrame == "" ? [] : Frame(longFrame, new string('T', 255)), .. new byte[32]];
        byte[] header = [.. "ID3"u8, 4, 0, 0, 0, 0, (byte)(body.Length >> 7), (byte)(body.Length & 0x7F)];
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-itunes-" + Guid.NewGuid().ToString("N") + ".mp3");
        File.WriteAllBytes(path, [.. header, .. body, .. File.ReadAllBytes(AudioFiles.Fixture("plain.mp3"))]);
        try
        {
            var tags = Reader().Read(path, ContainerSniffer.Sniff(path));

            Assert.Multiple(() =>
            {
                Assert.That(tags.ProblemCode, Is.Null);
                Assert.That(tags.Title, Is.EqualTo(title));
                Assert.That(tags.Album, Is.EqualTo("Album"));
            });
        }
        finally
        {
            File.Delete(path);
        }

        static byte[] Frame(string id, string text) =>
            [.. System.Text.Encoding.ASCII.GetBytes(id), 0, 0, (byte)((text.Length + 1) >> 8), (byte)(text.Length + 1), 0, 0, 0, .. System.Text.Encoding.ASCII.GetBytes(text)];
    }
}
