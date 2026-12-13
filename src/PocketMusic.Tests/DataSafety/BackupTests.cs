using System.Text;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Tests.DataSafety;

[Category("Smoke")]
public sealed class TableClassTests
{
    [Test]
    public async Task EveryTableAfterAllMigrationsHasAClass()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);

        var unclassified = fixture.Data.Library.Read(TableClasses.FindUnclassified);

        Assert.That(unclassified, Is.Empty, "classify new tables in TableClasses");
    }

    [Test]
    public async Task HistorySearchAndResumePositionsArePrivateAndTheJournalAndStatusAreExcluded()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);

        Assert.Multiple(() =>
        {
            Assert.That(TableClasses.Classify("play_event"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("search_history"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("resume_point"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("listen_stats"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("publish_job"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("file_swap"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("backup_status"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("track"), Is.EqualTo(TableClass.Open));
        });
    }

    [Test]
    public async Task ATableWithoutAClassIsFoundAndNeverGoesIntoTheOpenPart()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1, password: false);
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("CREATE TABLE brand_new (id INTEGER PRIMARY KEY, secret TEXT); INSERT INTO brand_new (secret) VALUES ('x')"));

        Assert.That(fixture.Data.Library.Read(TableClasses.FindUnclassified), Is.EqualTo(new[] { "brand_new" }));

        var copy = Path.Combine(fixture.Data.Directories.WorkDirectory, "open.db");
        Directory.CreateDirectory(fixture.Data.Directories.WorkDirectory);
        PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Open, copy);
        Assert.That(BackupFixture.Count(copy, "SELECT COUNT(*) FROM brand_new"), Is.Zero);
    }
}

[Category("Smoke")]
public sealed class PartBuilderTests
{
    [Test]
    public async Task OpenPart_HoldsTheLibraryAndOwnerPlaylistsButNoHistoryNoGeneratedPlaylistsNoUnpublishedFiles()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO file (path, size, mtime, container, codec, publish_state, tags_read_at) VALUES ('/x/half.mp3', 1, 1, 'mp3', 'mp3', 'publishing', 1)"));
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var database = Path.Combine(work, "open.db");

        var counts = PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Open, database);

        Assert.Multiple(() =>
        {
            Assert.That(counts.Tracks, Is.EqualTo(3));
            Assert.That(counts.Files, Is.EqualTo(3));
            Assert.That(counts.Playlists, Is.EqualTo(1));
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM file WHERE publish_state <> 'published'"), Is.Zero, "a track of an unfinished publication");
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM playlist WHERE kind = 'generated'"), Is.Zero);
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM playlist_item"), Is.EqualTo(2), "only the owner's playlist");
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM feedback"), Is.EqualTo(1), "favourites");
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM app_setting"), Is.EqualTo(1), "settings");
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM play_event"), Is.Zero);
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM search_history"), Is.Zero);
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM resume_point"), Is.Zero);
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM listen_stats"), Is.Zero);
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM publish_job"), Is.Zero);
            Assert.That(BackupFixture.Count(database, "SELECT COUNT(*) FROM app_state"), Is.Zero);
            Assert.That(BackupFixture.Count(database, "PRAGMA user_version"), Is.EqualTo(fixture.Data.Library.Read(c => c.Scalar<long>("PRAGMA user_version"))));
        });
    }

    [Test]
    public async Task Editions_StayInThePrivatePartAndASavedOneIsAPlaylistOfTheOwner()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        var store = new EditionStore(library.Writer, library.Time);
        var offer = new ReleaseOffer(0, "mbrg:g1", "Чужой", "Новинка") { Reason = new(ExplanationKind.NewBySimilar, "Группа", "Чужой") };
        await store.PublishAsync([new EditionDraft(EditionCatalog.ReleaseRadar, 0, new DateOnly(2026, 2, 27),
            [new DraftRow(new ExposureEntry("library", 1, null, new(ExplanationKind.AddedLately), 2), 1), new DraftRow(new ExposureEntry("listenbrainz", 1, null, offer.Reason), 0, offer)])]);
        await library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO fresh_release VALUES ('g1', 'm1', 'Чужой', 'Новинка', '2026-02-20', 'Album'); INSERT INTO discovery_shelf (week, searches) VALUES ('2026-02-23', 3)"));
        var edition = (await store.OpenAsync((await store.StateAsync(EditionCatalog.ReleaseRadar, 0)).IssueId!.Value))!;
        await new PocketMusic.Core.Library.Ui.PlaylistService(library.Writer, library.Time).CreateAsync(PocketMusic.Texts.EditionTexts.PlaylistName(edition), [2]);
        await store.MarkOfferAsync(edition.Rows.Single(r => r.Offer is not null).Offer!.Id, OfferStatus.Queued, 77);
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var (open, closed) = (Path.Combine(work, "open.db"), Path.Combine(work, "private.db"));

        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Private, closed);
        await fixture.Playlists.ExportAsync(library.CollectionRoot);

        Assert.Multiple(() =>
        {
            foreach (var table in new[] { "generated_issue", "generated_issue_item", "release_offer", "discovery_shelf", "fresh_release", "exposure" })
            {
                Assert.That(BackupFixture.Count(open, $"SELECT count(*) FROM {table}"), Is.Zero, table + " follows from the taste");
            }

            Assert.That(BackupFixture.Count(open, "SELECT count(*) FROM playlist WHERE name LIKE 'Радар релизов%'"), Is.EqualTo(1), "only the saved one");
            Assert.That(BackupFixture.Text(open, "SELECT name FROM playlist WHERE name LIKE 'Радар релизов%'"), Is.EqualTo("Радар релизов · 27 февр."));
            Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM generated_issue"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM release_offer WHERE status = 'offered' AND job_id IS NULL"), Is.EqualTo(1), "the download stays on this phone");
            Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM fresh_release"), Is.Zero, "read again from the common feed");
            Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory, "Радар*"), Has.Length.EqualTo(1), "M3U8 of the saved one only");
        });
    }

    [Test]
    public async Task Recaps_AreOnlyInThePrivatePart()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        await new RecapStore(library.Writer, library.Time).PublishAsync(RecapPeriod.Month(new DateOnly(2026, 2, 1)), new RecapData(1_800_000, 10, 2) { Tracks = [new(1, 10, 1_800_000)] });
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var (open, closed) = (Path.Combine(work, "open.db"), Path.Combine(work, "private.db"));

        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Private, closed);
        await fixture.Playlists.ExportAsync(library.CollectionRoot);

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(open, "SELECT count(*) FROM recap"), Is.Zero);
            Assert.That(BackupFixture.Count(open, "SELECT count(*) FROM playlist WHERE source LIKE 'recap.%'"), Is.Zero);
            Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM recap WHERE payload_json <> ''"), Is.EqualTo(1));
            Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory, "Итоги*"), Is.Empty);
        });
        Assert.That(File.ReadAllBytes(open).AsSpan().IndexOf("PlayedMs"u8), Is.EqualTo(-1), "nothing is left in the free pages either");
    }

    [Test]
    public async Task OpenPart_DoesNotKeepDeletedHistoryInFreePages()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var database = Path.Combine(work, "open.db");

        PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Open, database);

        var bytes = File.ReadAllBytes(database);
        Assert.That(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(BackupFixture.SecretQuery)), Is.EqualTo(-1));
    }

    [Test]
    public async Task OpenPart_RoundTripsThroughTheFile()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var database = Path.Combine(work, "open.db");
        var counts = PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Open, database);
        var file = Path.Combine(work, "library.pmbak");
        var created = fixture.Data.Library.Time.GetUtcNow();

        PartBuilder.WriteOpenPart(database, file, "id-1", created, counts, privateExpected: true, work, new Core.Platform.LocalFileSystem());
        var restored = Path.Combine(work, "restored.db");
        var header = PartBuilder.ReadOpenPart(file, restored, new Core.Platform.LocalFileSystem());

        Assert.Multiple(() =>
        {
            Assert.That(PartFile.Check(file, out _, new Core.Platform.LocalFileSystem()), Is.EqualTo(PartStatus.Ok));
            Assert.That(header.Id, Is.EqualTo("id-1"));
            Assert.That(header.Tracks, Is.EqualTo(3));
            Assert.That(header.Playlists, Is.EqualTo(1));
            Assert.That(header.PrivateExpected, Is.True);
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task OpenPart_ACutOrChangedFileIsCorrupt()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var (file, _) = await WriteOpenAsync(fixture);

        var bytes = File.ReadAllBytes(file);
        File.WriteAllBytes(file, bytes.AsSpan(0, bytes.Length - 10).ToArray());
        Assert.That(PartFile.Check(file, out _, new Core.Platform.LocalFileSystem()), Is.EqualTo(PartStatus.Corrupt), "cut");

        bytes[^5] ^= 0xFF;
        File.WriteAllBytes(file, bytes);
        Assert.That(PartFile.Check(file, out _, new Core.Platform.LocalFileSystem()), Is.EqualTo(PartStatus.Corrupt), "changed");

        File.WriteAllText(file, "not a backup");
        Assert.That(PartFile.Check(file, out _, new Core.Platform.LocalFileSystem()), Is.EqualTo(PartStatus.Corrupt), "foreign file");
    }

    [Test]
    public async Task OpenPart_OfANewerFormatIsReportedAsNewerVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var (file, _) = await WriteOpenAsync(fixture);
        var bytes = File.ReadAllBytes(file);
        bytes[5] = PartFile.FormatVersion + 1;
        File.WriteAllBytes(file, bytes);

        Assert.That(PartFile.Check(file, out _, new Core.Platform.LocalFileSystem()), Is.EqualTo(PartStatus.NewerVersion));
    }

    [Test]
    public async Task PrivatePart_DecryptsWithThePasswordAndHoldsHistoryResumePositionsAndSearch()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var (file, work) = await WritePrivateAsync(fixture);
        var restored = Path.Combine(work, "private-restored.db");

        var header = PartBuilder.ReadPrivatePart(file, restored, h => PasswordWrap.Unwrap(h.Wrap!, "correct horse", new BclAeadCipher()), new BclAeadCipher(), new Core.Platform.LocalFileSystem());

        Assert.Multiple(() =>
        {
            Assert.That(header.Part, Is.EqualTo(SnapshotPart.Private));
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM play_event"), Is.EqualTo(2));
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM resume_point"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM listen_stats"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM search_history"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM track"), Is.Zero, "library tables are not in the private part");
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM feedback"), Is.Zero, "♥ is in the open part");
            Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM playlist"), Is.Zero);
        });
    }

    [Test]
    public async Task PrivatePart_PlainTextIsNotInTheFile()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var (file, _) = await WritePrivateAsync(fixture);

        var bytes = File.ReadAllBytes(file);

        Assert.Multiple(() =>
        {
            Assert.That(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(BackupFixture.SecretQuery)), Is.EqualTo(-1));
            Assert.That(bytes.AsSpan().IndexOf("SQLite format 3"u8), Is.EqualTo(-1));
        });
    }

    [Test]
    public async Task PrivatePart_ChangeInTheHeaderOrTheDataIsCorruptAndTheWrongKeyDoesNotOpen()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var (file, work) = await WritePrivateAsync(fixture);
        var key = fixture.Keys.TryGetDataKey()!;
        var cipher = new BclAeadCipher();
        var original = File.ReadAllBytes(file);
        Assert.That(PartBuilder.VerifyPrivatePart(file, key, cipher, new Core.Platform.LocalFileSystem()), Is.True);

        var data = (byte[])original.Clone();
        data[^20] ^= 0x01;
        File.WriteAllBytes(file, data);
        Assert.That(PartBuilder.VerifyPrivatePart(file, key, cipher, new Core.Platform.LocalFileSystem()), Is.False, "data");
        Assert.Throws<BackupCorruptException>(() => PartBuilder.ReadPrivatePart(file, Path.Combine(work, "x.db"), _ => (byte[])key.Clone(), cipher, new Core.Platform.LocalFileSystem()));
        Assert.That(File.Exists(Path.Combine(work, "x.db")), Is.False, "no half-decrypted database is left");

        var headerBytes = (byte[])original.Clone();
        var timeAt = Encoding.ASCII.GetString(headerBytes).IndexOf("\"files\":", StringComparison.Ordinal) + 8;
        headerBytes[timeAt] = (byte)(headerBytes[timeAt] == '9' ? '8' : '9');
        File.WriteAllBytes(file, headerBytes);
        Assert.That(PartBuilder.VerifyPrivatePart(file, key, cipher, new Core.Platform.LocalFileSystem()), Is.False, "header is part of the associated data");

        File.WriteAllBytes(file, original);
        var wrong = new byte[32];
        Assert.Throws<BackupCorruptException>(() => PartBuilder.ReadPrivatePart(file, Path.Combine(work, "y.db"), _ => wrong, cipher, new Core.Platform.LocalFileSystem()));

        File.WriteAllBytes(file, original.AsSpan(0, original.Length / 2).ToArray());
        Assert.That(PartFile.Check(file, out _, new Core.Platform.LocalFileSystem()), Is.EqualTo(PartStatus.Corrupt), "cut file");
    }

    [Test]
    public async Task PrivatePart_BlocksCannotBeCutOffTheEnd()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var big = Path.Combine(work, "big.db");
        File.WriteAllBytes(big, System.Security.Cryptography.RandomNumberGenerator.GetBytes(2_500_000));
        var key = fixture.Keys.TryGetDataKey()!;
        var file = Path.Combine(work, "big.pmenc");
        PartBuilder.WritePrivatePart(big, file, "id", fixture.Data.Library.Time.GetUtcNow(), new PartCounts(1, 0, 0, 0), key, fixture.Keys.GetPasswordBlock()!, new BclAeadCipher(), new Core.Platform.LocalFileSystem());
        Assert.That(PartBuilder.VerifyPrivatePart(file, key, new BclAeadCipher(), new Core.Platform.LocalFileSystem()), Is.True);

        // Drop the last block exactly at a block boundary: the file still looks structurally whole.
        var bytes = File.ReadAllBytes(file);
        var position = 0;
        using (var stream = new MemoryStream(bytes))
        {
            PartFile.ReadHeader(stream, out _);
            var offsets = new List<int>();
            var length = new byte[4];
            while (stream.Position < stream.Length)
            {
                offsets.Add((int)stream.Position);
                stream.ReadExactly(length);
                stream.Seek(BitConverter.ToUInt32(length), SeekOrigin.Current);
            }

            Assert.That(offsets.Count, Is.GreaterThan(1));
            position = offsets[^1];
        }

        File.WriteAllBytes(file, bytes.AsSpan(0, position).ToArray());

        Assert.That(PartBuilder.VerifyPrivatePart(file, key, new BclAeadCipher(), new Core.Platform.LocalFileSystem()), Is.False);
    }

    private static async Task<(string File, string Work)> WriteOpenAsync(BackupFixture fixture)
    {
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var database = Path.Combine(work, "open.db");
        var counts = PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Open, database);
        var file = Path.Combine(work, "library.pmbak");
        PartBuilder.WriteOpenPart(database, file, "id", fixture.Data.Library.Time.GetUtcNow(), counts, false, work, new Core.Platform.LocalFileSystem());
        await Task.CompletedTask;
        return (file, work);
    }

    private static async Task<(string File, string Work)> WritePrivateAsync(BackupFixture fixture)
    {
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var database = Path.Combine(work, "private.db");
        var counts = PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Private, database);
        var file = Path.Combine(work, "private.pmenc");
        PartBuilder.WritePrivatePart(database, file, "id", fixture.Data.Library.Time.GetUtcNow(), counts, fixture.Keys.TryGetDataKey()!, fixture.Keys.GetPasswordBlock()!, new BclAeadCipher(), new Core.Platform.LocalFileSystem());
        await Task.CompletedTask;
        return (file, work);
    }
}
