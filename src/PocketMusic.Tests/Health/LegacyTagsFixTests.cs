using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Теги в старой кодировке» and «Исправить теги» on the cp1251 fixtures of the library foundation.
/// </summary>
public sealed class LegacyTagsFixTests
{
    private TempLibrary _library = null!;
    private FakePlaying _playing = null!;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _playing = new FakePlaying();
    }

    [TearDown]
    public async Task TearDown() => await _library.DisposeAsync();

    private LegacyTagsFix Fix(LocalFileSystem? files = null) => new(_library.Writer, files ?? new LocalFileSystem(), _library.Tags,
        new TagWriter(NullLogger<TagWriter>.Instance, new LocalFileSystem()),
        new AppDirectories(Path.Combine(_library.Root, "files"), Path.Combine(_library.Root, "no-backup")), _library.Storage, _playing,
        _library.MediaIndex, _library.Events, _library.Time, NullLogger<LegacyTagsFix>.Instance, _library.ScanGate);

    private async Task<(long FileId, string Path)> AddAsync(string fixture)
    {
        var path = _library.Lib("Artist", "Album", fixture);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(AudioFiles.Fixture(fixture), path);
        await _library.ScanAsync();
        return (_library.Read(c => c.Scalar<long>("SELECT id FROM file WHERE path = @p", ("@p", path))), path);
    }

    private IReadOnlyList<HealthItem> Items() => _library.Read(c => HealthQueries.Items(c, HealthCategory.LegacyTags));

    private static string Audio(string path)
    {
        using var stream = File.OpenRead(path);
        return Mp3Audio.Digest(stream);
    }

    [TestCase("cp1251-id3v23.mp3", "Группа крови", "Кино")]
    [TestCase("cp1251-id3v1.mp3", "Город золотой", "Аквариум")]
    public async Task TheFixWritesTheTagsInUnicode_KeepsTheAudio_AndUndoGivesTheBytesBack(string fixture, string title, string artist)
    {
        var (fileId, path) = await AddAsync(fixture);
        var original = await File.ReadAllBytesAsync(path);
        var audio = Audio(path);
        Assert.That(Items().Select(item => item.FileId), Is.EqualTo(new long?[] { fileId }), "the file is in «Теги в старой кодировке»");

        var result = await Fix().FixAsync([fileId]);

        var raw = new ATL.Track(path);
        var tags = _library.Tags.Read(path, _library.Tags.Sniff(path));
        await Assert.MultipleAsync(async () =>
        {
            Assert.That((result.Fixed, result.Failed), Is.EqualTo((1, 0)));
            Assert.That(raw.Title, Is.EqualTo(title), "the tag library reads the title as it is, without the decoder");
            Assert.That(raw.Artist, Is.EqualTo(artist));
            Assert.That(tags.LegacyEncoding, Is.False);
            Assert.That(tags.Title, Is.EqualTo(title));
            Assert.That(Audio(path), Is.EqualTo(audio), "the audio is the same byte for byte");
            Assert.That(await File.ReadAllBytesAsync(path), Is.Not.EqualTo(original));
            Assert.That(Items(), Is.Empty, "the file left the category");
            Assert.That(_library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", fileId))),
                Is.EqualTo(new LocalFileSystem().ComputeSha256(path)), "the index has the new bytes");
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1), "the same track");
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }), "no temporary copy is left");
        });

        await result.Undo.UndoAsync();

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original), "the tags are back byte for byte");
            Assert.That(Items().Select(item => item.FileId), Is.EqualTo(new long?[] { fileId }));
            Assert.That(_library.Count("SELECT count(*) FROM legacy_tags_fix"), Is.Zero);
            Assert.That(Directory.GetFiles(Path.Combine(_library.Root, "no-backup", "legacy-tags")), Is.Empty, "the saved copy is gone");
        });
    }

    [Test]
    public async Task GenuineLatin1AndUnicodeTags_AreNotInTheCategory()
    {
        await AddAsync("latin1-id3v23.mp3");
        await AddAsync("id3v24-utf8.mp3");

        Assert.That(Items(), Is.Empty);
    }

    [Test]
    public async Task ThePlayingTrack_IsLeftAsItWas()
    {
        var (fileId, path) = await AddAsync("cp1251-id3v23.mp3");
        var original = await File.ReadAllBytesAsync(path);
        _playing.Play(Items().Single().TrackId!.Value);

        var result = await Fix().FixAsync([fileId]);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That((result.Fixed, result.Failed), Is.EqualTo((0, 1)));
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original));
            Assert.That(Items(), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task UndoAfterTheFileChanged_LeavesTheNewFileAlone()
    {
        var (fileId, path) = await AddAsync("cp1251-id3v23.mp3");
        var result = await Fix().FixAsync([fileId]);
        var track = new ATL.Track(path) { Title = "Changed later" };
        track.Save();
        var changed = await File.ReadAllBytesAsync(path);

        await result.Undo.UndoAsync();

        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(changed));
    }

    [Test]
    public async Task AFailureBeforeTheReplacement_LeavesTheFileAndNoCopy()
    {
        var (fileId, path) = await AddAsync("cp1251-id3v23.mp3");
        var original = await File.ReadAllBytesAsync(path);

        var result = await Fix(new ReplaceFailing { Before = new IOException("refused") }).FixAsync([fileId]);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That((result.Fixed, result.Failed), Is.EqualTo((0, 1)));
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original));
            Assert.That(Items(), Has.Count.EqualTo(1));
            AssertNoCopies(path);
        });
    }

    [Test]
    public async Task AFailureAfterTheReplacement_IsAFix_AndKeepsUndo()
    {
        var (fileId, path) = await AddAsync("cp1251-id3v23.mp3");
        var original = await File.ReadAllBytesAsync(path);

        var result = await Fix(new ReplaceFailing { After = new IOException("lost the answer") }).FixAsync([fileId]);

        Assert.Multiple(() =>
        {
            Assert.That((result.Fixed, result.Failed), Is.EqualTo((1, 0)), "the file has the new tags");
            Assert.That(Items(), Is.Empty, "the index has them too");
            Assert.That(_library.Read(c => c.Scalar<string>("SELECT state FROM legacy_tags_fix")), Is.EqualTo("done"));
        });

        await result.Undo.UndoAsync();
        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original), "the copy before the write was kept");
    }

    [Test]
    public async Task AKillBeforeTheReplacement_IsSettledAtTheNextStart()
    {
        var (fileId, path) = await AddAsync("cp1251-id3v23.mp3");
        var original = await File.ReadAllBytesAsync(path);
        Assert.ThrowsAsync<DataSafety.SimulatedCrash>(() => Fix(new ReplaceFailing { Before = new DataSafety.SimulatedCrash("replace") }).FixAsync([fileId]));
        Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".pocketmusic.tags")), Is.True,
            "the killed process left the hidden copy");

        await Fix().RecoverAsync();

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original));
            Assert.That(Items(), Has.Count.EqualTo(1));
            AssertNoCopies(path);
        });
    }

    [Test]
    public async Task AKillAfterTheReplacement_IsIndexedAtTheNextStart_AndKeepsUndo()
    {
        var (fileId, path) = await AddAsync("cp1251-id3v23.mp3");
        var original = await File.ReadAllBytesAsync(path);
        Assert.ThrowsAsync<DataSafety.SimulatedCrash>(() => Fix(new ReplaceFailing { After = new DataSafety.SimulatedCrash("replace") }).FixAsync([fileId]));
        Assert.That(Items(), Has.Count.EqualTo(1), "the index has not heard of the new tags yet");

        var fix = Fix();
        await fix.RecoverAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Items(), Is.Empty);
            Assert.That(_library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", fileId))),
                Is.EqualTo(new LocalFileSystem().ComputeSha256(path)));
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }), "no hidden copy is left");
        });

        Assert.That(await fix.UndoAsync([fileId]), Is.EqualTo(1));
        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original), "the copy before the write was kept through the restart");
    }

    [Test]
    public async Task UndoThatIsNoLongerOffered_DeletesTheCopies_ButNotOfAFileTheIndexHasNotCaughtUpWith()
    {
        var (settled, _) = await AddAsync("cp1251-id3v23.mp3");
        var (open, _) = await AddAsync("cp1251-id3v1.mp3");
        var result = await Fix().FixAsync([settled, open]);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE legacy_tags_fix SET state = 'writing' WHERE file_id = @f", ("@f", open)));
        var backups = Path.Combine(_library.Root, "no-backup", "legacy-tags");

        result.Undo.Dispose();

        Assert.That(() => _library.Count("SELECT count(*) FROM legacy_tags_fix"), Is.EqualTo(1).After(5000, 20));
        Assert.That(() => Directory.GetFiles(backups).Select(Path.GetFileName), Is.EqualTo(new[] { open + ".mp3" }).After(5000, 20));
    }

    [Test]
    public async Task CopiesOfAProcessThatEnded_AreDeletedAtAStart_WhenTheyAreOld()
    {
        var (fileId, path) = await AddAsync("cp1251-id3v23.mp3");
        await Fix().FixAsync([fileId]);
        await Fix().RecoverAsync();
        Assert.That(_library.Count("SELECT count(*) FROM legacy_tags_fix"), Is.EqualTo(1), "a fresh copy stays");

        _library.Time.Advance(TimeSpan.FromDays(2));
        await Fix().RecoverAsync();

        AssertNoCopies(path);
    }

    private void AssertNoCopies(string path)
    {
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }), "no hidden copy is left");
        var backups = Path.Combine(_library.Root, "no-backup", "legacy-tags");
        Assert.That(Directory.Exists(backups) ? Directory.GetFiles(backups) : [], Is.Empty, "no copy before the write is left");
        Assert.That(_library.Count("SELECT count(*) FROM legacy_tags_fix"), Is.Zero);
    }

    // The atomic replacement of the file fails before it happens, or after it (the answer is lost, or the process dies).
    private sealed class ReplaceFailing : LocalFileSystem
    {
        public Exception? Before { get; init; }

        public Exception? After { get; init; }

        public override void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null)
        {
            if (Before is not null)
            {
                throw Before;
            }

            base.Replace(from, to, verifiedHash, originalHash, exclusively);
            if (After is not null)
            {
                throw After;
            }
        }
    }

    [Test]
    public async Task TheFactIsReadAgainForFilesIndexedBeforeTheMigration()
    {
        var (fileId, _) = await AddAsync("cp1251-id3v1.mp3");
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET fact_legacy_tags = NULL, facts_read_at = NULL WHERE id = @f", ("@f", fileId)));
        Assert.That(Items(), Is.Empty);

        await _library.ScanAsync();

        Assert.That(Items().Select(item => item.FileId), Is.EqualTo(new long?[] { fileId }));
    }
}
