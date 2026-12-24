using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios «Скрыть трек или альбом», «В корзину», «Восстановить из корзины», «Окончательное удаление»,
/// «Общий файл у треков разных изданий», «Файл отсутствует» and «Найти файл и Убрать».
/// </summary>
public sealed class TrackStateTests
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
    public async Task HiddenTrack_LeavesListsKeepsFileAndComesBackWithItsId()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 3);

        await _library.Commands.HideTracksAsync([ids[0]]);
        var hidden = await _library.Queries.GetTrackAsync(ids[0]);
        var visible = (await _library.Queries.GetVisibleTracksAsync()).Select(t => t.Id).ToList();

        await _library.Commands.UnhideTracksAsync([ids[0]]);
        var back = await _library.Queries.GetTrackAsync(ids[0]);

        Assert.Multiple(() =>
        {
            Assert.That(visible, Does.Not.Contain(ids[0]));
            Assert.That(hidden!.Status, Is.EqualTo("hidden"), "Playlists show it only with the «Скрытые» filter.");
            Assert.That(File.Exists(paths[0]), Is.True);
            Assert.That(back!.Status, Is.EqualTo("visible"));
            Assert.That(_library.Changes.Select(c => c.Kind), Does.Contain(LibraryChangeKind.Hidden).And.Contain(LibraryChangeKind.Unhidden));
        });
    }

    [Test]
    public async Task HiddenAlbum_HidesItsTracksAndNewFilesOfIt()
    {
        var (ids, _) = await ScanAlbumAsync("Album", 2);
        var releaseId = (await _library.Queries.GetTrackAsync(ids[0]))!.ReleaseId!.Value;

        await _library.Commands.HideReleaseAsync(releaseId);
        AudioFiles.Tagged(_library.Lib("Album", "03.mp3"), title: "Song 3", artist: "Artist", album: "Album", trackNo: 3);
        await _library.ScanAsync();

        var visible = await _library.Queries.GetVisibleTracksAsync();
        var all = await _library.Queries.GetAllTracksAsync();
        Assert.Multiple(async () =>
        {
            Assert.That(visible, Is.Empty);
            Assert.That(all, Has.Count.EqualTo(3));
            Assert.That(all.Select(t => t.Status), Has.All.EqualTo("hidden"));
            Assert.That((await _library.Queries.GetReleasesAsync()).Single().Hidden, Is.True);
        });

        await _library.Commands.UnhideReleaseAsync(releaseId);
        Assert.That(await _library.Queries.GetVisibleTracksAsync(), Has.Count.EqualTo(3));
    }

    [Test]
    public async Task TrashedTrack_LeavesListsWithDateAndFileStays()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 2);

        await _library.Commands.TrashTracksAsync([ids[0]]);

        var trash = await _library.Queries.GetTrashAsync();
        Assert.Multiple(async () =>
        {
            Assert.That((await _library.Queries.GetVisibleTracksAsync()).Select(t => t.Id), Does.Not.Contain(ids[0]));
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("trashed"), "Greyed in playlists with «Восстановить».");
            Assert.That(trash.Single().TrackId, Is.EqualTo(ids[0]));
            Assert.That(trash.Single().TrashedAt, Is.EqualTo(TempLibrary.Start.ToUnixTimeMilliseconds()));
            Assert.That(File.Exists(paths[0]), Is.True);
            Assert.That(_library.Changes.Last().Kind, Is.EqualTo(LibraryChangeKind.Trashed), "The queue drops it.");
        });
    }

    [Test]
    public async Task TrashedAlbumOfTwelve_PutsTwelveTracksInTheTrash()
    {
        var (ids, _) = await ScanAlbumAsync("Album", 12);
        var releaseId = (await _library.Queries.GetTrackAsync(ids[0]))!.ReleaseId!.Value;

        await _library.Commands.TrashReleaseAsync(releaseId);

        Assert.Multiple(async () =>
        {
            Assert.That(await _library.Queries.GetTrashAsync(), Has.Count.EqualTo(12));
            Assert.That(await _library.Queries.GetVisibleTracksAsync(), Is.Empty);
        });
    }

    [Test]
    public async Task RestoreAfterTenDays_BringsTheSameTrackBack()
    {
        var (ids, _) = await ScanAlbumAsync("Album", 1);
        var addedAt = (await _library.Queries.GetTrackAsync(ids[0]))!.AddedAt;
        await _library.Commands.TrashTracksAsync(ids);
        _library.Time.Advance(TimeSpan.FromDays(10));

        await _library.Commands.RestoreTracksAsync(ids);

        var track = await _library.Queries.GetTrackAsync(ids[0]);
        Assert.Multiple(async () =>
        {
            Assert.That(track!.Status, Is.EqualTo("visible"));
            Assert.That(track.TrashedAt, Is.Null);
            Assert.That(track.AddedAt, Is.EqualTo(addedAt));
            Assert.That(await _library.Queries.GetTrashAsync(), Is.Empty);
        });
    }

    [Test]
    public async Task After29Days_FileStays_After30Days_TrackIsTombstoneAndFileGone()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);

        _library.Time.Advance(TimeSpan.FromDays(29));
        var early = await _library.Purger.PurgeExpiredAsync();
        var trash = await _library.Queries.GetTrashAsync();
        var daysLeft = trash.Single().DaysLeft(_library.Time.GetUtcNow());
        var fileAfter29 = File.Exists(paths[0]);

        _library.Time.Advance(TimeSpan.FromDays(1));
        var late = await _library.Purger.PurgeExpiredAsync();

        var track = await _library.Queries.GetTrackAsync(ids[0]);
        Assert.Multiple(async () =>
        {
            Assert.That(early.DeletedTracks, Is.Zero);
            Assert.That(fileAfter29, Is.True);
            Assert.That(daysLeft, Is.EqualTo(1), "«осталось 1 день»");
            Assert.That(late.DeletedTracks, Is.EqualTo(1));
            Assert.That(File.Exists(paths[0]), Is.False);
            Assert.That(track!.State, Is.EqualTo("deleted"), "The row stays for the listening history.");
            Assert.That(track.Status, Is.EqualTo("deleted"));
            Assert.That(await _library.Queries.GetTrashAsync(), Is.Empty);
            Assert.That(_library.MediaIndex.Paths, Is.EqualTo(new[] { paths[0] }));
            Assert.That(_library.Count("SELECT count(*) FROM file"), Is.Zero);
        });
    }

    [Test]
    public async Task DeleteNow_RemovesFileAtOnce()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 2);
        await _library.Commands.TrashTracksAsync([ids[0]]);

        var result = await _library.Commands.PurgeNowAsync([ids[0]]);

        Assert.Multiple(async () =>
        {
            Assert.That(result.DeletedTracks, Is.EqualTo(1));
            Assert.That(File.Exists(paths[0]), Is.False);
            Assert.That(File.Exists(paths[1]), Is.True);
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.State, Is.EqualTo("deleted"));
        });
    }

    [Test]
    public async Task DeleteNow_DoesNotTouchActiveTracks()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);

        var result = await _library.Commands.PurgeNowAsync(ids);

        Assert.Multiple(() =>
        {
            Assert.That(result.DeletedTracks, Is.Zero);
            Assert.That(File.Exists(paths[0]), Is.True);
        });
    }

    [Test]
    public async Task EmptyTrash_DeletesEveryTrashedTrackAndReportsSizeBefore()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 3);
        await _library.Commands.TrashTracksAsync([ids[0], ids[1]]);

        var expected = new FileInfo(paths[0]).Length + new FileInfo(paths[1]).Length;
        var size = await _library.Purger.GetTrashSizeAsync();
        var result = await _library.Commands.EmptyTrashAsync();

        Assert.Multiple(() =>
        {
            Assert.That(size, Is.EqualTo(expected), "«Очистить корзину (N МБ)» counts the trashed files.");
            Assert.That(result.DeletedTracks, Is.EqualTo(2));
            Assert.That(File.Exists(paths[0]) || File.Exists(paths[1]), Is.False);
            Assert.That(File.Exists(paths[2]), Is.True);
        });
    }

    [Test]
    public async Task FileAlreadyGone_TrackLeavesTrashWithoutError()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        File.Delete(paths[0]);

        _library.Time.Advance(TimeSpan.FromDays(30));
        var result = await _library.Purger.PurgeExpiredAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.DeletedTracks, Is.EqualTo(1));
            Assert.That(result.FailedTracks, Is.Zero);
            Assert.That(_library.Log.WithCode(LibraryCodes.PurgeFailed), Is.Empty);
        });
    }

    [Test]
    public async Task NoAccessAtTheDeadline_TrackStaysUntilAccessReturns()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        _library.Time.Advance(TimeSpan.FromDays(31));

        _library.Storage.HasCollectionAccess = false;
        var blocked = await _library.Purger.PurgeExpiredAsync();
        var stillThere = File.Exists(paths[0]);
        var state = (await _library.Queries.GetTrackAsync(ids[0]))!.State;

        _library.Storage.HasCollectionAccess = true;
        var done = await _library.Purger.PurgeExpiredAsync();

        Assert.Multiple(() =>
        {
            Assert.That(blocked.NoAccess, Is.True);
            Assert.That(stillThere, Is.True);
            Assert.That(state, Is.EqualTo("trashed"));
            Assert.That(done.DeletedTracks, Is.EqualTo(1));
            Assert.That(File.Exists(paths[0]), Is.False);
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task UndeletableFile_KeepsTrackInTrashAndLogs()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        var folder = Path.GetDirectoryName(paths[0])!;
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await _library.Commands.PurgeNowAsync(ids);

            Assert.Multiple(async () =>
            {
                Assert.That(result.FailedTracks, Is.EqualTo(1));
                Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.State, Is.EqualTo("trashed"));
                Assert.That(_library.Log.WithCode(LibraryCodes.PurgeFailed), Is.Not.Empty);
            });
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task SharedFileOfTwoEditions_StaysUntilBothTracksAreDeleted()
    {
        var path = AudioFiles.Tagged(_library.Lib("Shared", "01.mp3"), title: "Song", artist: "A", album: "Original", trackNo: 1);
        await _library.ScanAsync();
        var original = (await _library.Queries.GetAllTracksAsync()).Single();
        var deluxeTrack = await LinkSecondEditionAsync(original.Id, "Deluxe");

        await _library.Commands.TrashTracksAsync([original.Id]);
        await _library.Commands.PurgeNowAsync([original.Id]);
        var afterFirst = File.Exists(path);
        var deluxeStatus = (await _library.Queries.GetTrackAsync(deluxeTrack))!.Status;
        var playable = (await _library.Queries.GetTrackAsync(deluxeTrack))!.PlayablePath;

        await _library.Commands.TrashTracksAsync([deluxeTrack]);
        await _library.Commands.PurgeNowAsync([deluxeTrack]);

        Assert.Multiple(() =>
        {
            Assert.That(afterFirst, Is.True);
            Assert.That(deluxeStatus, Is.EqualTo("visible"));
            Assert.That(playable, Is.EqualTo(path));
            Assert.That(File.Exists(path), Is.False);
        });
    }

    [Test]
    public async Task SharedFile_EmptyTrashWithBothTracks_DeletesIt()
    {
        var path = AudioFiles.Tagged(_library.Lib("Shared", "01.mp3"), title: "Song", artist: "A", album: "Original", trackNo: 1);
        await _library.ScanAsync();
        var original = (await _library.Queries.GetAllTracksAsync()).Single();
        var deluxeTrack = await LinkSecondEditionAsync(original.Id, "Deluxe");

        await _library.Commands.TrashTracksAsync([original.Id, deluxeTrack]);
        await _library.Commands.EmptyTrashAsync();

        Assert.That(File.Exists(path), Is.False);
    }

    [Test]
    public async Task MissingFile_TrackStaysInAlbumGreyedAndRecoversWhenFileReturns()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 2);
        var kept = Path.Combine(_library.Root, "kept.mp3");
        File.Move(paths[0], kept);
        await _library.ScanAsync();
        var missing = await _library.Queries.GetTrackAsync(ids[0]);
        var releaseTracks = await _library.Queries.GetReleaseTracksAsync(missing!.ReleaseId!.Value);

        File.Move(kept, paths[0]);
        await _library.ScanAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(missing.Status, Is.EqualTo("missing"));
            Assert.That(releaseTracks.Select(t => t.Id), Does.Contain(ids[0]));
            Assert.That((await _library.Queries.GetVisibleTracksAsync()).Select(t => t.Id), Does.Contain(ids[0]), "Shown greyed, not removed.");
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("visible"));
            Assert.That(_library.Changes.Select(c => c.Kind), Does.Contain(LibraryChangeKind.Missing));
        });
    }

    [Test]
    public async Task FindFile_AfterMove_ReportsFoundWithSameId()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        var kept = Path.Combine(_library.Root, "kept.mp3");
        File.Move(paths[0], kept);
        await _library.ScanAsync();

        Directory.CreateDirectory(_library.Lib("Moved"));
        File.Move(kept, _library.Lib("Moved", "song.mp3"));
        var result = await _library.Commands.FindFileAsync(ids[0]);

        Assert.Multiple(async () =>
        {
            Assert.That(result, Is.EqualTo(FindFileResult.Found));
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("visible"));
        });
    }

    [Test]
    public async Task FindFile_NothingAnywhere_ReportsNotFound_ThenRemoveTrashesIt()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        File.Delete(paths[0]);
        await _library.ScanAsync();

        var result = await _library.Commands.FindFileAsync(ids[0]);
        await _library.Commands.RemoveMissingAsync(ids[0]);

        Assert.Multiple(async () =>
        {
            Assert.That(result, Is.EqualTo(FindFileResult.NotFound));
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("trashed"));
            Assert.That((await _library.Queries.GetVisibleTracksAsync()).Select(t => t.Id), Does.Not.Contain(ids[0]));
        });
    }

    [Test]
    public async Task FindFile_DuringScan_WaitsForItAndStartsNoSecondScan()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        var kept = Path.Combine(_library.Root, "kept.mp3");
        File.Move(paths[0], kept);
        await _library.ScanAsync();
        File.Move(kept, paths[0]);

        var runs = 0;
        _library.Progress.Changed += (_, s) =>
        {
            if (s.Phase == ScanPhase.Checking)
            {
                Interlocked.Increment(ref runs);
            }
        };
        await _library.Scanner.PauseAsync();
        var scan = _library.Scanner.RequestScanAsync(ScanScope.Full);
        while (!_library.Scanner.IsRunning)
        {
            await Task.Delay(5);
        }

        var find = _library.Commands.FindFileAsync(ids[0]);
        await Task.Delay(50);
        var finishedEarly = find.IsCompleted;
        _library.Scanner.Resume();
        var result = await find;
        await scan;

        Assert.Multiple(() =>
        {
            Assert.That(finishedEarly, Is.False);
            Assert.That(result, Is.EqualTo(FindFileResult.Found));
            Assert.That(runs, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PathReusedByAnotherFile_NewFileIsLeftInPlaceAndBecomesATrackOfItsOwn()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        File.Delete(paths[0]);
        AudioFiles.Tagged(paths[0], title: "Quite another", artist: "Band", album: "Other", comment: "another file");

        var early = await _library.Commands.PurgeNowAsync(ids);
        // What a scan reads there: another name and another length.
        await _library.IndexAsync(paths[0], new TagSnapshot { Title = "Quite another", Artists = ["Band"], Album = "Other", DurationMs = 250_000 });
        var result = await _library.Commands.PurgeNowAsync(ids);

        Assert.Multiple(async () =>
        {
            Assert.That(early.DeletedTracks, Is.Zero, "Only a scan tells whether it is the same song.");
            Assert.That(result.DeletedTracks, Is.EqualTo(1));
            Assert.That(result.DeletedFiles, Is.Zero);
            Assert.That(File.Exists(paths[0]), Is.True, "Another file took the path; it is not the trashed track's audio.");
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.State, Is.EqualTo("deleted"));
            Assert.That((await _library.Queries.GetVisibleTracksAsync()).Select(t => t.Title), Is.EqualTo(new[] { "Quite another" }));
        });
    }

    [Test]
    public async Task RestoreRacingWithPurge_TrackAndFileStayConsistent()
    {
        for (var round = 0; round < 20; round++)
        {
            var (ids, paths) = await ScanAlbumAsync("Race" + round, 1);
            await _library.Commands.TrashTracksAsync(ids);

            var purge = _library.Commands.PurgeNowAsync(ids);
            var restore = _library.Commands.RestoreTracksAsync(ids);
            await Task.WhenAll(purge, restore);

            var track = await _library.Queries.GetTrackAsync(ids[0]);
            if (track!.State == "deleted")
            {
                Assert.That(File.Exists(paths[0]), Is.False, $"Round {round}: purged track keeps its file.");
            }
            else
            {
                Assert.That(track.State, Is.EqualTo("active"), $"Round {round}");
                Assert.That(File.Exists(paths[0]), Is.True, $"Round {round}: restored track lost its file.");
                Assert.That(track.PlayablePath, Is.EqualTo(paths[0]), $"Round {round}: restored track lost its link.");
            }
        }
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task SharedFileAndFailedDeletionInOneBatch_TrashedTrackLinksOnlyExistingFiles()
    {
        var shared = AudioFiles.Tagged(_library.Lib("Shared", "01.mp3"), title: "Song", artist: "A", album: "Original", trackNo: 1);
        var copy = AudioFiles.Tagged(_library.Lib("Locked", "01.flac"), title: "Song", artist: "A", album: "Original", trackNo: 1, basis: "plain.flac");
        await _library.ScanAsync();
        var original = (await _library.Queries.GetAllTracksAsync()).Single();
        Assert.That(original.FileCount, Is.EqualTo(2), "The FLAC is a copy of the same track.");
        var sharedFileId = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<long>(c, "SELECT id FROM file WHERE path = @p", ("@p", shared)));
        var deluxe = await _library.Writer.ExecuteAsync(c =>
        {
            var recordingId = PocketMusic.Core.Library.Data.Sql.Scalar<long>(c, "SELECT recording_id FROM track WHERE id = @t", ("@t", original.Id));
            var newTrack = PocketMusic.Core.Library.Data.Sql.Insert(c,
                "INSERT INTO track (recording_id, release_id, track_no, title_norm, added_at) VALUES (@r, NULL, 1, 'song', 0)", ("@r", recordingId));
            PocketMusic.Core.Library.Data.Sql.Execute(c, "INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", newTrack), ("@f", sharedFileId));
            return newTrack;
        });
        await _library.Commands.TrashTracksAsync([original.Id, deluxe]);
        var locked = Path.GetDirectoryName(copy)!;
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await _library.Commands.PurgeNowAsync([deluxe, original.Id]);

            var linked = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(
                c,
                "SELECT f.path FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = @t",
                r => r.GetString(0),
                ("@t", original.Id)));
            Assert.Multiple(async () =>
            {
                Assert.That((await _library.Queries.GetTrackAsync(original.Id))!.State, Is.EqualTo("trashed"));
                Assert.That((await _library.Queries.GetTrackAsync(deluxe))!.State, Is.EqualTo("deleted"));
                Assert.That(linked, Is.Not.Empty);
                Assert.That(linked.All(File.Exists), Is.True, "A trashed track never points to audio the batch deleted.");
            });
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task HiddenAndTrashedTracks_NeverReachPlayback()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 4);
        var releaseId = (await _library.Queries.GetTrackAsync(ids[0]))!.ReleaseId!.Value;
        await _library.Commands.HideTracksAsync([ids[0]]);
        await _library.Commands.TrashTracksAsync([ids[1]]);
        File.Delete(paths[2]);
        await _library.ScanAsync();

        var list = (await _library.Queries.GetReleaseTracksAsync(releaseId)).Select(t => t.Id).ToList();
        var queue = await _library.Queries.GetReleasePlayQueueAsync(releaseId);

        Assert.Multiple(async () =>
        {
            Assert.That(list, Is.EqualTo(new[] { ids[2], ids[3] }), "The album lists visible and missing tracks only.");
            Assert.That(queue.Select(t => t.Id), Is.EqualTo(new[] { ids[3] }));
            Assert.That(queue.Single().PlayablePath, Is.EqualTo(paths[3]));
            Assert.That(await _library.Queries.GetPlaybackPathAsync(ids[0]), Is.Null, "hidden");
            Assert.That(await _library.Queries.GetPlaybackPathAsync(ids[1]), Is.Null, "trashed");
            Assert.That(await _library.Queries.GetPlaybackPathAsync(ids[2]), Is.Null, "missing");
            Assert.That(await _library.Queries.GetPlaybackPathAsync(ids[3]), Is.EqualTo(paths[3]));
            Assert.That((await _library.Queries.GetTrackAsync(ids[1]))!.PlayablePath, Is.EqualTo(paths[1]), "Raw availability stays for commands.");
        });
    }

    [Test]
    public async Task FindFile_DuringAnUnrelatedFolderScan_RunsAFullScanAndFindsTheFile()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        var kept = Path.Combine(_library.Root, "kept.mp3");
        File.Move(paths[0], kept);
        await _library.ScanAsync();
        Directory.CreateDirectory(_library.Lib("Moved"));
        File.Move(kept, _library.Lib("Moved", "song.mp3"));
        Directory.CreateDirectory(_library.Lib("Other"));

        await _library.Scanner.PauseAsync();
        var folderScan = _library.Scanner.RequestScanAsync(ScanScope.ForFolders([_library.Lib("Other")]));
        while (!_library.Scanner.IsRunning)
        {
            await Task.Delay(5);
        }

        var find = _library.Commands.FindFileAsync(ids[0]);
        _library.Scanner.Resume();
        var result = await find;
        await folderScan;

        Assert.That(result, Is.EqualTo(FindFileResult.Found));
    }

    [Test]
    public async Task FindFile_HiddenTrackWithoutFiles_IsNotFound()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        File.Delete(paths[0]);
        await _library.ScanAsync();
        await _library.Commands.HideTracksAsync(ids);

        Assert.That(await _library.Commands.FindFileAsync(ids[0]), Is.EqualTo(FindFileResult.NotFound));
    }

    private async Task<(List<long> Ids, List<string> Paths)> ScanAlbumAsync(string album, int count)
    {
        var paths = new List<string>();
        for (var i = 1; i <= count; i++)
        {
            paths.Add(AudioFiles.Tagged(_library.Lib(album, $"{i:00}.mp3"), title: $"Song {i}", artist: "Artist", album: album, trackNo: i));
        }

        await _library.ScanAsync();
        var tracks = await _library.Queries.GetAllTracksAsync();
        var ids = paths.Select(p => tracks.Single(t => t.PlayablePath == p).Id).ToList();
        return (ids, paths);
    }

    private async Task<long> LinkSecondEditionAsync(long trackId, string album)
    {
        // data safety links a byte-identical file to the track of another edition; the same rows are written here.
        return await _library.Writer.ExecuteAsync(c =>
        {
            var fileId = PocketMusic.Core.Library.Data.Sql.Scalar<long>(c, "SELECT file_id FROM track_file WHERE track_id = @t", ("@t", trackId));
            var descriptor = PocketMusic.Core.Library.Indexing.TrackDescriptor.From("/x/01.mp3", new TagSnapshot { Title = "Song", Artists = ["A"], Album = album, TrackNumber = 1 });
            var releaseId = PocketMusic.Core.Library.Indexing.LibraryIndexer.FindOrCreateRelease(c, descriptor, new TagSnapshot(), 0);
            var recordingId = PocketMusic.Core.Library.Data.Sql.Scalar<long>(c, "SELECT recording_id FROM track WHERE id = @t", ("@t", trackId));
            var newTrack = PocketMusic.Core.Library.Data.Sql.Insert(c,
                "INSERT INTO track (recording_id, release_id, track_no, title_norm, added_at) VALUES (@r, @rel, 1, 'song', 0)",
                ("@r", recordingId), ("@rel", releaseId));
            PocketMusic.Core.Library.Data.Sql.Execute(c, "INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", newTrack), ("@f", fileId));
            return newTrack;
        });
    }

    [Test]
    public async Task PurgeCancelledHalfway_AnnouncesWhatIsAlreadyDeleted()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 3);
        await _library.Commands.TrashTracksAsync(ids);
        _library.Changes.Clear();
        _library.MediaIndex.Paths.Clear();
        using var stop = new CancellationTokenSource();
        var files = new DataSafety.FaultyFileSystem { BeforeDelete = _ => stop.Cancel() };
        var purger = new TrashPurger(_library.Writer, _library.Storage, _library.MediaIndex, _library.Events, _library.Time, _library.Log.For<TrashPurger>(), files);

        Assert.CatchAsync<OperationCanceledException>(() => purger.PurgeNowAsync(ids, stop.Token));

        Assert.Multiple(() =>
        {
            Assert.That(paths.Count(File.Exists), Is.EqualTo(2));
            Assert.That(_library.MediaIndex.Paths, Is.EqualTo(new[] { paths.Single(path => !File.Exists(path)) }));
            Assert.That(_library.Changes.Where(change => change.Kind == LibraryChangeKind.Deleted).SelectMany(change => change.TrackIds), Has.Exactly(1).Items);
        });
    }

    [Test]
    public async Task PurgeCancelledWhileItWaitsForTheDatabase_DeletesNothing()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var busy = _library.Writer.ExecuteAsync(_ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); });
        Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
        using var stop = new CancellationTokenSource();

        var purge = _library.Purger.PurgeNowAsync(ids, stop.Token);
        stop.Cancel();
        release.Set();
        await busy;

        Assert.CatchAsync<OperationCanceledException>(() => purge);
        Assert.That(File.Exists(paths[0]), Is.True);
        Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.State, Is.EqualTo("trashed"));
    }

    [Test]
    public async Task DatabaseFailureAfterTheFileIsDeleted_StillTellsTheMediaIndex()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        _library.MediaIndex.Paths.Clear();
        await _library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c,
            "CREATE TRIGGER refuse BEFORE UPDATE OF state ON track WHEN new.state='deleted' BEGIN SELECT RAISE(ABORT,'disk full'); END"));

        Assert.CatchAsync(() => _library.Commands.PurgeNowAsync(ids));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(paths[0]), Is.False);
            Assert.That(_library.MediaIndex.Paths, Is.EqualTo(paths));
        });

        await _library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c, "DROP TRIGGER refuse"));
        await _library.Commands.PurgeNowAsync(ids);
        Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.State, Is.EqualTo("deleted"), "The next purge finds the file gone and settles the track.");
    }

    [Test]
    public async Task TrashedTrack_WhoseFileWasChangedOutside_ComesBackAndKeepsTheFile()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        AudioFiles.Tagged(paths[0], title: "Song 1", artist: "Artist", album: "Album", trackNo: 1, comment: "corrected elsewhere");
        File.SetLastWriteTimeUtc(paths[0], DateTime.UtcNow.AddMinutes(1));

        _library.Time.Advance(TimeSpan.FromDays(1));
        await _library.ScanAsync();
        await _library.Commands.EmptyTrashAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(File.Exists(paths[0]), Is.True, "These are not the bytes that were sent to the trash.");
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("visible"));
            Assert.That(_library.Changes.Select(c => c.Kind), Does.Contain(LibraryChangeKind.Restored));
        });
    }

    [Test]
    public async Task TrashedTrack_WhoseFileWasFoundInAnotherFolder_ComesBackAndKeepsTheFile()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        var elsewhere = _library.Lib("Kept", "song.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        File.Move(paths[0], elsewhere);

        _library.Time.Advance(TimeSpan.FromDays(1));
        await _library.ScanAsync();
        await _library.Commands.EmptyTrashAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(File.Exists(elsewhere), Is.True);
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("visible"));
        });
    }

    [Test]
    public async Task EntryOfAnEarlierVersion_WhoseFileWasReadAfterItWentToTheTrash_ComesBackInsteadOfBeingDeleted()
    {
        // An earlier version took the changed file into the trashed track without a word: the row fits the file on the disk.
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c,
            "UPDATE track SET state = 'trashed', trashed_at = (SELECT min(tags_read_at) - 1000 FROM file)"));

        var result = await _library.Commands.EmptyTrashAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(File.Exists(paths[0]), Is.True);
            Assert.That(result.DeletedTracks, Is.Zero);
            Assert.That(result.ReturnedTracks, Is.EqualTo(1));
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("visible"));
        });
    }

    [Test]
    public async Task OtherBytesOfTheSameSizeAndTime_AreNotDeleted()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        var time = File.GetLastWriteTimeUtc(paths[0]);
        var bytes = File.ReadAllBytes(paths[0]);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(paths[0], bytes);
        File.SetLastWriteTimeUtc(paths[0], time);

        await _library.Commands.EmptyTrashAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(File.Exists(paths[0]), Is.True);
            Assert.That((await _library.Queries.GetTrackAsync(ids[0]))!.Status, Is.EqualTo("visible"));
        });
    }

    [Test]
    public async Task SameBytesWithAnotherTime_StayInTheTrashAndAreDeletedWithIt()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        File.SetLastWriteTimeUtc(paths[0], DateTime.UtcNow.AddHours(1));

        _library.Time.Advance(TimeSpan.FromDays(1));
        await _library.ScanAsync();
        var scanned = (await _library.Queries.GetTrackAsync(ids[0]))!.State;
        var result = await _library.Commands.EmptyTrashAsync();

        Assert.Multiple(() =>
        {
            Assert.That(scanned, Is.EqualTo("trashed"));
            Assert.That(result.DeletedTracks, Is.EqualTo(1));
            Assert.That(File.Exists(paths[0]), Is.False);
        });
    }

    [Test]
    public async Task FolderReplacedByALink_ItsFilesOutsideStay()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Commands.TrashTracksAsync(ids);
        var folder = Path.GetDirectoryName(paths[0])!;
        var outside = Path.Combine(_library.Root, "OtherDisk");
        Directory.Move(folder, outside);
        Directory.CreateSymbolicLink(folder, outside);

        await _library.Commands.EmptyTrashAsync();

        Assert.That(File.Exists(Path.Combine(outside, Path.GetFileName(paths[0]))), Is.True);
    }

    [Test]
    public async Task RowOfAFileThatIsNowhere_DoesNotStopTheTrash()
    {
        var (ids, _) = await ScanAlbumAsync("Album", 2);
        await _library.Commands.TrashTracksAsync(ids);
        await _library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c,
            "UPDATE file SET path = path || char(0) || 'detached:' || id, publish_state = 'missing' WHERE id = (SELECT min(id) FROM file)"));

        var result = await _library.Commands.EmptyTrashAsync();

        Assert.That(result.DeletedTracks, Is.EqualTo(2));
    }

    // Other bytes of the same length under the same time.
    private static void Swap(string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
    }

    private TrashPurger Purger(DataSafety.FaultyFileSystem files) => new(_library.Writer, _library.Storage, _library.MediaIndex, _library.Events, _library.Time,
        _library.Log.For<TrashPurger>(), files);

    [Test]
    public async Task FileReplacedWhileAnotherFileOfTheTrackIsDeleted_Stays()
    {
        AudioFiles.Tagged(_library.Lib("A", "song.mp3"), "Song", "Artist", "Album", trackNo: 1);
        AudioFiles.Tagged(_library.Lib("B", "song.flac"), "Song", "Artist", "Album", trackNo: 1, basis: "plain.flac");
        await _library.ScanAsync();
        var paths = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(c, "SELECT path FROM file", r => r.GetString(0)));
        var track = _library.Count("SELECT DISTINCT track_id FROM track_file");
        await _library.Commands.TrashTracksAsync([track]);
        string? replaced = null;
        var files = new DataSafety.FaultyFileSystem
        {
            BeforeDelete = path =>
            {
                if (replaced is not null) return;
                replaced = paths.Single(other => other != path);
                File.WriteAllText(replaced, "another file");
            },
        };

        await Purger(files).PurgeNowAsync([track]);

        Assert.That(paths, Has.Count.EqualTo(2));
        Assert.That(File.Exists(replaced), Is.True);
        Assert.That(File.ReadAllText(replaced!), Is.EqualTo("another file"));
    }

    [Test]
    public async Task FileAnActiveTrackHasUnderAnotherSpelling_IsNotDeleted()
    {
        var trashed = AudioFiles.Tagged(_library.Lib("Кино", "ПЕСНЯ.mp3"), "One", "Кино", "Album", trackNo: 1);
        AudioFiles.Tagged(_library.Lib("Кино", "Песня.mp3"), "Two", "Кино", "Album", trackNo: 2);
        await _library.ScanAsync();
        var track = (await _library.Queries.GetAllTracksAsync()).Single(t => t.PlayablePath == trashed).Id;
        await _library.Commands.TrashTracksAsync([track]);

        await _library.Commands.EmptyTrashAsync();

        Assert.That(File.Exists(trashed), Is.True, "On the shared storage of a phone both names open one file.");
    }

    [Test]
    public async Task TrackSentToTheTrashAgainDuringThePurge_KeepsItsNewDays()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 2);
        await _library.Commands.TrashTracksAsync(ids);
        _library.Time.Advance(TrashPurger.RetentionPeriod + TimeSpan.FromDays(1));
        string? again = null;
        var files = new DataSafety.FaultyFileSystem
        {
            HashHook = path =>
            {
                if (again is not null) return;
                again = paths.Single(other => other != path);
                var id = ids[paths.IndexOf(again)];
                _library.Commands.RestoreTracksAsync([id]).GetAwaiter().GetResult();
                _library.Commands.TrashTracksAsync([id]).GetAwaiter().GetResult();
            },
        };

        var result = await Purger(files).PurgeExpiredAsync();

        Assert.That(result.DeletedTracks, Is.EqualTo(1));
        Assert.That(File.Exists(again), Is.True);
    }

    [Test]
    public async Task FileWithoutAHash_ReplacedAfterItWentToTheTrash_IsNotDeletedAfterTheNextScan()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c, "UPDATE file SET sha256 = NULL"));
        await _library.Commands.TrashTracksAsync(ids);
        Swap(paths[0]);

        await _library.ScanAsync();
        await _library.Commands.EmptyTrashAsync();

        Assert.That(File.Exists(paths[0]), Is.True);
    }

    [Test]
    public async Task FileReadUnderAWrongFutureDate_ComesBackOnceOnly()
    {
        var (ids, paths) = await ScanAlbumAsync("Album", 1);
        await _library.Writer.ExecuteAsync(c => PocketMusic.Core.Library.Data.Sql.Execute(c, "UPDATE file SET tags_read_at = tags_read_at + 100000000000"));
        await _library.Commands.TrashTracksAsync(ids);
        Assert.That((await _library.Commands.EmptyTrashAsync()).DeletedTracks, Is.Zero);

        _library.Time.Advance(TimeSpan.FromMinutes(1));
        await _library.Commands.TrashTracksAsync(ids);

        Assert.That((await _library.Commands.EmptyTrashAsync()).DeletedTracks, Is.EqualTo(1));
        Assert.That(File.Exists(paths[0]), Is.False);
    }
}
