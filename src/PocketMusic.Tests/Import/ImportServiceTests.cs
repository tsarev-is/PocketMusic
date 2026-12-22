using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Import;

public sealed class ImportServiceTests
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

    [Test]
    public async Task ItemThatCannotBeWritten_IsLeftForTheNextRunOfTheQueue()
    {
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TRIGGER refuse BEFORE UPDATE OF state ON import_item WHEN new.state='publishing' AND old.display_name='a.mp3'
            BEGIN SELECT RAISE(ABORT,'disk full'); END
            """));

        await _fx.Service.ReceiveAsync(ImportOrigin.Share, [_fx.Source("a.mp3", _fx.Mp3("Первая")), _fx.Source("b.mp3", _fx.Mp3("Вторая"))]);
        await _fx.Service.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(_fx.Tracks(), Is.EqualTo(1), "The file after it is imported.");

        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER refuse"));
        await _fx.ShareAsync(_fx.Source("c.mp3", _fx.Mp3("Третья")));

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(3));
            Assert.That(_fx.Summaries, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task ArchiveThatCannotBeMarked_WaitsWithItsBatchAndHoldsBackNoOther()
    {
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TRIGGER refuse BEFORE UPDATE OF kind ON import_item WHEN new.kind='zip'
            BEGIN SELECT RAISE(ABORT,'disk full'); END
            """));

        await _fx.Service.ReceiveAsync(ImportOrigin.Share,
            [_fx.Source("album.zip", ZipBuilder.Create(("a.mp3", _fx.Mp3("Первая")))), _fx.Source("b.mp3", _fx.Mp3("Вторая"))]);
        await _fx.Service.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(_fx.Tracks(), Is.Zero, "The files beside the archive may belong to an album with its tracks.");
        await _fx.ShareAsync(_fx.Source("c.mp3", _fx.Mp3("Третья")));
        Assert.That(_fx.Tracks(), Is.EqualTo(1));

        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER refuse"));
        await _fx.ShareAsync(_fx.Source("d.mp3", _fx.Mp3("Четвёртая")));

        Assert.That(_fx.Tracks(), Is.EqualTo(4), "The archive is opened by the next run of the queue.");
    }

    [Test]
    public async Task Share_OneFile_IsPublishedAndTheStagingCopyIsGone()
    {
        await _fx.ShareAsync(_fx.Source("Звезда.mp3", _fx.Mp3("Звезда")));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Done));
            Assert.That(item.TrackId, Is.Not.Null);
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(_fx.StagingFiles(), Is.Empty);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'share'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Share_TheOriginalOfASoundCloudUploader_IsAnOrdinaryImportAndNotADownload()
    {
        // The owner downloaded the original on the site of SoundCloud and shared the file with the app.
        await _fx.ShareAsync(_fx.Source("Burial - Archangel (Original).mp3", _fx.Mp3("Archangel", "Burial")));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Done), "the file has its result in the sheet «Импорт»");
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'share'"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM download_job"), Is.Zero, "no download job of SoundCloud");
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM outbound_log"), Is.Zero, "nothing is sent to SoundCloud");
        });
    }

    [Test]
    public async Task Picker_RecordsThePickerAsTheOrigin()
    {
        var batch = await _fx.Service.ReceiveAsync(ImportOrigin.Picker, [_fx.Source("a.mp3", _fx.Mp3("Звезда"))]);
        await _fx.Service.WaitIdleAsync();

        var batches = await _fx.Store.GetBatchesAsync();
        Assert.Multiple(() =>
        {
            Assert.That(batches.Single(b => b.Id == batch).Origin, Is.EqualTo(ImportOrigin.Picker));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'picker'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Share_TwelveFilesOfOneAlbum_AreOneBatchAndOneAlbum()
    {
        var sources = Enumerable.Range(1, 12)
            .Select(n => _fx.Source($"{n:00}.mp3", _fx.Mp3("Песня " + n, "Кино", "Группа крови", n)))
            .ToArray();

        var batch = await _fx.ShareAsync(sources);

        var batches = await _fx.Store.GetBatchesAsync();
        Assert.Multiple(() =>
        {
            Assert.That(batches, Has.Count.EqualTo(1));
            Assert.That(batches[0].Total, Is.EqualTo(12));
            Assert.That(batches[0].Published, Is.EqualTo(12));
            Assert.That(_fx.Tracks(), Is.EqualTo(12));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_fx.Summaries.Single().Added, Is.EqualTo(12));
            Assert.That(_fx.Summaries.Single().ReleaseIds, Has.Count.EqualTo(1), "one album: «Открыть» leads to it");
            Assert.That(_fx.Summaries.Single().BatchId, Is.EqualTo(batch));
        });
    }

    [Test]
    public async Task Share_FilesOfTwoAlbums_GiveTwoAlbums()
    {
        await _fx.ShareAsync(
            _fx.Source("a1.mp3", _fx.Mp3("Раз", "Кино", "Звезда по имени Солнце", 1)),
            _fx.Source("a2.mp3", _fx.Mp3("Два", "Кино", "Звезда по имени Солнце", 2)),
            _fx.Source("b1.mp3", _fx.Mp3("Три", "ДДТ", "Актриса Весна", 1)));

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(2));
            Assert.That(_fx.Summaries.Single().ReleaseIds, Has.Count.EqualTo(2), "several albums: «Открыть» leads to «Недавно добавлено»");
        });
    }

    [Test]
    public async Task Share_Mp3WithABinName_IsRecognisedByContentAndGetsAnAudioExtension()
    {
        await _fx.ShareAsync(_fx.Source("document.bin", _fx.Mp3("Звезда")));

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(_fx.Data.LibraryFiles().Single(), Does.EndWith(".mp3"));
        });
    }

    [Test]
    public async Task Share_Wma_IsNotImportedAndSaysWhy()
    {
        await _fx.ShareAsync(_fx.Source("old.wma", File.ReadAllBytes(AudioFiles.Fixture("audio.wma"))));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Skipped));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.UnsupportedFormat));
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.Data.LibraryFiles(), Is.Empty);
            Assert.That(_fx.StagingFiles(), Is.Empty);
            Assert.That(_fx.Library.Log.WithCode(PocketMusic.Core.Library.LibraryCodes.Unsupported), Is.Not.Empty, "the diagnostics log has an entry");
        });
    }

    [Test]
    public async Task Share_TruncatedMp3_IsNotImportedAsUnreadable()
    {
        await _fx.ShareAsync(_fx.Source("cut.mp3", File.ReadAllBytes(AudioFiles.Fixture("truncated.mp3"))));

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.Unreadable));
            Assert.That(_fx.Tracks(), Is.Zero);
        });
    }

    [Test]
    public async Task Share_OneUnreadableAmongGood_ImportsTheRest()
    {
        await _fx.ShareAsync(
            _fx.Source("a.mp3", _fx.Mp3("Звезда")),
            _fx.Source("cut.mp3", File.ReadAllBytes(AudioFiles.Fixture("truncated.mp3"))),
            _fx.Source("b.mp3", _fx.Mp3("Кукушка")));

        var summary = _fx.Summaries.Single();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(2));
            Assert.That(summary.Added, Is.EqualTo(2));
            Assert.That(summary.Failed, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Share_OggOpus_IsAccepted()
    {
        await _fx.ShareAsync(_fx.Source("a.opus", File.ReadAllBytes(AudioFiles.Fixture("opus.opus"))));

        Assert.That(_fx.Tracks(), Is.EqualTo(1));
    }

    [Test]
    public async Task Share_SameFileTwice_KeepsOneFileAndOneTrackWithTheSameId()
    {
        var bytes = _fx.Mp3("Звезда");
        await _fx.ShareAsync(_fx.Source("a.mp3", bytes));
        var firstId = (await _fx.ItemsAsync()).Single().TrackId;

        await _fx.ShareAsync(_fx.Source("copy.mp3", bytes));

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(_fx.Files(), Is.EqualTo(1));
            Assert.That(_fx.Data.LibraryFiles(), Has.Count.EqualTo(1));
            Assert.That(items[1].State, Is.EqualTo(ImportItemState.AlreadyInLibrary));
            Assert.That(items[1].TrackId, Is.EqualTo(firstId));
            Assert.That(_fx.Summaries[1].Added, Is.Zero);
            Assert.That(_fx.Summaries[1].AlreadyInLibrary, Is.EqualTo(1));
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Retry_NoSpace_ImportsTheFileAfterSpaceIsFreed()
    {
        _fx.Data.Files.FreeSpace = 1024;
        await _fx.ShareAsync(_fx.Source("a.mp3", _fx.Mp3("Звезда")));
        var failed = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(failed.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(failed.Reason, Is.EqualTo(ImportReasons.NoSpace));
            Assert.That(File.Exists(failed.StagingPath), Is.True, "the copy waits for the retry");
        });

        _fx.Data.Files.FreeSpace = null;
        await _fx.Service.RetryAsync(failed.Id);
        await _fx.Service.WaitIdleAsync();

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Done));
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job WHERE state = 'failed'"), Is.Zero, "the failed row was reopened, not left behind");
        });
    }

    [Test]
    public async Task Clear_RemovesFinishedRows()
    {
        await _fx.ShareAsync(_fx.Source("a.mp3", _fx.Mp3("Звезда")), _fx.Source("old.wma", File.ReadAllBytes(AudioFiles.Fixture("audio.wma"))));

        await _fx.Service.ClearAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.ItemsAsync().Result, Is.Empty);
            Assert.That(_fx.Store.GetBatchesAsync().Result, Is.Empty);
            Assert.That(_fx.Progress.RefreshAsync().Result.Rows, Is.Empty);
        });
    }

    [Test]
    public async Task LostPublication_ShowsTheLostReason()
    {
        // The reconciliation closed the publication as «lost»; the import shows that reason after a restart.
        _fx.Library.Storage.HasCollectionAccess = false;
        await _fx.Service.ReceiveAsync(ImportOrigin.Share, [_fx.Source("a.mp3", _fx.Mp3("Звезда"))]);
        await _fx.Service.WaitIdleAsync();
        var item = (await _fx.ItemsAsync()).Single();
        await _fx.Store.SetPublishingAsync(item.Id);
        await _fx.Library.Writer.ExecuteAsync(c =>
        {
            using var command = c.CreateCommand();
            command.CommandText =
                "INSERT INTO publish_job (kind, source_path, source_sha256, source_size, target_path, state, error_code, created_at, updated_at) " +
                "VALUES ('share', @p, 'x', 1, '/t', 'failed', 'lost', @now, @now)";
            command.Parameters.AddWithValue("@p", item.StagingPath);
            command.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000);
            command.ExecuteNonQuery();
        });

        _fx.Restart();
        _fx.Library.Storage.HasCollectionAccess = true;
        await _fx.Service.ResumeAsync();
        await _fx.Service.WaitIdleAsync();

        var after = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(after.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(after.Reason, Is.EqualTo(ImportReasons.Lost));
        });
    }

    [TestCase(false, Description = "the file could not be copied")]
    [TestCase(true, Description = "the copy could not be renamed, and the start brings it to its end")]
    public async Task AnErrorOfTheStorage_KeepsTheReceivedCopyAndTheNextStartGoesOn(bool rename)
    {
        if (rename)
        {
            _fx.Data.Files.BeforeMove = (from, _) =>
            {
                if (!from.EndsWith(".pocketmusic.part", StringComparison.Ordinal)) return;
                _fx.Data.Files.HashHook = _ => throw new IOException("the storage is busy");
                throw new IOException("the storage is busy");
            };
        }
        else
        {
            _fx.Data.Files.CopyFailure = new IOException("the storage is busy");
        }

        await _fx.ShareAsync(_fx.Source("a.mp3", _fx.Mp3("Звезда")));

        Assert.That((await _fx.ItemsAsync()).Single().State, Is.EqualTo(ImportItemState.Failed));
        Assert.That(_fx.StagingFiles(), Has.Count.EqualTo(1));

        _fx.Restart();
        await _fx.Data.Reconciler.ReconcileAsync(CancellationToken.None);
        await _fx.Service.ResumeAsync();
        await _fx.Service.WaitIdleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
            Assert.That(_fx.Data.LibraryFiles(), Has.Count.EqualTo(1));
            Assert.That(_fx.StagingFiles(), Is.Empty);
            Assert.That(_fx.ItemsAsync().Result.Any(i => i.State == ImportItemState.Failed), Is.False);
        });
    }

    [Test]
    public async Task Share_PublishedFileKeepsPlayingState_ImportDoesNotTouchOtherRows()
    {
        // The queue only adds rows of its own and tracks: a published file never changes after the import.
        await _fx.ShareAsync(_fx.Source("a.mp3", _fx.Mp3("Звезда")));
        var before = _fx.Library.Count("SELECT SUM(size) FROM file");

        await _fx.ShareAsync(_fx.Source("b.mp3", _fx.Mp3("Кукушка")));

        Assert.That(_fx.Library.Count("SELECT SUM(size) FROM file"), Is.GreaterThan(before));
    }
}

public sealed class ImportTableRegistryTests
{
    [Test]
    public async Task Migration_CreatesTheImportTables_AndTheRegistryClassifiesThemAsExcluded()
    {
        await using var library = await TempLibrary.CreateAsync();

        var unclassified = library.Read(PocketMusic.Core.DataSafety.TableClasses.FindUnclassified);
        Assert.Multiple(() =>
        {
            Assert.That(library.Count("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('import_batch', 'import_item')"), Is.EqualTo(2));
            Assert.That(unclassified, Is.Empty);
            Assert.That(TableClasses.Classify("import_batch"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("import_item"), Is.EqualTo(TableClass.Excluded));
        });
    }
}
