using ATL;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Lyrics;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// Lyrics from the tags: the background pass, the probe by modification time, the button «Текст».
/// </summary>
public sealed class LyricsIndexerTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create()
    {
        _library = await TempLibrary.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _library.DisposeAsync();
    }

    [Test]
    public async Task Mp3WithUslt_FlacWithLrc_AndAFileWithoutLyrics()
    {
        var mp3 = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Первая", artist: "A", album: "A", trackNo: 1);
        WriteLyrics(mp3, "Первая строка\nВторая строка");
        var flac = AudioFiles.Tagged(_library.Lib("A", "02.flac"), title: "Вторая", artist: "A", album: "A", trackNo: 2, basis: "plain.flac");
        WriteLyrics(flac, "[00:01.00]Раз\n[00:03.50]Два");
        AudioFiles.Tagged(_library.Lib("A", "03.mp3"), title: "Третья", artist: "A", album: "A", trackNo: 3);
        await _library.ScanAsync();
        Assert.That(_library.Count("SELECT count(*) FROM lyrics"), Is.EqualTo(2), "the scan stores the lyrics of the tags with the files");

        // The files as an earlier version indexed them: no lyrics stored and no probe. The background pass reads them.
        await _library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM lyrics; DELETE FROM lyrics_probe;"));
        var repository = new LyricsRepository(_library.Database);
        using var indexer = new LyricsIndexer(_library.Writer, new PocketMusic.Core.Library.LibraryEvents(), new LyricsTagReader(NullLogger<LyricsTagReader>.Instance, new Core.Platform.LocalFileSystem()),
            repository, _library.Time, NullLogger<LyricsIndexer>.Instance);
        var notified = 0;
        repository.Changed += (_, _) => notified++;
        await indexer.RunAsync();
        var firstRead = indexer.FilesRead;
        await indexer.RunAsync();

        var tracks = _library.Read(c => c.Query("SELECT t.id FROM track t ORDER BY t.id", r => r.GetInt64(0)));
        var texts = new List<LyricsText?>();
        foreach (var id in tracks)
        {
            texts.Add(await repository.GetAsync(id));
        }

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT count(*) FROM lyrics"), Is.EqualTo(2), "only the first two files carry lyrics");
            Assert.That(texts.Count(text => text is { Exists: true }), Is.EqualTo(2));
            Assert.That(texts.Count(text => text is { IsSynced: true }), Is.EqualTo(1), "the LRC in the Vorbis comment is synced");
            Assert.That(texts.Any(text => text?.Plain?.Contains("Вторая строка") == true), Is.True);
            Assert.That(firstRead, Is.EqualTo(3));
            Assert.That(indexer.FilesRead, Is.EqualTo(3), "a second pass without a new modification time reads no file");
            Assert.That(notified, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AFileThatCannotBeRead_KeepsItsLyrics_ButARemovedTagTakesThemAway()
    {
        var mp3 = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Первая", artist: "A", album: "A", trackNo: 1);
        WriteLyrics(mp3, "Первая строка");
        await _library.ScanAsync();
        var repository = new LyricsRepository(_library.Database);
        using var indexer = new LyricsIndexer(_library.Writer, new PocketMusic.Core.Library.LibraryEvents(),
            new LyricsTagReader(NullLogger<LyricsTagReader>.Instance, new Core.Platform.LocalFileSystem()), repository, _library.Time, NullLogger<LyricsIndexer>.Instance);
        await indexer.RunAsync();
        Assert.That(_library.Count("SELECT count(*) FROM lyrics"), Is.EqualTo(1));
        var original = await File.ReadAllBytesAsync(mp3);

        // The file changed and cannot be read now (cut short): the lyrics stay, and it is read again on the next pass.
        await File.WriteAllBytesAsync(mp3, [1, 2, 3]);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET mtime = mtime + 1"));
        await indexer.RunAsync();
        Assert.That(_library.Count("SELECT count(*) FROM lyrics"), Is.EqualTo(1), "a read failure is not an empty tag");
        var read = indexer.FilesRead;
        await indexer.RunAsync();
        Assert.That(indexer.FilesRead, Is.EqualTo(read + 1), "the file is tried again");

        // Readable again, without the tag: the lyrics go.
        await File.WriteAllBytesAsync(mp3, original);
        var track = new Track(mp3);
        track.Lyrics = [];
        Assert.That(track.Save(), Is.True);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET mtime = mtime + 1"));
        await indexer.RunAsync();
        Assert.That(_library.Count("SELECT count(*) FROM lyrics"), Is.Zero);
    }

    [Test]
    public async Task TrackDetails_OfAMissingFile_ComeFromItsCatalogueRecord()
    {
        AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Первая", artist: "A", album: "A", trackNo: 1);
        await _library.ScanAsync();
        var queries = new PocketMusic.Core.Library.ShellQueries(_library.Database);
        var trackId = _library.Read(c => c.Query("SELECT id FROM track", r => r.GetInt64(0))).Single();

        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state = 'missing'"));
        var details = await queries.GetTrackDetailsAsync(trackId);

        Assert.That(details?.Path, Does.EndWith("01.mp3"), "«Подробнее» of a missing file still names it");
    }

    private static void WriteLyrics(string path, string text)
    {
        var track = new Track(path);
        track.Lyrics = [new LyricsInfo { UnsynchronizedLyrics = text, LanguageCode = "rus" }];
        Assert.That(track.Save(), Is.True);
    }
}
