using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Library;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// Unit tests for <see cref="FavoritesService"/>, <see cref="ReactionSignalService"/>, scanner file-change preservation,
/// Russian resource strings, and <see cref="FavoriteStateViewModel"/>.
/// </summary>
public sealed class FavoritesTests
{
    private TempLibrary _library = null!;
    private FeedbackRepository _feedbackRepo = null!;
    private ReactionSignalService _signals = null!;
    private FavoritesService _favorites = null!;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _feedbackRepo = new FeedbackRepository(_library.Writer);
        _signals = new ReactionSignalService(_feedbackRepo, _library.Time);
        _favorites = new FavoritesService(_library.Writer, _signals, _library.Events);
        await _favorites.EnsureLoadedAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        _favorites.Dispose();
        await _library.DisposeAsync();
    }

    [Test]
    public async Task TrackFavorite_MarksRecordingAcrossEditions_DoubleTapOnlyAdds_AndRecordsTasteSignal()
    {
        // Album and compilation sharing the same recording MBID.
        const string sharedRecMbid = "11111111-2222-3333-4444-555555555555";
        var albumPath = _library.Lib("Кино", "01.mp3");
        var compPath = _library.Lib("Сборник", "05.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(albumPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(compPath)!);
        await File.WriteAllBytesAsync(albumPath, [1, 2, 3]);
        await File.WriteAllBytesAsync(compPath, [4, 5, 6]);

        var albumOutcome = await _library.IndexAsync(albumPath, new TagSnapshot
        {
            Title = "Группа крови",
            Artists = ["Кино"],
            Album = "Группа крови",
            TrackNumber = 1,
            RecordingMbid = sharedRecMbid,
        });
        var compOutcome = await _library.IndexAsync(compPath, new TagSnapshot
        {
            Title = "Группа крови",
            Artists = ["Кино"],
            Album = "Легенды русского рока",
            TrackNumber = 5,
            IsCompilation = true,
            RecordingMbid = sharedRecMbid,
        });

        var albumTrack = (await _library.Queries.GetTrackAsync(albumOutcome.TrackId!.Value))!;
        var compTrack = (await _library.Queries.GetTrackAsync(compOutcome.TrackId!.Value))!;
        Assert.That(albumTrack.RecordingId, Is.EqualTo(compTrack.RecordingId));

        // Like on Now Playing -> marks recording with context_track_id = albumTrack.Id.
        var likedTime = _library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var toggled = await _favorites.ToggleAsync(albumTrack.Id, PlaybackSurfaces.NowPlaying);

        var signal = await _feedbackRepo.GetAsync(FeedbackTargetType.Recording, albumTrack.RecordingId, FeedbackKind.Like);
        Assert.Multiple(() =>
        {
            Assert.That(toggled.IsFavorite, Is.True);
            Assert.That(toggled.Changed, Is.True);
            Assert.That(_favorites.IsRecordingFavorite(albumTrack.RecordingId), Is.True);
            Assert.That(_favorites.IsTrackFavorite(albumTrack.Id), Is.True);
            Assert.That(_favorites.IsTrackFavorite(compTrack.Id), Is.True, "Compilation edition of the same recording shows ♥.");
            Assert.That(signal, Is.Not.Null);
            Assert.That(signal!.CreatedAtUtc, Is.EqualTo(likedTime));
            Assert.That(signal.Surface, Is.EqualTo(PlaybackSurfaces.NowPlaying));
            Assert.That(signal.ContextTrackId, Is.EqualTo(albumTrack.Id));
        });

        // Double-tap on already favorite track keeps ♥ and keeps original timestamp.
        _library.Time.Advance(TimeSpan.FromMinutes(10));
        var doubleTap = await _favorites.AddAsync(albumTrack.Id, PlaybackSurfaces.NowPlaying);
        var signalAfterDoubleTap = await _feedbackRepo.GetAsync(FeedbackTargetType.Recording, albumTrack.RecordingId, FeedbackKind.Like);
        Assert.Multiple(() =>
        {
            Assert.That(doubleTap.IsFavorite, Is.True);
            Assert.That(doubleTap.Changed, Is.False);
            Assert.That(signalAfterDoubleTap!.CreatedAtUtc, Is.EqualTo(likedTime));
        });
    }

    [Test]
    public async Task ABurstOfLibraryChangesIsReadOnceMore_NotOnceForEach()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _favorites.BeforeRead = () =>
        {
            Interlocked.Increment(ref reads);
            reading.TrySetResult();
            return release.Task;
        };
        var track = (await _library.TrackAsync("Song")).Track;
        _library.Events.Raise(new LibraryChange([track], LibraryChangeKind.Updated));
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // An import tells about every file while the first read still runs.
        for (var i = 0; i < 200; i++)
        {
            _library.Events.Raise(new LibraryChange([track], LibraryChangeKind.Updated));
        }

        release.SetResult();
        await _favorites.ReloadMapAsync();

        Assert.That(Volatile.Read(ref reads), Is.InRange(2, 4), "the read that ran, one for all the changes after it, and the one of the test");
    }

    [Test]
    public async Task HeartsThatCouldNotBeReadAfterARestoreAreReadWhenTheyAreNeeded()
    {
        var track = (await _library.TrackAsync("Song")).Track;
        await _favorites.AddAsync(track, PlaybackSurfaces.NowPlaying);
        await _favorites.BeforeRestoreSwitchAsync();
        _favorites.BeforeRead = () => throw new IOException("the database is still busy");
        Assert.That(() => _favorites.AfterRestoreSwitchAsync(switched: true), Throws.InstanceOf<IOException>());
        _favorites.BeforeRead = null;

        await _favorites.EnsureLoadedAsync();

        Assert.That(_favorites.IsTrackFavorite(track), Is.True);
    }

    [Test]
    public async Task RemoveWithUndo_DeletesReactionWithoutDislike_AndUndoRestoresThirdPositionAndTimestamp()
    {
        var tracks = new List<long>();
        for (var i = 1; i <= 4; i++)
        {
            var path = _library.Lib("Album", $"{i:00}.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [1, (byte)i]);
            var outcome = await _library.IndexAsync(path, new TagSnapshot
            {
                Title = $"Трек {i}",
                Artists = ["Исполнитель"],
                Album = "Альбом",
                TrackNumber = i,
            });
            tracks.Add(outcome.TrackId!.Value);
        }

        // Like 4 tracks at distinct timestamps: newest first will be [tracks[3], tracks[2], tracks[1], tracks[0]].
        foreach (var id in tracks)
        {
            _library.Time.Advance(TimeSpan.FromSeconds(10));
            await _favorites.ToggleAsync(id, PlaybackSurfaces.Tracks);
        }

        var before = await _favorites.GetFavoriteTracksAsync();
        Assert.That(before.Select(r => r.Track.Id), Is.EqualTo(new[] { tracks[3], tracks[2], tracks[1], tracks[0] }));
        var originalThirdTime = before[2].LikedAtUtc;

        // Remove the 3rd track in Favorites (tracks[1]).
        _library.Time.Advance(TimeSpan.FromMinutes(5));
        var removed = await _favorites.RemoveAsync(tracks[1]);
        var dislikes = await _feedbackRepo.ListAsync(FeedbackKind.Dislike);
        var whileRemoved = await _favorites.GetFavoriteTracksAsync();

        Assert.Multiple(() =>
        {
            Assert.That(removed.IsFavorite, Is.False);
            Assert.That(removed.UndoToken, Is.Not.Null);
            Assert.That(dislikes, Is.Empty, "Removing ♥ never writes a dislike.");
            Assert.That(whileRemoved.Select(r => r.Track.Id), Is.EqualTo(new[] { tracks[3], tracks[2], tracks[0] }));
        });

        // Undo restores the 3rd position and exact original timestamp!
        var undone = await _favorites.UndoAsync(removed.UndoToken!.Value);
        var afterUndo = await _favorites.GetFavoriteTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(undone, Is.True);
            Assert.That(_favorites.IsTrackFavorite(tracks[1]), Is.True);
            Assert.That(afterUndo.Select(r => r.Track.Id), Is.EqualTo(new[] { tracks[3], tracks[2], tracks[1], tracks[0] }));
            Assert.That(afterUndo[2].LikedAtUtc, Is.EqualTo(originalThirdTime));
        });

        // Removing without undo leaves no like reaction.
        await _favorites.ToggleAsync(tracks[1], PlaybackSurfaces.NowPlaying);
        var recId = (await _library.Queries.GetTrackAsync(tracks[1]))!.RecordingId;
        Assert.That(await _feedbackRepo.GetAsync(FeedbackTargetType.Recording, recId, FeedbackKind.Like), Is.Null);
    }

    [Test]
    public async Task AlbumFavorite_MarksReleaseGroupAcrossEditions_AppearsOnce_AndLeavesTracksUnmarked()
    {
        const string rgMbid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var origPath = _library.Lib("Orig", "01.mp3");
        var deluxePath = _library.Lib("Deluxe", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(origPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(deluxePath)!);
        await File.WriteAllBytesAsync(origPath, [10, 20]);
        await File.WriteAllBytesAsync(deluxePath, [30, 40]);

        var origTrack = (await _library.IndexAsync(origPath, new TagSnapshot
        {
            Title = "Песня 1",
            Artists = ["Аквариум"],
            Album = "Равноденствие",
            ReleaseMbid = "rel-orig",
            ReleaseGroupMbid = rgMbid,
            TrackNumber = 1,
        })).TrackId!.Value;

        var deluxeTrack = (await _library.IndexAsync(deluxePath, new TagSnapshot
        {
            Title = "Песня 1 (Бонус)",
            Artists = ["Аквариум"],
            Album = "Равноденствие (Deluxe)",
            ReleaseMbid = "rel-deluxe",
            ReleaseGroupMbid = rgMbid,
            TrackNumber = 1,
        })).TrackId!.Value;

        var releases = await _library.Queries.GetReleasesAsync();
        Assert.That(releases, Has.Count.EqualTo(2));
        var groupId = _library.Read(c => c.Scalar<long>("SELECT id FROM release_group WHERE mbid = @m", ("@m", rgMbid)));

        var liked = await _favorites.ToggleAlbumAsync(groupId, PlaybackSurfaces.Album);
        var favAlbums = await _favorites.GetFavoriteAlbumsAsync();
        var favTracks = await _favorites.GetFavoriteTracksAsync();

        Assert.Multiple(() =>
        {
            Assert.That(liked.IsFavorite, Is.True);
            Assert.That(_favorites.IsAlbumFavorite(groupId), Is.True);
            Assert.That(_favorites.IsReleaseFavorite(releases[0].Id), Is.True);
            Assert.That(_favorites.IsReleaseFavorite(releases[1].Id), Is.True);
            Assert.That(favAlbums, Has.Count.EqualTo(1), "One row per release group.");
            Assert.That(favAlbums[0].ReleaseGroupId, Is.EqualTo(groupId));
            Assert.That(_favorites.IsTrackFavorite(origTrack), Is.False, "Album ♥ does not mark tracks.");
            Assert.That(_favorites.IsTrackFavorite(deluxeTrack), Is.False);
            Assert.That(favTracks, Is.Empty);
        });
    }

    [Test]
    public async Task FavoritesList_DeduplicatesRecordingPrefersContextTrackFallsBackOnMissingAndHidesTrashAndHidden()
    {
        // Empty when nothing is marked.
        Assert.That(await _favorites.GetFavoriteTracksAsync(), Is.Empty);

        const string sharedRec = "99999999-8888-7777-6666-555555555555";
        var p1 = _library.Lib("Ed1", "01.mp3");
        var p2 = _library.Lib("Ed2", "01.mp3");
        var p3 = _library.Lib("Other", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(p2)!);
        Directory.CreateDirectory(Path.GetDirectoryName(p3)!);
        await File.WriteAllBytesAsync(p1, [1]);
        await File.WriteAllBytesAsync(p2, [2]);
        await File.WriteAllBytesAsync(p3, [3]);

        var t1 = (await _library.IndexAsync(p1, new TagSnapshot
        {
            Title = "Звезда",
            Artists = ["Кино"],
            Album = "Издание 1",
            RecordingMbid = sharedRec,
            TrackNumber = 1,
        })).TrackId!.Value;

        _library.Time.Advance(TimeSpan.FromSeconds(5));
        var t2 = (await _library.IndexAsync(p2, new TagSnapshot
        {
            Title = "Звезда",
            Artists = ["Кино"],
            Album = "Сборник",
            IsCompilation = true,
            RecordingMbid = sharedRec,
            TrackNumber = 1,
        })).TrackId!.Value;

        _library.Time.Advance(TimeSpan.FromSeconds(5));
        var t3 = (await _library.IndexAsync(p3, new TagSnapshot
        {
            Title = "Перемен",
            Artists = ["Кино"],
            Album = "Другой",
            TrackNumber = 1,
        })).TrackId!.Value;

        // Like t1 first, then t3 10s later -> order is [t3, t1]; shared recording appears once via context track t1.
        await _favorites.ToggleAsync(t1, PlaybackSurfaces.Album);
        _library.Time.Advance(TimeSpan.FromSeconds(10));
        await _favorites.ToggleAsync(t3, PlaybackSurfaces.Album);

        var list = await _favorites.GetFavoriteTracksAsync();
        Assert.That(list.Select(r => r.Track.Id), Is.EqualTo(new[] { t3, t1 }));

        // «Главная» counts the same tracks without reading them.
        using var home = new PocketMusic.Home.LibraryHomeSource(new(_library.Database), new NoContinue(), new PocketMusic.Tests.Shell.MemoryFavorites(),
            new(_library.Database), _library.Events, _library.Thumbnails);
        async Task CountedAsync() => Assert.That((await home.LoadAsync()).FavoritesCount, Is.EqualTo((await _favorites.GetFavoriteTracksAsync()).Count));
        await CountedAsync();

        // Mark t1's file missing -> Favorites falls back to t2 (the available edition of the same recording)!
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state = 'missing' WHERE path = @p", ("@p", p1)));
        var fallbackList = await _favorites.GetFavoriteTracksAsync();
        Assert.That(fallbackList.Select(r => r.Track.Id), Is.EqualTo(new[] { t3, t2 }));
        await CountedAsync();

        // Restore t1's file -> context track t1 is chosen again.
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state = 'published' WHERE path = @p", ("@p", p1)));

        // Trash t3 -> disappears from Favorites, ♥ stays; restore t3 -> returns to its original #1 spot!
        await _library.Commands.TrashTracksAsync([t3]);
        var whileTrashed = await _favorites.GetFavoriteTracksAsync();
        await CountedAsync();
        Assert.Multiple(() =>
        {
            Assert.That(whileTrashed.Select(r => r.Track.Id), Is.EqualTo(new[] { t1 }));
            Assert.That(_favorites.IsTrackFavorite(t3), Is.True, "♥ is preserved while in trash.");
        });

        await _library.Commands.RestoreTracksAsync([t3]);
        var afterRestore = await _favorites.GetFavoriteTracksAsync();
        Assert.That(afterRestore.Select(r => r.Track.Id), Is.EqualTo(new[] { t3, t1 }));

        // Hide t3 -> omitted from Favorites while hidden, ♥ preserved.
        await _library.Commands.HideTracksAsync([t3]);
        Assert.That((await _favorites.GetFavoriteTracksAsync()).Select(r => r.Track.Id), Is.EqualTo(new[] { t1 }));
        await CountedAsync();
        Assert.That(_favorites.IsTrackFavorite(t3), Is.True);
    }

    [Test]
    public async Task FavoriteSurvivesScannerFileMoveReimportAndFileReplacement()
    {
        // 1. Scan real audio file, mark ♥, move to another folder, rescan -> ♥ preserved with same track ID.
        var initialPath = AudioFiles.Tagged(_library.Lib("FolderA", "01.mp3"), title: "Кукушка", artist: "Кино", album: "Чёрный альбом", trackNo: 1);
        await _library.ScanAsync();
        var originalTrack = (await _library.Queries.GetAllTracksAsync()).Single();

        await _favorites.ToggleAsync(originalTrack.Id, PlaybackSurfaces.Tracks);
        Assert.That(_favorites.IsTrackFavorite(originalTrack.Id), Is.True);

        var movedPath = _library.Lib("FolderB", "Sub", "01-moved.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(movedPath)!);
        File.Move(initialPath, movedPath);
        await _library.ScanAsync();

        var afterMove = (await _library.Queries.GetAllTracksAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(afterMove.Id, Is.EqualTo(originalTrack.Id));
            Assert.That(_favorites.IsTrackFavorite(afterMove.Id), Is.True);
        });

        // 2. Re-import the exact same file -> ♥ neither lost nor duplicated.
        var sha = _library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = 1"));
        await _library.IndexAsync(movedPath, new TagSnapshot
        {
            Title = "Кукушка",
            Artists = ["Кино"],
            Album = "Чёрный альбом",
            TrackNumber = 1,
        }, sha);

        var likesCount = (await _feedbackRepo.ListAsync(FeedbackKind.Like, FeedbackTargetType.Recording)).Count;
        Assert.Multiple(() =>
        {
            Assert.That(likesCount, Is.EqualTo(1));
            Assert.That(_favorites.IsTrackFavorite(originalTrack.Id), Is.True);
        });

        // 3. Add a FLAC replacement copy of the same track and remove the old MP3 -> ♥ stays on the track & recording!
        var flacCopy = AudioFiles.Tagged(_library.Lib("FolderB", "Sub", "01.flac"),
            title: "Кукушка", artist: "Кино", album: "Чёрный альбом", trackNo: 1, basis: "plain.flac");
        await _library.ScanAsync();
        File.Delete(movedPath);
        await _library.ScanAsync();

        var favRows = await _favorites.GetFavoriteTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(favRows, Has.Count.EqualTo(1));
            Assert.That(favRows[0].Track.Id, Is.EqualTo(originalTrack.Id));
            Assert.That(favRows[0].Track.PlayablePath, Is.EqualTo(flacCopy));
            Assert.That(_favorites.IsTrackFavorite(originalTrack.Id), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task ResourceStringsAndFavoriteStateViewModel_ToggleAnnouncementsHapticsAndMenuUndoSnackbar()
    {
        // Verify required Russian resource strings exist with exact glossary text.
        Assert.Multiple(() =>
        {
            Assert.That(Strings.FavoriteAddAction, Is.EqualTo("Добавить в любимое"));
            Assert.That(Strings.FavoriteRemoveAction, Is.EqualTo("Убрать из любимого"));
            Assert.That(Strings.FavoriteStateOn, Is.EqualTo("В любимом"));
            Assert.That(Strings.FavoriteStateOff, Is.EqualTo("Не в любимом"));
            Assert.That(Strings.FavoriteRemoved, Is.EqualTo("Убрано из любимого"));
            Assert.That(Strings.Undo, Is.EqualTo("Отменить"));
        });

        var path = _library.Lib("VM", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, [7, 8, 9]);
        var trackId = (await _library.IndexAsync(path, new TagSnapshot { Title = "Песня без слов", Artists = ["Кино"] })).TrackId!.Value;

        var announcer = new CapturingAnnouncer();
        var haptics = new DesignBehaviorTests.Feedback();
        using var snackbars = new SnackbarQueue(_library.Time, new DesignBehaviorTests.Timeout());
        using var vm = new FavoriteStateViewModel(_favorites, announcer, haptics, snackbars);

        vm.BindTrack(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsFavorite, Is.False);
            Assert.That(vm.ActionText, Is.EqualTo("Добавить в любимое"));
            Assert.That(vm.StateText, Is.EqualTo("Не в любимом"));
            Assert.That(vm.AccessibleName, Is.EqualTo("Добавить в любимое, не в любимом"));
            Assert.That(vm.DoubleTapActionText, Is.EqualTo("Добавить в любимое"));
            Assert.That(announcer.Messages, Is.Empty);
        });

        // Toggle ON -> haptic confirm, announces «В любимом», no snackbar.
        await vm.ToggleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsFavorite, Is.True);
            Assert.That(vm.ActionText, Is.EqualTo("Убрать из любимого"));
            Assert.That(vm.StateText, Is.EqualTo("В любимом"));
            Assert.That(vm.AccessibleName, Is.EqualTo("Убрать из любимого, в любимом"));
            Assert.That(haptics.Events, Is.EqualTo(new[] { Haptic.Confirm }));
            Assert.That(announcer.Messages, Is.EqualTo(new[] { "В любимом" }));
            Assert.That(snackbars.Current, Is.Null);
        });

        // Toggle OFF -> no haptic on removal, announces «Не в любимом», no snackbar on Now Playing button.
        await vm.ToggleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsFavorite, Is.False);
            Assert.That(haptics.Events, Has.Count.EqualTo(1));
            Assert.That(announcer.Messages, Is.EqualTo(new[] { "В любимом", "Не в любимом" }));
            Assert.That(snackbars.Current, Is.Null);
        });

        // Double-tap adds, second double-tap keeps ♥ without re-announcing.
        await vm.AddFromDoubleTapAsync();
        await vm.AddFromDoubleTapAsync();
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsFavorite, Is.True);
            Assert.That(announcer.Messages, Is.EqualTo(new[] { "В любимом", "Не в любимом", "В любимом" }));
        });

        // Menu removal shows snackbar «Убрано из любимого» with undo action that restores ♥.
        var undoToken = await vm.RemoveFromMenuAsync();
        Assert.Multiple(() =>
        {
            Assert.That(undoToken, Is.Not.Null);
            Assert.That(vm.IsFavorite, Is.False);
            Assert.That(snackbars.Current, Is.Not.Null);
            Assert.That(snackbars.Current!.Text, Is.EqualTo("Убрано из любимого"));
        });

        snackbars.Activate(snackbars.Current!);

        // The undo runs in the background: its write, then the update of the in-memory state after it.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_favorites.IsTrackFavorite(trackId) && DateTime.UtcNow < deadline)
        {
            await _library.Writer.ExecuteAsync(_ => { });
            await Task.Delay(5);
        }

        Assert.That(_favorites.IsTrackFavorite(trackId), Is.True);
    }

    [Test]
    public async Task RemoveFirstLike_LikeAnotherRecording_ThenUndo_PreservesBothReactionsAndRetainsTokenOnCancelledUndo()
    {
        var p1 = _library.Lib("UndoId", "01.mp3");
        var p2 = _library.Lib("UndoId", "02.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [1]);
        await File.WriteAllBytesAsync(p2, [2]);

        var t1 = (await _library.IndexAsync(p1, new TagSnapshot { Title = "Первый", Artists = ["А"], Album = "А", TrackNumber = 1 })).TrackId!.Value;
        var t2 = (await _library.IndexAsync(p2, new TagSnapshot { Title = "Второй", Artists = ["А"], Album = "А", TrackNumber = 2 })).TrackId!.Value;

        var time1 = _library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await _favorites.ToggleAsync(t1, PlaybackSurfaces.NowPlaying);

        _library.Time.Advance(TimeSpan.FromMinutes(1));
        var removed1 = await _favorites.RemoveAsync(t1);
        Assert.That(removed1.UndoToken, Is.Not.Null);

        _library.Time.Advance(TimeSpan.FromMinutes(2));
        var time2 = _library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await _favorites.ToggleAsync(t2, PlaybackSurfaces.Tracks);

        // Cancelled UndoAsync must retain the undo token for a subsequent retry!
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Assert.ThrowsAsync<TaskCanceledException>(() => _favorites.UndoAsync(removed1.UndoToken!.Value, cancelled.Token));
        }

        // Now perform UndoAsync -> restores t1 alongside t2 with their exact timestamps!
        var restored = await _favorites.UndoAsync(removed1.UndoToken!.Value);
        var favRows = await _favorites.GetFavoriteTracksAsync();

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            Assert.That(_favorites.IsTrackFavorite(t1), Is.True);
            Assert.That(_favorites.IsTrackFavorite(t2), Is.True);
            Assert.That(favRows.Select(r => (r.Track.Id, r.LikedAtUtc)), Is.EqualTo(new[]
            {
                (t2, time2),
                (t1, time1),
            }));
        });
    }

    [Test]
    public async Task ConcurrentTogglesAndOverlappingRefresh_SerializeInWriterAndPublishInCommitOrder()
    {
        var p1 = _library.Lib("Race", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [10]);
        var trackId = (await _library.IndexAsync(p1, new TagSnapshot { Title = "Гонка", Artists = ["Кино"], Album = "А", TrackNumber = 1 })).TrackId!.Value;

        // 1. Hold the single writer busy while launching two concurrent ToggleAsync calls on an initially unliked track:
        //    first toggle MUST add, second toggle MUST remove -> final state is NOT favorite (0 likes)!
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdTask = _library.Writer.ExecuteAsync(_ =>
        {
            writerBlocked.SetResult();
            releaseWriter.Task.GetAwaiter().GetResult();
        });
        await writerBlocked.Task;

        var toggle1 = _favorites.ToggleAsync(trackId, PlaybackSurfaces.NowPlaying);
        var toggle2 = _favorites.ToggleAsync(trackId, PlaybackSurfaces.NowPlaying);
        releaseWriter.SetResult();

        var results = await Task.WhenAll(toggle1, toggle2, holdTask.ContinueWith(_ => default(FavoriteChangeResult)));
        var recId = (await _library.Queries.GetTrackAsync(trackId))!.RecordingId;
        var storedAfterDoubleToggle = await _feedbackRepo.GetAsync(FeedbackTargetType.Recording, recId, FeedbackKind.Like);

        Assert.Multiple(() =>
        {
            Assert.That(results[0].IsFavorite != results[1].IsFavorite, Is.True, "First toggle adds, second removes.");
            Assert.That(_favorites.IsTrackFavorite(trackId), Is.False);
            Assert.That(storedAfterDoubleToggle, Is.Null);
        });

        // 2. Overlap a slow library map reload (which read the pre-like snapshot) with a newer ToggleAsync mutation:
        //    when the older reload finishes after ToggleAsync committed, it must NOT overwrite the newer like!
        var reloadReadDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReloadPublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reloadTask = _favorites.ReloadMapAsync(afterReadHook: async () =>
        {
            reloadReadDone.SetResult();
            await allowReloadPublish.Task;
        });

        await reloadReadDone.Task;
        var addResult = await _favorites.ToggleAsync(trackId, PlaybackSurfaces.NowPlaying);
        Assert.That(addResult.IsFavorite, Is.True);

        allowReloadPublish.SetResult();
        await reloadTask;

        Assert.That(_favorites.IsTrackFavorite(trackId), Is.True, "Older snapshot reload must not overwrite a newer committed mutation.");
    }

    [Test]
    public async Task LocalAlbumFavorite_KeepsNullMbid_AndReconcilesReactionWhenGenuineReleaseGroupMbidArrives()
    {
        // 1. Import an untagged local edition (no MusicBrainz Release Group MBID) and like it via ToggleReleaseAsync.
        var p1 = _library.Lib("Untagged", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [1, 2, 3]);
        await _library.IndexAsync(p1, new TagSnapshot
        {
            Title = "Спокойная ночь",
            Artists = ["Кино"],
            Album = "Группа крови",
            TrackNumber = 1,
        });

        var initialRelease = (await _library.Queries.GetReleasesAsync()).Single();
        Assert.That(initialRelease.ReleaseGroupMbid, Is.Null);

        var likedAt = _library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var liked = await _favorites.ToggleReleaseAsync(initialRelease.Id, PlaybackSurfaces.Album);
        var afterLocalLike = (await _library.Queries.GetReleasesAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(liked.IsFavorite, Is.True);
            Assert.That(_favorites.IsReleaseFavorite(initialRelease.Id), Is.True);
            Assert.That(afterLocalLike.ReleaseGroupMbid, Is.Null, "Local release group must never fabricate a 'local:...' MusicBrainz ID.");
        });

        // 2. Import a second properly tagged edition carrying a genuine MusicBrainz Release Group MBID!
        const string realRgMbid = "cccccccc-dddd-eeee-ffff-000000000001";
        var p2 = _library.Lib("TaggedEdition", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p2)!);
        await File.WriteAllBytesAsync(p2, [4, 5, 6]);
        _library.Time.Advance(TimeSpan.FromHours(1));
        await _library.IndexAsync(p2, new TagSnapshot
        {
            Title = "Спокойная ночь (Remaster)",
            Artists = ["Кино"],
            Album = "Группа крови",
            ReleaseMbid = "rel-remaster-1996",
            ReleaseGroupMbid = realRgMbid,
            TrackNumber = 1,
        });

        await _favorites.ReloadMapAsync();
        var allReleases = await _library.Queries.GetReleasesAsync();
        var favAlbums = await _favorites.GetFavoriteAlbumsAsync();
        var realGroupId = _library.Read(c => c.Scalar<long>("SELECT id FROM release_group WHERE mbid = @m", ("@m", realRgMbid)));
        var localGroupCount = _library.Read(c => c.Scalar<long>("SELECT count(*) FROM release_group WHERE local_key IS NOT NULL"));

        Assert.Multiple(() =>
        {
            Assert.That(allReleases, Has.Count.EqualTo(2));
            Assert.That(allReleases.Select(r => r.ReleaseGroupMbid), Has.All.EqualTo(realRgMbid));
            Assert.That(localGroupCount, Is.Zero, "Local group was reconciled into the genuine MusicBrainz release group.");
            Assert.That(_favorites.IsAlbumFavorite(realGroupId), Is.True);
            Assert.That(_favorites.IsReleaseFavorite(allReleases[0].Id), Is.True, "First edition retains ♥.");
            Assert.That(_favorites.IsReleaseFavorite(allReleases[1].Id), Is.True, "Second tagged edition shares the reconciled ♥.");
            Assert.That(favAlbums, Has.Count.EqualTo(1));
            Assert.That(favAlbums[0].LikedAtUtc, Is.EqualTo(likedAt), "Original ♥ timestamp preserved across reconciliation.");
        });
    }

    [AvaloniaTest]
    public async Task AsyncInitialLoading_DoesNotBlockBeforeWriterReady_AndNotifiesBoundViewModelWhenLoaded()
    {
        var p1 = _library.Lib("AsyncLoad", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [5, 6]);
        var trackId = (await _library.IndexAsync(p1, new TagSnapshot { Title = "Ночь", Artists = ["Кино"], Album = "Ночь", TrackNumber = 1 })).TrackId!.Value;
        await _favorites.ToggleAsync(trackId, PlaybackSurfaces.Tracks);

        // Open a second FavoritesService over the same database WITHOUT calling EnsureLoadedAsync first!
        using var coldFavorites = new FavoritesService(_library.Writer, _signals, _library.Events);
        var announcer = new CapturingAnnouncer();
        using var vm = new FavoriteStateViewModel(coldFavorites, announcer);
        var loadedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coldFavorites.Changed += (_, _) => loadedTcs.TrySetResult();

        // Binding synchronously reads memory only (returns false immediately, kicks off async load after Writer.Ready).
        vm.BindTrack(trackId);
        await loadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(coldFavorites.IsTrackFavorite(trackId), Is.True);
            Assert.That(vm.IsFavorite, Is.True, "Bound view model updated automatically when async load completed.");
            Assert.That(announcer.Messages, Is.Empty, "Initial load update does not emit a spurious toggle announcement.");
        });
    }

    [AvaloniaTest]
    public async Task FavoriteStateViewModel_RebindingWhileToggleAddOrRemoveIsPending_DoesNotOverwriteOrAnnounceNewTrack()
    {
        var gatedFavorites = new GatedFavoritesService();
        var announcer = new CapturingAnnouncer();
        var haptics = new DesignBehaviorTests.Feedback();
        using var vm = new FavoriteStateViewModel(gatedFavorites, announcer, haptics);

        // 1. Toggle started on Track A (100), then playback advances to Track B (200, unliked) before Toggle completes!
        vm.BindTrack(100);
        var pendingToggle = vm.ToggleAsync();
        vm.BindTrack(200);
        gatedFavorites.CompleteNext(new FavoriteChangeResult(IsFavorite: true, Changed: true));
        await pendingToggle;

        Assert.Multiple(() =>
        {
            Assert.That(vm.TrackId, Is.EqualTo(200));
            Assert.That(vm.IsFavorite, Is.False, "Track B must not inherit Track A's Toggle result.");
            Assert.That(announcer.Messages, Is.Empty);
            Assert.That(haptics.Events, Is.Empty);
        });

        // 2. AddFromDoubleTap started on Track B (200), rebound to Track C (300, unliked) before Add completes!
        var pendingAdd = vm.AddFromDoubleTapAsync();
        vm.BindTrack(300);
        gatedFavorites.CompleteNext(new FavoriteChangeResult(IsFavorite: true, Changed: true));
        await pendingAdd;

        Assert.Multiple(() =>
        {
            Assert.That(vm.TrackId, Is.EqualTo(300));
            Assert.That(vm.IsFavorite, Is.False, "Track C must not inherit Track B's double-tap Add result.");
            Assert.That(announcer.Messages, Is.Empty);
            Assert.That(haptics.Events, Is.Empty);
        });

        // 3. RemoveFromMenu started on liked Track D (400), rebound to liked Track E (500) before Remove completes!
        gatedFavorites.LikedTracks.Add(400);
        gatedFavorites.LikedTracks.Add(500);
        vm.BindTrack(400);
        Assert.That(vm.IsFavorite, Is.True);

        var pendingRemove = vm.RemoveFromMenuAsync();
        vm.BindTrack(500);
        Assert.That(vm.IsFavorite, Is.True);

        gatedFavorites.LikedTracks.Remove(400);
        var expectedToken = Guid.NewGuid();
        gatedFavorites.CompleteNext(new FavoriteChangeResult(IsFavorite: false, Changed: true, UndoToken: expectedToken));
        var returnedToken = await pendingRemove;

        Assert.Multiple(() =>
        {
            Assert.That(returnedToken, Is.EqualTo(expectedToken));
            Assert.That(vm.TrackId, Is.EqualTo(500));
            Assert.That(vm.IsFavorite, Is.True, "Liked Track E must not show Track D's removed state.");
            Assert.That(announcer.Messages, Is.Empty);
        });
    }

    private sealed class GatedFavoritesService : IFavoritesService
    {
        private readonly Queue<TaskCompletionSource<FavoriteChangeResult>> _pending = [];

        public HashSet<long> LikedTracks { get; } = [];

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public async Task AddManyAsync(IReadOnlyList<long> tracks, string surface)
        {
            foreach (var id in tracks) await AddAsync(id,surface);
        }

        public Task EnsureLoadedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool IsRecordingFavorite(long recordingId) => false;

        public bool IsTrackFavorite(long trackId) => LikedTracks.Contains(trackId);

        public bool IsAlbumFavorite(long releaseGroupId) => false;

        public bool IsReleaseFavorite(long releaseId) => false;

        public Task<FavoriteChangeResult> ToggleAsync(long trackId, string surface, CancellationToken cancellationToken = default) => Enqueue();

        public Task<FavoriteChangeResult> AddAsync(long trackId, string surface, CancellationToken cancellationToken = default) => Enqueue();

        public Task<FavoriteChangeResult> RemoveAsync(long trackId, CancellationToken cancellationToken = default) => Enqueue();

        public Task<FavoriteChangeResult> ToggleAlbumAsync(long releaseGroupId, string surface, CancellationToken cancellationToken = default) => Enqueue();

        public Task<FavoriteChangeResult> ToggleReleaseAsync(long releaseId, string surface, CancellationToken cancellationToken = default) => Enqueue();

        public Task<bool> UndoAsync(Guid undoToken, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<IReadOnlyList<FavoriteTrackRow>> GetFavoriteTracksAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FavoriteTrackRow>>([]);

        public Task<IReadOnlyList<FavoriteAlbumRow>> GetFavoriteAlbumsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FavoriteAlbumRow>>([]);

        public void CompleteNext(FavoriteChangeResult result) => _pending.Dequeue().SetResult(result);

        private Task<FavoriteChangeResult> Enqueue()
        {
            var tcs = new TaskCompletionSource<FavoriteChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Enqueue(tcs);
            return tcs.Task;
        }
    }

    private sealed class CapturingAnnouncer : IAccessibilityAnnouncer
    {
        public List<string> Messages { get; } = [];

        public void Announce(string message) => Messages.Add(message);
    }

    private sealed class NoContinue : PocketMusic.Core.Playback.Journal.IContinueProvider
    {
        public IReadOnlyList<PocketMusic.Core.Playback.Journal.ContinueItem> Items => [];

        public event EventHandler<IReadOnlyList<PocketMusic.Core.Playback.Journal.ContinueItem>>? Changed { add { } remove { } }

        public Task<IReadOnlyList<PocketMusic.Core.Playback.Journal.ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default) => Task.FromResult(Items);

        public Task<long?> GetPlaceAsync(PocketMusic.Core.Playback.Journal.ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);

        public Task<bool> ResumeAsync(PocketMusic.Core.Playback.Journal.ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
