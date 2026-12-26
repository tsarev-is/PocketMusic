using ATL;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Worker;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Lyrics embedded in the tags of every container the app plays: unsynchronized and synchronized fields, LRC kept in a plain field,
/// and an LRC that cannot be read.
/// </summary>
/// <param name="worker">
/// Whether another process reads the files, as on Android.
/// </param>
[TestFixture(false)]
[TestFixture(true)]
public sealed class LyricsTagReaderTests(bool worker)
{
    private const string Lrc = "[00:01.00]Раз\n[00:03.50]Два\n[01:02.25]Три";

    private string _folder = null!;
    private LyricsTagReader _reader = null!;
    private readonly WorkerProcess _process = new();
    private WorkerClient? _client;
    private RemoteFileFacts? _facts;

    [OneTimeSetUp]
    public void StartTheWorker()
    {
        if (worker)
        {
            _client = new WorkerClient(_process, NullLoggerFactory.Instance, TimeProvider.System);
            _facts = new RemoteFileFacts(_client, new PocketMusic.Core.Platform.LocalFileSystem(), NullLoggerFactory.Instance);
        }
    }

    [OneTimeTearDown]
    public void EndTheWorker()
    {
        _client?.Dispose();
        Assert.That((_process.Starts, _process.WaitForEnd(TimeSpan.FromSeconds(20))), Is.EqualTo((worker ? 1 : 0, true)));
    }

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pocketmusic-lyrics-tags-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _reader = new LyricsTagReader(NullLogger<LyricsTagReader>.Instance, new PocketMusic.Core.Platform.LocalFileSystem(), _facts);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_folder, true);
    }

    [TestCase("plain.mp3", ".mp3")]
    [TestCase("plain.flac", ".flac")]
    [TestCase("plain.ogg", ".ogg")]
    [TestCase("plain.m4a", ".m4a")]
    public void PlainLyrics_AreReadFromEveryContainer(string basis, string extension)
    {
        var path = AudioFiles.Tagged(Path.Combine(_folder, "song" + extension), title: "Песня", artist: "A", basis: basis);
        Write(path, new LyricsInfo { UnsynchronizedLyrics = "Первая строка\nВторая строка", LanguageCode = "rus" });

        var read = _reader.TryRead(path);

        Assert.Multiple(() =>
        {
            Assert.That(read.Readable, Is.True);
            Assert.That(read.Lyrics, Is.Not.Null);
            Assert.That(read.Lyrics!.IsSynced, Is.False);
            Assert.That(read.Lyrics.Plain!.ReplaceLineEndings("\n"), Is.EqualTo("Первая строка\nВторая строка"));
        });
    }

    [TestCase("plain.mp3", ".mp3")]
    [TestCase("plain.flac", ".flac")]
    [TestCase("plain.ogg", ".ogg")]
    [TestCase("plain.m4a", ".m4a")]
    public void LrcInAPlainField_IsSynchronized(string basis, string extension)
    {
        var path = AudioFiles.Tagged(Path.Combine(_folder, "song" + extension), title: "Песня", artist: "A", basis: basis);
        Write(path, new LyricsInfo { UnsynchronizedLyrics = Lrc, LanguageCode = "rus" });

        var lyrics = _reader.Read(path);

        Assert.That(lyrics, Is.Not.Null);
        Assert.That(lyrics!.IsSynced, Is.True, "the time marks [mm:ss.xx] make it synchronized");
        Assert.That(LrcParser.Parse(lyrics.SyncedLrc).Select(l => (l.Time.TotalMilliseconds, l.Text)),
            Is.EqualTo(new[] { (1000d, "Раз"), (3500d, "Два"), (62250d, "Три") }));
    }

    [Test]
    public void Mp3WithSylt_IsSynchronized()
    {
        var path = AudioFiles.Tagged(Path.Combine(_folder, "sylt.mp3"), title: "Песня", artist: "A");
        var info = new LyricsInfo { ContentType = LyricsInfo.LyricsType.LYRICS, LanguageCode = "rus" };
        info.SynchronizedLyrics.Add(new LyricsInfo.LyricsPhrase(1000, "Раз"));
        info.SynchronizedLyrics.Add(new LyricsInfo.LyricsPhrase(3500, "Два"));
        Write(path, info);

        var lyrics = _reader.Read(path);

        Assert.That(lyrics, Is.Not.Null);
        Assert.That(lyrics!.IsSynced, Is.True);
        Assert.That(LrcParser.Parse(lyrics.SyncedLrc).Select(l => (l.Time.TotalMilliseconds, l.Text)), Is.EqualTo(new[] { (1000d, "Раз"), (3500d, "Два") }));
    }

    [Test]
    public void ByteOrderMarksOfAUtf16Sylt_AreDropped()
    {
        // ATL hands each phrase of a UTF-16 SYLT after the first over with the byte order mark in front.
        var path = AudioFiles.Tagged(Path.Combine(_folder, "sylt-bom.mp3"), title: "Песня", artist: "A");
        var info = new LyricsInfo { ContentType = LyricsInfo.LyricsType.LYRICS, LanguageCode = "rus" };
        info.SynchronizedLyrics.Add(new LyricsInfo.LyricsPhrase(1000, "Раз"));
        info.SynchronizedLyrics.Add(new LyricsInfo.LyricsPhrase(3500, "\uFEFFДва"));
        info.SynchronizedLyrics.Add(new LyricsInfo.LyricsPhrase(5000, "\uFEFF\uFEFFТри"));
        Write(path, info);

        var lyrics = _reader.Read(path);

        Assert.That(lyrics?.SyncedLrc?.IndexOf('\uFEFF'), Is.EqualTo(-1), "an ordinal look: a cultural one ignores the mark");
        Assert.That(LrcParser.Parse(lyrics!.SyncedLrc).Select(l => l.Text), Is.EqualTo(new[] { "Раз", "Два", "Три" }));
    }

    [Test]
    public void ByteOrderMarksAlreadyStored_AreNotShown()
    {
        // Lyrics stored before the tag reader dropped the marks: the lines of the screen, the search and «Поделиться» have none.
        var synced = LyricsLines.From(new LyricsText(null, "[00:01.00]Раз\n\uFEFF[00:02.00]Два\n[00:03.00]\uFEFFТри"));
        var plain = LyricsLines.From(new LyricsText("Раз\n\uFEFFДва", null));

        Assert.That(synced.Select(l => l.Text), Is.EqualTo(new[] { "Раз", "Два", "Три" }));
        Assert.That(plain.Select(l => l.Text), Is.EqualTo(new[] { "Раз", "Два" }));
    }

    [TestCase("[ti:Песня]\n[ar:Группа]\nПервая строка\nВторая строка")]
    [TestCase("[xx:yy.zz]Первая строка\n[aa:bb]Вторая строка")]
    [TestCase("[00:01.00 Первая строка\nВторая строка")]
    public void AnLrcWithoutOneReadableTimeMark_IsPlainText_NotLost(string text)
    {
        var path = AudioFiles.Tagged(Path.Combine(_folder, "broken.mp3"), title: "Песня", artist: "A");
        Write(path, new LyricsInfo { UnsynchronizedLyrics = text, LanguageCode = "rus" });

        var lyrics = _reader.Read(path);

        Assert.That(lyrics, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(lyrics!.IsSynced, Is.False);
            Assert.That(lyrics.Plain, Does.Contain("Первая строка").And.Contain("Вторая строка"));
            Assert.That(LyricsLines.From(lyrics).Select(l => l.Time), Is.All.Null);
        });
    }

    [TestCase("plain.mp3", ".mp3")]
    [TestCase("plain.flac", ".flac")]
    [TestCase("plain.ogg", ".ogg")]
    [TestCase("plain.opus", ".opus")]
    [TestCase("plain.m4a", ".m4a")]
    public void ABrokenLrcTheTagLibraryDrops_IsReadFromTheFieldAsItIsWritten_InEveryContainer(string basis, string extension)
    {
        // The tag library takes this text for an LRC, reads no line out of it and hands over nothing; the field itself is read.
        const string Broken = "[00:01.00 Первая строка\nВторая строка";
        var path = AudioFiles.Tagged(Path.Combine(_folder, "broken" + extension), title: "Песня", artist: "A", basis: basis);
        Write(path, new LyricsInfo { UnsynchronizedLyrics = Broken, LanguageCode = "rus" });
        Assert.That(new Track(path).Lyrics.All(l => string.IsNullOrEmpty(l.UnsynchronizedLyrics) && l.SynchronizedLyrics.Count == 0), Is.True,
            "the case this test is about: the tag library gives nothing");

        var lyrics = _reader.Read(path);

        Assert.That(lyrics, Is.Not.Null, "the text is not lost");
        Assert.Multiple(() =>
        {
            Assert.That(lyrics!.IsSynced, Is.False);
            Assert.That(lyrics.Plain?.ReplaceLineEndings("\n"), Is.EqualTo(Broken));
        });
    }

    [TestCase("plain.mp3", ".mp3")]
    [TestCase("plain.flac", ".flac")]
    [TestCase("plain.ogg", ".ogg")]
    [TestCase("plain.opus", ".opus")]
    [TestCase("plain.m4a", ".m4a")]
    public void TheFieldAsItIsWritten_IsReadFromEveryContainer(string basis, string extension)
    {
        var path = AudioFiles.Tagged(Path.Combine(_folder, "raw" + extension), title: "Песня", artist: "A", basis: basis);
        Write(path, new LyricsInfo { UnsynchronizedLyrics = "Первая строка\nВторая строка", LanguageCode = "rus" });
        using var stream = File.OpenRead(path);

        var raw = RawLyricsReader.Read(stream, PocketMusic.Core.Library.Tags.ContainerSniffer.Sniff(path).Container);

        Assert.That(raw?.ReplaceLineEndings("\n"), Is.EqualTo("Первая строка\nВторая строка"));
    }

    [Test]
    public void ADamagedStructure_GivesNoField_AndNoError()
    {
        var path = Path.Combine(_folder, "cut.flac");
        File.WriteAllBytes(path, [.. "fLaC"u8, 0x04, 0x00, 0x10, 0x00, 1, 2, 3]);
        using var stream = File.OpenRead(path);

        Assert.That(RawLyricsReader.Read(stream, PocketMusic.Core.Library.Tags.ContainerKind.Flac), Is.Null);
        Assert.That(RawLyricsReader.Read(new MemoryStream([1, 2, 3]), PocketMusic.Core.Library.Tags.ContainerKind.Mp4), Is.Null);
        Assert.That(RawLyricsReader.Read(new MemoryStream("OggS"u8.ToArray()), PocketMusic.Core.Library.Tags.ContainerKind.Ogg), Is.Null);
    }

    [Test]
    public void AFileWithoutLyrics_AndAFileThatCannotBeRead_AreToldApart()
    {
        var silent = AudioFiles.Tagged(Path.Combine(_folder, "silent.mp3"), title: "Песня", artist: "A");

        Assert.Multiple(() =>
        {
            Assert.That(_reader.TryRead(silent), Is.EqualTo(LyricsRead.None));
            Assert.That(_reader.TryRead(Path.Combine(_folder, "missing.mp3")).Readable, Is.False);
        });
    }

    private static void Write(string path, LyricsInfo lyrics)
    {
        var track = new Track(path);
        track.Lyrics = [lyrics];
        Assert.That(track.Save(), Is.True);
    }
}
