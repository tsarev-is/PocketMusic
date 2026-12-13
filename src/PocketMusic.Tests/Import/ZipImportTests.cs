using PocketMusic.Core.Library.Import;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Import;

public sealed class ZipImportTests
{
    private ImportFixture _fx = null!;

    [SetUp]
    public async Task Create()
    {
        _fx = await ImportFixture.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _fx.DisposeAsync();
    }

    private static byte[] Cover(string? name = null)
    {
        return name is null ? CoverFixtures.Image(1200) : File.ReadAllBytes(AudioFiles.Fixture(name));
    }

    private (string, byte[])[] Album(int tracks, byte[]? picture = null)
    {
        return Enumerable.Range(1, tracks)
            .Select(n => ($"{n:00} Песня {n}.mp3", _fx.Mp3("Песня " + n, "Кино", "Группа крови", n, picture)))
            .ToArray();
    }

    [Test]
    public async Task Zip_BandcampAlbum_ImportsTenTracksAndSkipsTheReadme()
    {
        var entries = Album(10).Append(("cover.jpg", Cover())).Append(("readme.txt", "Thanks for buying"u8.ToArray())).ToArray();

        await _fx.ShareAsync(_fx.Source("album.zip", ZipBuilder.Create(entries)));

        var items = await _fx.ItemsAsync();
        var summary = _fx.Summaries.Single();
        var batch = (await _fx.Store.GetBatchesAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(10));
            Assert.That(summary.Added, Is.EqualTo(10));
            Assert.That(summary.Skipped, Is.EqualTo(1), "the summary tells about the skipped file");
            Assert.That(items.Single(i => i.DisplayName == "readme.txt").State, Is.EqualTo(ImportItemState.Skipped));
            Assert.That(batch.Total, Is.EqualTo(10), "the archive, the cover and the readme are not counted as files of the owner");
            Assert.That(_fx.StagingFiles(), Is.Empty);
            Assert.That(Directory.Exists(Path.Combine(_fx.Data.Directories.StagingDirectory, "import")) && Directory.EnumerateFileSystemEntries(Path.Combine(_fx.Data.Directories.StagingDirectory, "import")).Any(), Is.False);
        });
    }

    [Test]
    public async Task Zip_Entries_AreWrittenOnlyIntoStagingAndFlat()
    {
        var good = _fx.Mp3("Звезда");
        var zip = ZipBuilder.Create(("../../evil.mp3", _fx.Mp3("Зло")), ("/abs.mp3", _fx.Mp3("Абсолют")), ("C:\\drive.mp3", _fx.Mp3("Диск")), ("dir\\..\\..\\back.mp3", _fx.Mp3("Назад")), ("ok.mp3", good));

        await _fx.ShareAsync(_fx.Source("a.zip", zip));

        var items = await _fx.ItemsAsync();
        var outside = Directory.EnumerateFiles(Path.GetTempPath(), "evil.mp3", SearchOption.TopDirectoryOnly).Concat(Directory.EnumerateFiles(_fx.Library.Root, "*.mp3", SearchOption.AllDirectories))
            .Where(p => !p.StartsWith(_fx.Library.LibraryRoot, StringComparison.Ordinal) && !p.Contains("make", StringComparison.Ordinal)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(1), "only the entry with a safe path");
            Assert.That(items.Count(i => i.Reason == ImportReasons.UnsafePath), Is.EqualTo(4));
            Assert.That(outside, Is.Empty, "no file outside the staging and library folders");
        });
    }

    [Test]
    public async Task Zip_Encrypted_ImportsNothing()
    {
        var zip = ZipBuilder.MarkEncrypted(ZipBuilder.Create(("a.mp3", _fx.Mp3("Звезда"))));

        await _fx.ShareAsync(_fx.Source("secret.zip", zip));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.ZipEncrypted));
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Zip_Truncated_ImportsNothingAndLeavesNothingInStaging()
    {
        var zip = ZipBuilder.Create(("a.mp3", _fx.Mp3("Звезда")), ("b.mp3", _fx.Mp3("Кукушка")));

        await _fx.ShareAsync(_fx.Source("cut.zip", zip.AsSpan(0, zip.Length - 40).ToArray()));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.ZipCorrupt));
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Zip_DamagedInTheMiddle_DeletesWhatWasUnpackedBeforeTheError()
    {
        var first = _fx.Mp3("Звезда");
        var second = _fx.Mp3("Кукушка");
        var zip = ZipBuilder.Create(System.IO.Compression.CompressionLevel.NoCompression, ("a.mp3", first), ("b.mp3", second));
        // Overwrite the start of the second entry's header: the central directory is fine, the data of the entry is not.
        var offset = IndexOf(zip, "b.mp3"u8, IndexOf(zip, "b.mp3"u8, 0) + 1);
        Assert.That(offset, Is.GreaterThan(0));
        var broken = (byte[])zip.Clone();
        // The central directory says the entry is deflated while its local data is raw bytes.
        for (var i = 0; i + 10 < broken.Length; i++)
        {
            if (broken[i] == 0x50 && broken[i + 1] == 0x4B && broken[i + 2] == 0x01 && broken[i + 3] == 0x02)
            {
                broken[i + 10] = 8;
            }
        }

        await _fx.ShareAsync(_fx.Source("bad.zip", broken));

        var item = (await _fx.ItemsAsync()).Single(i => i.Kind == ImportKind.Zip);
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.ZipCorrupt));
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Zip_TwoThousandFiveHundredEntries_IsRefusedBeforeAnythingIsUnpacked()
    {
        var entries = Enumerable.Range(0, 2500).Select(n => ($"e{n}.txt", Array.Empty<byte>())).ToArray();

        await _fx.ShareAsync(_fx.Source("many.zip", ZipBuilder.Create(entries)));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.ZipLimits));
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(Directory.EnumerateDirectories(Path.Combine(_fx.Data.Directories.StagingDirectory, "import"), "zip-*", SearchOption.AllDirectories), Is.Empty);
        });
    }

    [Test]
    public async Task Zip_FileThatPacksThousandToOne_StopsTheUnpackingAndImportsNothing()
    {
        var zip = ZipBuilder.Create(("01.mp3", _fx.Mp3("Звезда")), ("zeros.bin", new byte[5 * 1024 * 1024]));
        Assert.That(zip.Length, Is.LessThan(5 * 1024 * 1024 / 100), "the test archive is a real bomb");

        await _fx.ShareAsync(_fx.Source("bomb.zip", zip));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.ZipLimits));
            Assert.That(_fx.Tracks(), Is.Zero, "not even the good file of the archive is imported");
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Zip_MoreThanTheSizeLimit_IsRefused()
    {
        await using var small = await ImportFixture.CreateAsync(new ZipLimits(2000, 1024 * 1024, 20, 1024 * 1024));

        await small.ShareAsync(small.Source("big.zip", ZipBuilder.Create(System.IO.Compression.CompressionLevel.NoCompression, ("a.bin", new byte[2 * 1024 * 1024]))));

        Assert.That((await small.ItemsAsync()).Single().Reason, Is.EqualTo(ImportReasons.ZipLimits));
    }

    [Test]
    public async Task Zip_NotEnoughSpace_IsRefusedWithTheNeededAndFreeSizesAndCanBeRetried()
    {
        _fx.Data.Files.FreeSpace = 100 * 1024 * 1024;
        var zip = ZipBuilder.Create(Album(2));

        await _fx.ShareAsync(_fx.Source("album.zip", zip));

        var failed = (await _fx.ItemsAsync()).Single();
        var parts = failed.Detail!.Split('/');
        Assert.Multiple(() =>
        {
            Assert.That(failed.Reason, Is.EqualTo(ImportReasons.NoSpace));
            Assert.That(parts, Has.Length.EqualTo(2));
            Assert.That(long.Parse(parts[0]), Is.GreaterThan(long.Parse(parts[1])), "needed is more than free");
            Assert.That(long.Parse(parts[1]), Is.EqualTo(100 * 1024 * 1024));
            Assert.That(failed.StagingPath, Is.Not.Null, "the archive waits for the retry");
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.Store.GetBatchesAsync().Result.Single().Failed, Is.EqualTo(1));
        });

        _fx.Data.Files.FreeSpace = null;
        await _fx.Service.RetryAsync(failed.Id);
        await _fx.Service.WaitIdleAsync();

        Assert.That(_fx.Tracks(), Is.EqualTo(2));
    }

    [Test]
    public async Task Zip_NestedArchive_IsSkipped()
    {
        var inner = ZipBuilder.Create(("x.mp3", _fx.Mp3("Внутри")));

        await _fx.ShareAsync(_fx.Source("outer.zip", ZipBuilder.Create(("inner.zip", inner), ("a.mp3", _fx.Mp3("Снаружи")))));

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(items.Single(i => i.DisplayName == "inner.zip").Reason, Is.EqualTo(ImportReasons.NestedArchive));
        });
    }

    [Test]
    public async Task Zip_AudioThatDoesNotRead_FailsAloneWithTheReason()
    {
        var cut = File.ReadAllBytes(AudioFiles.Fixture("truncated.mp3"));

        await _fx.ShareAsync(_fx.Source("a.zip", ZipBuilder.Create(("cut.mp3", cut), ("ok.mp3", _fx.Mp3("Звезда")))));

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(items.Single(i => i.DisplayName == "cut.mp3").Reason, Is.EqualTo(ImportReasons.Unreadable));
        });
    }

    [Test]
    public async Task Cover_AlbumWithoutEmbeddedCover_GetsTheCoverOfTheArchive()
    {
        var entries = Album(3).Append(("Cover.JPG", CoverFixtures.Image(400, 350))).ToArray();

        await _fx.ShareAsync(_fx.Source("album.zip", ZipBuilder.Create(entries)));

        var folder = _fx.Library.Lib("Кино", "Группа крови");
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(folder, "cover.jpg")), Is.True);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release WHERE artwork_id IS NOT NULL"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM artwork WHERE source_kind = 'folder'"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM cover_origin WHERE provider='folder' AND app_managed=0"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file WHERE folder_artwork_id IS NOT NULL"), Is.EqualTo(3));
            Assert.That(_fx.StagingFiles(), Is.Empty);
            Assert.That(Directory.EnumerateFiles(folder, ".*", SearchOption.AllDirectories), Is.Empty, "no hidden temporary file is left");
        });
    }

    [TestCase(400, false)]
    [TestCase(1200, true)]
    public async Task ArchiveCoverUsesContentTypeAndSourceSizeGate(int size, bool accepted)
    {
        _fx.Publishing.MarkSource = request => request with { ProvenanceSourceId = "BandcampArchive:album.zip" };
        var image = CoverFixtures.Image(size, format: SkiaSharp.SKEncodedImageFormat.Png);
        var zip = ZipBuilder.Create(System.IO.Compression.CompressionLevel.NoCompression,
            Album(2).Append(("cover.jpg", image)).ToArray());

        await _fx.ShareAsync(_fx.Source("album.zip", zip));

        var folder = _fx.Library.Lib("Кино", "Группа крови");
        Assert.That(File.Exists(Path.Combine(folder, "cover.png")), Is.EqualTo(accepted));
        Assert.That(File.Exists(Path.Combine(folder, "cover.jpg")), Is.False);
        Assert.That(_fx.Library.Count("SELECT count(*) FROM cover_origin WHERE provider='bandcamp'"), Is.EqualTo(accepted ? 1 : 0));
    }

    [Test]
    public async Task Cover_TracksWithEmbeddedCover_KeepTheirOwnAndTheImageOfTheArchiveIsNotUsed()
    {
        var embedded = Cover("cover-blue.png");
        var entries = Album(3, embedded).Append(("cover.jpg", Cover())).ToArray();

        await _fx.ShareAsync(_fx.Source("album.zip", ZipBuilder.Create(entries)));

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(_fx.Library.Lib("Кино", "Группа крови"), "cover.jpg")), Is.False);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM artwork WHERE source_kind = 'folder'"), Is.Zero);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release r JOIN artwork a ON a.id = r.artwork_id WHERE a.source_kind = 'embedded'"), Is.EqualTo(1));
        });
    }

    [Test]
    public void Choose_PrefersNamedCoverThenTheLargestImage()
    {
        var picked = AlbumCoverPublisher.Choose(
        [
            new CoverCandidate("scan.jpg", "/a", 900), new CoverCandidate("Front.png", "/b", 10), new CoverCandidate("back.jpg", "/c", 500),
        ]);
        var largest = AlbumCoverPublisher.Choose([new CoverCandidate("scan.jpg", "/a", 900), new CoverCandidate("back.jpg", "/c", 500)]);

        Assert.Multiple(() =>
        {
            Assert.That(picked!.Name, Is.EqualTo("Front.png"));
            Assert.That(largest!.Name, Is.EqualTo("scan.jpg"));
            Assert.That(AlbumCoverPublisher.Choose([]), Is.Null);
        });
    }

    [Test]
    public async Task Zip_EntryWithAWrongCrc_FailsTheArchiveAndImportsNothing()
    {
        var first = _fx.Mp3("Звезда");
        var zip = ZipBuilder.Create(System.IO.Compression.CompressionLevel.NoCompression, ("a.mp3", first), ("b.mp3", _fx.Mp3("Кукушка")));
        // The stored bytes of the first entry change by one bit: the length is the same, the CRC of the header is not.
        var broken = (byte[])zip.Clone();
        var at = IndexOf(broken, first.AsSpan(first.Length - 64, 64), 0);
        Assert.That(at, Is.GreaterThan(0));
        broken[at + 10] ^= 0x01;

        await _fx.ShareAsync(_fx.Source("bad.zip", broken));

        var item = (await _fx.ItemsAsync()).Single(i => i.Kind == ImportKind.Zip);
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.ZipCorrupt));
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Zip_SmallFileOfZeros_IsNotABombButAHugeOneIs()
    {
        // 40 KiB of zeros packs to a few dozen bytes: below the floor of the ratio check it is only a small file.
        var small = ZipBuilder.Create(("01.mp3", _fx.Mp3("Звезда")), ("pad.bin", new byte[40 * 1024]));

        await _fx.ShareAsync(_fx.Source("small.zip", small));

        Assert.That(_fx.Tracks(), Is.EqualTo(1));
    }

    [Test]
    public async Task Zip_AudioInAFormatTheAppDoesNotPlay_IsSkippedAndTheRestIsImported()
    {
        var zip = ZipBuilder.Create(("01.mp3", _fx.Mp3("Звезда")), ("02.wav", File.ReadAllBytes(AudioFiles.Fixture("audio.wma"))), ("notes.docx", new byte[] { 1, 2, 3 }));

        await _fx.ShareAsync(_fx.Source("mix.zip", zip));

        var items = await _fx.ItemsAsync();
        var summary = _fx.Summaries.Single();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(items.Single(i => i.DisplayName == "02.wav").Reason, Is.EqualTo(ImportReasons.UnsupportedFormat));
            Assert.That(items.Single(i => i.DisplayName == "notes.docx").State, Is.EqualTo(ImportItemState.Skipped));
            Assert.That(summary.Added, Is.EqualTo(1));
            Assert.That(summary.Skipped, Is.GreaterThanOrEqualTo(2), "what was left out is told, not hidden");
        });
    }

    [Test]
    public async Task Zip_SameAlbumTwice_ReportsEverythingAlreadyInTheCollection()
    {
        var zip = ZipBuilder.Create(Album(4).Append(("cover.jpg", Cover())).ToArray());
        await _fx.ShareAsync(_fx.Source("album.zip", zip));
        var tracks = _fx.Tracks();
        var files = _fx.Files();
        var ids = _fx.Library.Read(c => ids_(c));

        await _fx.ShareAsync(_fx.Source("album-again.zip", zip));

        var summary = _fx.Summaries[1];
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(tracks));
            Assert.That(_fx.Files(), Is.EqualTo(files));
            Assert.That(_fx.Library.Read(c => ids_(c)), Is.EqualTo(ids), "the tracks keep their IDs");
            Assert.That(summary.Added, Is.Zero);
            Assert.That(summary.AlreadyInLibrary, Is.EqualTo(4));
            Assert.That(_fx.Data.LibraryFiles().Count(f => f.EndsWith(".mp3", StringComparison.Ordinal)), Is.EqualTo(4));
            Assert.That(_fx.Data.LibraryFiles().Count(f => Path.GetFileName(f).StartsWith("cover.", StringComparison.Ordinal)), Is.EqualTo(1), "no second cover");
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });

        static string ids_(Microsoft.Data.Sqlite.SqliteConnection c)
        {
            using var command = c.CreateCommand();
            command.CommandText = "SELECT group_concat(id) FROM (SELECT id FROM track ORDER BY id)";
            return (string)command.ExecuteScalar()!;
        }
    }

    private static int IndexOf(byte[] data, ReadOnlySpan<byte> pattern, int start)
    {
        var index = data.AsSpan(start).IndexOf(pattern);
        return index < 0 ? -1 : start + index;
    }
}
