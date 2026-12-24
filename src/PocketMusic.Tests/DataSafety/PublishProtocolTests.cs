using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

[Category("Smoke")]
public sealed class PublishProtocolTests
{
    private DataSafetyFixture _fx = null!;

    [SetUp]
    public async Task Create()
    {
        _fx = await DataSafetyFixture.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _fx.DisposeAsync();
    }

    [Test]
    public async Task Publish_Success_OneFileUnderTheFinalNameAndTheTrackIsVisible()
    {
        var source = _fx.Stage("Кукушка");

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        var target = _fx.Library.Lib("Кино", "Singles", "Кукушка.mp3");
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
            Assert.That(result.TargetPath, Is.EqualTo(target));
            Assert.That(_fx.LibraryFiles(), Is.EqualTo(new[] { target }));
            Assert.That(_fx.JobCount("published"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM v_track_status WHERE status = 'visible'"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'share'"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT media_scanned FROM publish_job"), Is.EqualTo(1));
            Assert.That(_fx.Library.MediaIndex.Paths, Is.EqualTo(new[] { target }));
            Assert.That(File.Exists(source), Is.False, "staging is deleted after published");
            Assert.That(Directory.Exists(Path.GetDirectoryName(source)), Is.False);
        });
    }

    [Test]
    public async Task Publish_AlbumFile_FollowsTheLayout()
    {
        var source = _fx.Stage("Группа крови", album: "Группа крови", trackNo: 1);

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.That(result.TargetPath, Is.EqualTo(_fx.Library.Lib("Кино", "Группа крови", "01 - Группа крови.mp3")));
    }

    [Test]
    public void FaultyFileSystem_CrashAtAStep_LeavesExactlyWhatWasWrittenBefore()
    {
        var source = _fx.Stage("Звезда");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Copied));

        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));

        var part = _fx.Library.Lib("Кино", "Singles", ".Звезда.mp3.pocketmusic.part");
        Assert.Multiple(() =>
        {
            Assert.That(_fx.LibraryFiles(), Is.EqualTo(new[] { part }), "only the finished .part, no final file");
            Assert.That(File.Exists(source), Is.True);
            Assert.That(_fx.JobCount("copied"), Is.EqualTo(1));
            Assert.That(_fx.TrackCount(), Is.Zero);
        });
    }

    [Test]
    public async Task Track_IsInvisibleUntilPublished()
    {
        var source = _fx.Stage("Печаль");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));

        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));

        Assert.Multiple(() =>
        {
            Assert.That(_fx.JobCount("renamed"), Is.EqualTo(1));
            Assert.That(File.Exists(_fx.Library.Lib("Кино", "Singles", "Печаль.mp3")), Is.True);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.Zero);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file"), Is.Zero);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM track"), Is.Zero);
        });

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(1));
    }

    [Test]
    public async Task UniqueIndex_RejectsASecondUnfinishedJobForTheSameTarget_ButNotFinishedOnes()
    {
        var target = _fx.Library.Lib("A", "x.mp3");
        const string Insert =
            "INSERT INTO publish_job (kind, source_path, source_sha256, source_size, target_path, state, created_at, updated_at) " +
            "VALUES ('share', '/s', 'h', 1, @t, @s, 0, 0)";

        await _fx.Library.Writer.ExecuteAsync(c => c.Execute(Insert, ("@t", target), ("@s", "copying")));
        var ex = Assert.ThrowsAsync<SqliteException>(() => _fx.Library.Writer.ExecuteAsync(c => c.Execute(Insert, ("@t", target), ("@s", "copied"))));
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE publish_job SET state = 'published'"));
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute(Insert, ("@t", target), ("@s", "copying")));
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE publish_job SET state = 'failed' WHERE state = 'copying'"));
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute(Insert, ("@t", target), ("@s", "copying")));

        Assert.That(ex!.SqliteErrorCode, Is.EqualTo(19));
        Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job"), Is.EqualTo(3));
    }

    [Test]
    public async Task Reservation_TwoParallelRequestsForOnePath_GetDifferentPaths()
    {
        var a = _fx.Stage("Один");
        var b = _fx.Stage("Другой");
        var wanted = _fx.Library.Lib("Кино", "Singles", "Песня.mp3");

        var jobs = await Task.WhenAll(
            _fx.Journal.CreateAsync(_fx.Share(a), "h1", 10, 1, wanted),
            _fx.Journal.CreateAsync(_fx.Share(b), "h2", 10, 1, wanted));

        Assert.Multiple(() =>
        {
            Assert.That(jobs.Select(j => j.TargetPath).Distinct().Count(), Is.EqualTo(2));
            Assert.That(jobs.Select(j => j.TargetPath), Does.Contain(wanted));
            Assert.That(jobs.Select(j => j.TargetPath), Does.Contain(_fx.Library.Lib("Кино", "Singles", "Песня (2).mp3")));
            Assert.That(_fx.Journal.IsReserved(wanted), Is.True);
        });
    }

    [Test]
    public async Task Reservation_TwoDifferentFilesForOnePath_BothFilesAreKeptAndNoneIsOverwritten()
    {
        var a = _fx.Stage("Песня", album: null);
        var folder = Path.Combine(_fx.Directories.StagingDirectory, "second");
        var b = AudioFiles.Tagged(Path.Combine(folder, "Песня.mp3"), "Песня", "Кино", comment: "other");

        var first = await _fx.Publisher.PublishAsync(_fx.Share(a));
        var second = await _fx.Publisher.PublishAsync(_fx.Share(b));

        Assert.Multiple(() =>
        {
            Assert.That(first.TargetPath, Is.EqualTo(_fx.Library.Lib("Кино", "Singles", "Песня.mp3")));
            Assert.That(second.TargetPath, Is.EqualTo(_fx.Library.Lib("Кино", "Singles", "Песня (2).mp3")));
            Assert.That(_fx.LibraryFiles(), Has.Count.EqualTo(2));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file WHERE publish_state = 'published'"), Is.EqualTo(2));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(1), "same tags: the second file is a copy of the same track");
        });
    }

    [Test]
    public async Task Reservation_ForeignFileAtThePath_IsNeverOverwritten()
    {
        var target = _fx.Library.Lib("Кино", "Singles", "Мой.mp3");
        AudioFiles.Copy("plain.ogg", target);
        var before = File.ReadAllBytes(target);
        var source = _fx.Stage("Мой");

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.Multiple(() =>
        {
            Assert.That(result.TargetPath, Is.EqualTo(_fx.Library.Lib("Кино", "Singles", "Мой (2).mp3")));
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(before));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file WHERE path = @p".Replace("@p", "'" + target.Replace("'", "''") + "'")), Is.Zero, "the foreign file is left to the scanner");
        });
    }

    [Test]
    public async Task Rename_ForeignFileAppearsAtTheFinalPathAfterTheReservation_TakesTheNextName()
    {
        var target = _fx.Library.Lib("Кино", "Singles", "Гонка.mp3");
        var foreign = AudioFiles.Fixture("plain.flac");
        _fx.Files.BeforeMove = (from, to) =>
        {
            if (to == target)
            {
                File.Copy(foreign, to);
                var actual = Path.Combine(Path.GetDirectoryName(to)!, "Гонка (1).mp3");
                File.Move(from, actual);
                Core.Library.DocumentRename.Check(to, actual, () => { File.Move(actual, from); return true; });
            }
        };
        var source = _fx.Stage("Гонка");

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.Multiple(() =>
        {
            Assert.That(result.TargetPath, Is.EqualTo(_fx.Library.Lib("Кино", "Singles", "Гонка (2).mp3")));
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(File.ReadAllBytes(foreign)), "the file under the final name keeps a foreign hash only because it is not ours");
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file WHERE path LIKE '%(2).mp3'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Duplicate_SameBytesAgain_NoSecondFileAndNoSecondTrack()
    {
        var first = _fx.Stage("Тот же");
        var second = Path.Combine(_fx.Directories.StagingDirectory, "again", "copy.mp3");
        AudioFiles.Copy("plain.mp3", second);
        File.Copy(first, second, overwrite: true);

        await _fx.Publisher.PublishAsync(_fx.Share(first));
        var result = await _fx.Publisher.PublishAsync(_fx.Share(second));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Duplicate));
            Assert.That(_fx.LibraryFiles(), Has.Count.EqualTo(1));
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
            Assert.That(result.TrackId, Is.Not.Null);
            Assert.That(File.Exists(second), Is.False, "staging of the duplicate is deleted");
            Assert.That(_fx.JobCount("published"), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Duplicate_ATrackOfAnotherEdition_IsLinkedToTheExistingFile()
    {
        var first = _fx.Stage("Общий", album: "Первое издание", trackNo: 1);
        var other = _fx.Stage("Общий", artist: "Кино", album: "Второе издание", trackNo: 5);
        var one = await _fx.Publisher.PublishAsync(_fx.Share(first));
        var two = await _fx.Publisher.PublishAsync(_fx.Share(other));
        var twin = Path.Combine(_fx.Directories.StagingDirectory, "twin", "x.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(twin)!);
        // The staging copy of the first file is gone after the publication: take its bytes from the library.
        File.Copy(one.TargetPath!, twin, overwrite: true);
        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Share, twin, Staging: true, LinkToTrackId: two.TrackId));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Duplicate));
            Assert.That(_fx.LibraryFiles(), Has.Count.EqualTo(2));
            Assert.That(_fx.Library.Count($"SELECT COUNT(*) FROM track_file WHERE track_id = {two.TrackId} AND file_id = (SELECT file_id FROM track_file WHERE track_id = {one.TrackId})"), Is.EqualTo(1));
            Assert.That(_fx.TrackCount(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Copy_NotEnoughSpace_NoPartFileSourceKeptThenRetryPublishes()
    {
        var source = _fx.Stage("Тесно");
        _fx.Files.FreeSpace = 1000;

        var failed = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.Multiple(() =>
        {
            Assert.That(failed.Outcome, Is.EqualTo(PublishOutcome.Failed));
            Assert.That(failed.ErrorCode, Is.EqualTo(PublishCodes.NoSpace));
            Assert.That(_fx.Files.Copies, Is.Zero);
            Assert.That(_fx.LibraryFiles(), Is.Empty);
            Assert.That(File.Exists(source), Is.True);
            Assert.That(_fx.JobCount("failed"), Is.EqualTo(1));
        });

        _fx.Files.FreeSpace = null;
        var retried = await _fx.Publisher.RetryAsync(failed.JobId);

        Assert.Multiple(() =>
        {
            Assert.That(retried.Outcome, Is.EqualTo(PublishOutcome.Published));
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
            Assert.That(_fx.LibraryFiles(), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Copy_NeedsSizePlus64MegabytesOrTwoPercent()
    {
        var source = _fx.Stage("Запас");
        var size = new FileInfo(source).Length;
        _fx.Files.FreeSpace = size + (64L * 1024 * 1024) - 1;
        var short1 = await _fx.Publisher.PublishAsync(_fx.Share(source));
        _fx.Files.FreeSpace = size + (64L * 1024 * 1024);

        var enough = await _fx.Publisher.RetryAsync(short1.JobId);

        Assert.Multiple(() =>
        {
            Assert.That(short1.ErrorCode, Is.EqualTo(PublishCodes.NoSpace));
            Assert.That(enough.Outcome, Is.EqualTo(PublishOutcome.Published));
        });
    }

    [Test]
    public async Task Copy_HashMismatch_IsDeletedAndRepeated()
    {
        var source = _fx.Stage("Сбой");
        _fx.Files.CorruptCopies = 2;

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
            Assert.That(_fx.Files.Copies, Is.EqualTo(3));
            Assert.That(_fx.LibraryFiles(), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Copy_ThreeMismatches_FailWithIoErrorAndNoPartFile()
    {
        var source = _fx.Stage("Совсем сбой");
        _fx.Files.CorruptCopies = 3;

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorCode, Is.EqualTo(PublishCodes.IoError));
            Assert.That(_fx.LibraryFiles(), Is.Empty);
            Assert.That(File.Exists(source), Is.True);
        });
    }

    [Test]
    public async Task Copy_WriteError_DeletesPartKeepsSourceAndReportsTheReason()
    {
        var source = _fx.Stage("Ошибка записи");
        _fx.Files.CopyFailure = new IOException("disk error");

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Failed));
            Assert.That(result.ErrorCode, Is.EqualTo(PublishCodes.IoError));
            Assert.That(_fx.LibraryFiles(), Is.Empty, ".part is deleted");
            Assert.That(File.Exists(source), Is.True);
            Assert.That(_fx.Journal.IsReserved(result.TargetPath!), Is.False);
        });
    }

    [Test]
    public async Task Cleanup_ErrorBeforePublished_LeavesTheMovedSource()
    {
        var source = _fx.External("Перенос");
        _fx.Files.FreeSpace = 10;

        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Failed));
            Assert.That(File.Exists(source), Is.True);
        });
    }

    [Test]
    public async Task Cleanup_MovedSourceIsDeletedOnlyAfterPublished()
    {
        var source = _fx.External("Перенос 2");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Published));

        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true)));
        Assert.That(File.Exists(source), Is.True, "published, but not cleaned up yet");

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(source), Is.False);
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT cleaned FROM publish_job"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Cleanup_UndeletableSource_TrackStaysAndTheWarningIsReported()
    {
        var source = _fx.External("Не удалить");
        _fx.Files.Undeletable.Add(source);

        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
            Assert.That(result.Warning, Is.EqualTo(PublishCodes.SourceNotRemoved));
            Assert.That(File.Exists(source), Is.True);
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Cleanup_SourceChangedAfterItWasTaken_IsNotDeleted()
    {
        var source = _fx.External("Изменён");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Published));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true)));
        File.AppendAllText(source, "x");

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(File.Exists(source), Is.True);
    }

    [Test]
    public async Task Staging_IsKeptUntilPublished()
    {
        var source = _fx.Stage("Staging");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        Assert.That(File.Exists(source), Is.True);

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(File.Exists(source), Is.False);
    }

    [Test]
    public async Task Publish_UnsupportedFile_IsRejectedWithoutAJob()
    {
        var path = Path.Combine(_fx.Directories.StagingDirectory, "w", "x.wav");
        AudioFiles.Copy("pcm.wav", path);

        var result = await _fx.Publisher.PublishAsync(_fx.Share(path));

        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorCode, Is.EqualTo(PublishCodes.Unsupported));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job"), Is.Zero);
        });
    }

    [Test]
    public async Task Publish_SourceChangedWhileCopied_IsDeferredAndPartIsDeleted()
    {
        var source = _fx.External("Меняется");
        _fx.Files.CorruptCopies = 1;
        // The source is rewritten while it is copied: size and time differ from those recorded at the start.
        _fx.Files.BeforeMove = null;
        var request = new PublishRequest(PublishKind.Inbox, source, RemoveSourceAfterPublish: true);
        var task = _fx.Publisher.PublishAsync(request);
        var result = await task;
        Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published), "unchanged source: a mismatch is a write error and is retried");

        var again = _fx.External("Меняется 2");
        _fx.Files.CorruptCopies = 1;
        _fx.Files.CopyHook = () => File.AppendAllText(again, "more");
        var changed = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Inbox, again, RemoveSourceAfterPublish: true));

        Assert.Multiple(() =>
        {
            Assert.That(changed.Outcome, Is.EqualTo(PublishOutcome.SourceChanged));
            Assert.That(File.Exists(again), Is.True);
            Assert.That(_fx.LibraryFiles().Where(f => f.Contains("Меняется 2") || f.EndsWith(".part")), Is.Empty);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job WHERE source_path LIKE '%Меняется 2%'"), Is.Zero);
        });
    }

    [Test]
    public async Task Duplicate_PublishedFileWasReplacedBeforeTheScan_TheIncomingFileIsPublishedNotDeleted()
    {
        var first = _fx.Stage("Подмена");
        var second = Path.Combine(_fx.Directories.StagingDirectory, "again", "copy.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Copy(first, second);
        var original = File.ReadAllBytes(first);
        var published = (await _fx.Publisher.PublishAsync(_fx.Share(first))).TargetPath!;
        File.WriteAllBytes(published, File.ReadAllBytes(AudioFiles.Fixture("plain.flac")));

        var result = await _fx.Publisher.PublishAsync(_fx.Share(second));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published), "the bytes the database remembers are no longer on the disk");
            Assert.That(_fx.LibraryFiles().Any(f => File.ReadAllBytes(f).AsSpan().SequenceEqual(original)), Is.True, "a valid copy exists");
            Assert.That(File.Exists(second), Is.False, "staging goes only after the new copy is published");
        });
    }

    [Test]
    public async Task Rename_FinalFileReplacedRightAfterTheRename_IsNotRecordedAsTheOriginalAndTheAudioIsPublishedAgain()
    {
        var target = _fx.Library.Lib("Кино", "Singles", "Замена.mp3");
        var foreign = AudioFiles.Fixture("plain.flac");
        _fx.Files.AfterMove = (_, to) =>
        {
            if (to == target)
            {
                File.Copy(foreign, to, overwrite: true);
            }
        };
        var source = _fx.External("Замена");
        var original = File.ReadAllBytes(source);

        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
            Assert.That(result.TargetPath, Is.EqualTo(_fx.Library.Lib("Кино", "Singles", "Замена (2).mp3")));
            Assert.That(File.ReadAllBytes(result.TargetPath!), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(File.ReadAllBytes(foreign)), "the foreign file stays for the scanner");
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file WHERE path = '" + target.Replace("'", "''") + "'"), Is.Zero);
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Publish_TwoRequestsForTheSameBytesAtOnce_PublishOneFileAndOneDuplicate()
    {
        var first = _fx.Stage("Одновременно");
        var second = Path.Combine(_fx.Directories.StagingDirectory, "twin", "copy.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Copy(first, second);

        var results = await Task.WhenAll(
            Task.Run(() => _fx.Publisher.PublishAsync(_fx.Share(first))),
            Task.Run(() => _fx.Publisher.PublishAsync(_fx.Share(second))));

        Assert.Multiple(() =>
        {
            Assert.That(results.Count(r => r.Outcome == PublishOutcome.Published), Is.EqualTo(1));
            Assert.That(results.Count(r => r.Outcome == PublishOutcome.Duplicate), Is.EqualTo(1));
            Assert.That(_fx.LibraryFiles(), Has.Count.EqualTo(1));
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Publish_FileChangedAfterItWasSeenQuiet_IsDeferredWithoutAJob()
    {
        var source = _fx.External("Дописан");
        var seen = _fx.Files.GetStamp(source)!.Value;
        File.AppendAllText(source, "more");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(1));

        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Inbox, source, RemoveSourceAfterPublish: true, ExpectedStamp: seen));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.SourceChanged));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job"), Is.Zero);
            Assert.That(File.Exists(source), Is.True);
        });
    }

    [Test]
    public async Task Cleanup_SourceReplacedByOtherBytesOfTheSameSizeAndTime_IsNotDeleted()
    {
        var source = _fx.External("Двойник");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Published));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true)));
        var mtime = File.GetLastWriteTimeUtc(source);
        var bytes = File.ReadAllBytes(source);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(source, bytes);
        File.SetLastWriteTimeUtc(source, mtime);

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(File.Exists(source), Is.True, "the replacement is not the file that was taken");
    }

    [Test]
    public async Task MediaIndex_ScanNotConfirmed_IsNotMarkedAndIsRepeatedAtTheNextStart()
    {
        _fx.Library.MediaIndex.Confirm = false;
        var source = _fx.Stage("Без ответа");
        await _fx.Publisher.PublishAsync(_fx.Share(source));
        Assert.That(_fx.Library.Count("SELECT media_scanned FROM publish_job"), Is.Zero);

        _fx.Library.MediaIndex.Confirm = true;
        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(_fx.Library.Count("SELECT media_scanned FROM publish_job"), Is.EqualTo(1));
    }

    [Test]
    public void AtomicRename_ExistingDestination_IsKeptAndTheSourceStays()
    {
        var folder = Path.Combine(_fx.Library.Root, "rename");
        Directory.CreateDirectory(folder);
        var from = Path.Combine(folder, "from.bin");
        var to = Path.Combine(folder, "to.bin");
        File.WriteAllText(from, "new");
        File.WriteAllText(to, "old");
        var files = new LocalFileSystem();

        Assert.Throws<IOException>(() => files.Move(from, to));

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(to), Is.EqualTo("old"));
            Assert.That(File.ReadAllText(from), Is.EqualTo("new"));
        });
        File.Delete(to);
        files.Move(from, to);
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(to), Is.EqualTo("new"));
            Assert.That(File.Exists(from), Is.False);
        });
    }

    [Test]
    public async Task Duplicate_OfATrackInTheTrash_BringsTheTrackBack()
    {
        var first = await _fx.Publisher.PublishAsync(_fx.Share(_fx.Stage("Тот же")));
        var again = _fx.External("again");
        File.Copy(first.TargetPath!, again, overwrite: true);
        await _fx.Library.Commands.TrashTracksAsync([first.TrackId!.Value]);

        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, again, RemoveSourceAfterPublish: true));

        Assert.Multiple(async () =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Duplicate));
            Assert.That(result.TrackId, Is.EqualTo(first.TrackId));
            Assert.That((await _fx.Library.Queries.GetTrackAsync(first.TrackId!.Value))!.Status, Is.EqualTo("visible"));
            Assert.That(File.Exists(again), Is.False);
            Assert.That(_fx.Library.Changes.Any(c => c.Kind == Core.Library.LibraryChangeKind.Restored && c.TrackIds.Contains(first.TrackId.Value)), Is.True);
        });
    }

    [Test]
    public async Task Cleanup_MovedSource_StaysWhileTheOnlyCopyIsInTheTrash()
    {
        var source = _fx.External("Песня");
        _fx.Files.Undeletable.Add(source);
        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true));
        _fx.Files.Undeletable.Clear();
        await _fx.Library.Commands.TrashTracksAsync([result.TrackId!.Value]);

        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(File.Exists(source), Is.True);
    }

    [Test]
    public async Task NamesThatDifferOnlyInCase_AreNotGivenToTwoPublications()
    {
        var folder = _fx.Library.Lib("Кино", "Singles");
        var first = await _fx.Journal.CreateAsync(_fx.Share(_fx.Stage("Один")), "h1", 10, 1, Path.Combine(folder, "Песня.mp3"));
        var second = await _fx.Journal.CreateAsync(_fx.Share(_fx.Stage("Другой")), "h2", 10, 1, Path.Combine(folder, "ПЕСНЯ.mp3"));

        Assert.That(string.Equals(first.PartPath, second.PartPath, StringComparison.OrdinalIgnoreCase), Is.False, "The storage of a phone would give both one temporary file.");
    }

    [Test]
    public async Task APartThatAnotherJobMadeRightBeforeTheCopy_IsNotDeleted()
    {
        string? part = null;
        _fx.Files.BeforeCopy = destination =>
        {
            if (part is not null) return;
            part = destination;
            File.WriteAllText(destination, "of another job");
        };

        await _fx.Publisher.PublishAsync(_fx.Share(_fx.Stage("Песня")));

        Assert.That(part, Does.EndWith(".pocketmusic.part"));
        Assert.That(File.Exists(part), Is.True);
        Assert.That(File.ReadAllText(part!), Is.EqualTo("of another job"));
    }
}
