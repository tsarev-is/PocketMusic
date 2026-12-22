using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Tests.Library;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// End-to-end unit tests for <see cref="ResumePointStore"/>, <see cref="ContinueService"/>, and
/// <see cref="PlaybackCoordinator"/> integration and coordinator-driven journal events.
/// </summary>
public sealed class ContinueTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _library.DisposeAsync();
    }

    [Test]
    public async Task SwitchFromAlbumATrack3At1m20sToPlaylistP_KeepsAlbumAPositionAndManualTrackShiftsToTrack4()
    {
        using var rig = await CreateRigAsync();
        var albumA = await CreateAlbumAsync("Альбом A", trackCount: 5);
        var playlistTracks = await CreateAlbumAsync("Для плейлиста", trackCount: 3);
        rig.Playlists.Set(10, "Плейлист P", playlistTracks.TrackIds);

        // Play Album A starting at track 3 (index 2) and listen to 1:20 (80_000 ms).
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, albumA.ReleaseId.ToString(CultureInfo.InvariantCulture), "Альбом A"),
            albumA.TrackIds,
            StartIndex: 2));
        rig.AdvancePlaybackSeconds(80);

        // Switch to Playlist P.
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Playlist, "10", "Плейлист P"),
            playlistTracks.TrackIds,
            StartIndex: 0));
        rig.AdvancePlaybackSeconds(10);
        await rig.FlushAsync();

        var pointA = await rig.ResumeRepo.GetAsync(ResumeObjectType.Album, albumA.ReleaseId);
        Assert.Multiple(() =>
        {
            Assert.That(pointA, Is.Not.Null);
            Assert.That(pointA!.TrackId, Is.EqualTo(albumA.TrackIds[2]));
            Assert.That(pointA.PositionMs, Is.InRange(70_000L, 80_000L));
            Assert.That(pointA.Finished, Is.False);
        });

        // Now play Album A from track 3 (index 2), insert manual track X via PlayNext, and let track 3 complete!
        var extra = await CreateAlbumAsync("Одиночный", trackCount: 1);
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, albumA.ReleaseId.ToString(CultureInfo.InvariantCulture), "Альбом A"),
            albumA.TrackIds,
            StartIndex: 2));
        await rig.Playback.PlayNext([extra.TrackIds[0]]);
        rig.Player.PositionMs = 180_000;
        rig.Coordinator.OnEnded(); // Track 3 finishes naturally -> advances to manual track X!

        // Listen 45s into manual track X: Album A's resume point must stay at 0:00 of track 4!
        Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(extra.TrackIds[0]));
        rig.AdvancePlaybackSeconds(45);
        await rig.FlushAsync();

        var afterManual = await rig.ResumeRepo.GetAsync(ResumeObjectType.Album, albumA.ReleaseId);
        Assert.Multiple(() =>
        {
            Assert.That(afterManual!.TrackId, Is.EqualTo(albumA.TrackIds[3]));
            Assert.That(afterManual.SourceIndex, Is.EqualTo(3));
            Assert.That(afterManual.PositionMs, Is.Zero);
            Assert.That(afterManual.Finished, Is.False);
        });
    }

    [Test]
    public async Task QueueFromFavorites_StoresQueueObjectWithSourceTrackListAndPosition()
    {
        using var rig = await CreateRigAsync();
        var fav = await CreateAlbumAsync("Избранные", trackCount: 4);
        var album = await CreateAlbumAsync("Другой альбом", trackCount: 2);

        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Favorites, null, "Любимое"),
            fav.TrackIds,
            StartIndex: 1));
        rig.AdvancePlaybackSeconds(55);

        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, album.ReleaseId.ToString(CultureInfo.InvariantCulture), "Другой альбом"),
            album.TrackIds,
            StartIndex: 0));
        await rig.FlushAsync();

        var queuePoint = await rig.ResumeRepo.GetAsync(ResumeObjectType.Queue, 0);
        Assert.Multiple(() =>
        {
            Assert.That(queuePoint, Is.Not.Null);
            Assert.That(queuePoint!.TrackId, Is.EqualTo(fav.TrackIds[1]));
            Assert.That(queuePoint.PositionMs, Is.EqualTo(55_000));
            Assert.That(queuePoint.SourceTrackIds, Is.EqualTo(fav.TrackIds));
        });
    }

    [Test]
    public async Task ContinueFeed_EmptyOnFreshInstall_LimitsTo6_DeduplicatesOnReplay_AndFiltersDeletedHiddenTrashedMissing()
    {
        using var rig = await CreateRigAsync();
        var notifications = new List<IReadOnlyList<ContinueItem>>();
        rig.Continue.Changed += (_, items) => notifications.Add(items);

        // Fresh install: nothing played yet.
        Assert.That(await rig.Continue.GetRecentAsync(), Is.Empty);

        // Play 6 albums and 2 playlists (8 objects total).
        var albums = new List<(long ReleaseId, IReadOnlyList<long> TrackIds)>();
        for (var i = 1; i <= 6; i++)
        {
            albums.Add(await CreateAlbumAsync($"Альбом {i}", trackCount: 2));
        }

        var plTracks1 = await CreateAlbumAsync("Плейлист База 1", trackCount: 2);
        var plTracks2 = await CreateAlbumAsync("Плейлист База 2", trackCount: 2);
        rig.Playlists.Set(101, "Плейлист 1", plTracks1.TrackIds);
        rig.Playlists.Set(102, "Плейлист 2", plTracks2.TrackIds);

        foreach (var (releaseId, tracks) in albums)
        {
            await rig.Playback.PlayContext(new QueueContext(
                new QueueSource(PlaybackSurfaces.Album, releaseId.ToString(CultureInfo.InvariantCulture)),
                tracks));
            rig.AdvancePlaybackSeconds(10);
        }

        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Playlist, "101", "Плейлист 1"),
            plTracks1.TrackIds));
        rig.AdvancePlaybackSeconds(10);

        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Playlist, "102", "Плейлист 2"),
            plTracks2.TrackIds));
        rig.AdvancePlaybackSeconds(10);
        await rig.FlushAsync();

        // Order of recency so far: Плейлист 2, Плейлист 1, Альбом 6, Альбом 5, Альбом 4, Альбом 3 (top 6 of 8).
        var top6 = await rig.Continue.GetRecentAsync();
        Assert.Multiple(() =>
        {
            Assert.That(top6, Has.Count.EqualTo(6));
            Assert.That(top6.Select(i => i.Title), Is.EqualTo(new[]
            {
                "Плейлист 2", "Плейлист 1", "Альбом 6", "Альбом 5", "Альбом 4", "Альбом 3",
            }));
        });

        // Replay the 5th item (Альбом 4) -> moves to #1 without duplicating!
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, albums[3].ReleaseId.ToString(CultureInfo.InvariantCulture)),
            albums[3].TrackIds));
        rig.AdvancePlaybackSeconds(5);
        await rig.FlushAsync();

        var afterReplay = await rig.Continue.GetRecentAsync();
        Assert.Multiple(() =>
        {
            Assert.That(afterReplay, Has.Count.EqualTo(6));
            Assert.That(afterReplay[0].Title, Is.EqualTo("Альбом 4"));
            Assert.That(afterReplay.Count(i => i.Title == "Альбом 4"), Is.EqualTo(1));
        });

        // Delete Плейлист 2, hide Альбом 6, trash all tracks of Альбом 5 -> they disappear and older valid albums fill up to 6!
        rig.Playlists.Delete(102);
        await _library.Commands.HideReleaseAsync(albums[5].ReleaseId);
        await _library.Commands.TrashReleaseAsync(albums[4].ReleaseId);

        var afterRemovals = await rig.Continue.GetRecentAsync();
        Assert.Multiple(() =>
        {
            Assert.That(afterRemovals.Select(i => i.Title), Does.Not.Contain("Плейлист 2"));
            Assert.That(afterRemovals.Select(i => i.Title), Does.Not.Contain("Альбом 6"));
            Assert.That(afterRemovals.Select(i => i.Title), Does.Not.Contain("Альбом 5"));
            Assert.That(afterRemovals.Select(i => i.Title), Is.EqualTo(new[]
            {
                "Альбом 4", "Плейлист 1", "Альбом 3", "Альбом 2", "Альбом 1",
            }));
            Assert.That(notifications, Is.Not.Empty);
        });
    }

    [Test]
    public async Task ResumePlayback_MiddleOfAlbum_FinishedAlbum_RemovedPlaylistTrack_AndShuffleEnabled()
    {
        using var rig = await CreateRigAsync();
        var album = await CreateAlbumAsync("Группа крови", trackCount: 5);
        var manualExtra = await CreateAlbumAsync("Ручной", trackCount: 1);

        // 1. Play Album track 3 (index 2) to 1:20 (80_000 ms), switch away, add a manual track, then Resume Album!
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, album.ReleaseId.ToString(CultureInfo.InvariantCulture), "Группа крови"),
            album.TrackIds,
            StartIndex: 2));
        rig.AdvancePlaybackSeconds(80);

        var other = await CreateAlbumAsync("Другой", trackCount: 2);
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, other.ReleaseId.ToString(CultureInfo.InvariantCulture), "Другой"),
            other.TrackIds));
        await rig.Playback.PlayNext([manualExtra.TrackIds[0]]);
        await rig.FlushAsync();

        var resumed = await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Album, album.ReleaseId));
        var stateAfterResume = rig.Coordinator.State;
        await rig.FlushAsync();

        Assert.Multiple(() =>
        {
            Assert.That(resumed, Is.True);
            Assert.That(stateAfterResume.Queue.Current!.TrackId, Is.EqualTo(album.TrackIds[2]));
            Assert.That(rig.Player.PositionMs, Is.InRange(70_000L, 80_000L));
            // Manual upcoming entry is preserved ahead of tracks 4 and 5!
            Assert.That(stateAfterResume.Queue.Upcoming.Select(e => e.TrackId),
                Is.EqualTo(new[] { manualExtra.TrackIds[0], album.TrackIds[3], album.TrackIds[4] }));
            // Journal origin records surface = "continue", initiated_by = "user".
            Assert.That(stateAfterResume.Queue.Current.EffectiveOrigin,
                Is.EqualTo(new QueueOrigin(PlaybackSurfaces.Continue, album.ReleaseId.ToString(CultureInfo.InvariantCulture), PlaybackInitiator.User)));
        });

        // 2. Finished album restarts from first track at 0:00!
        await rig.Playback.Clear();
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, album.ReleaseId.ToString(CultureInfo.InvariantCulture), "Группа крови"),
            album.TrackIds,
            StartIndex: 4));
        rig.Player.PositionMs = 180_000;
        rig.Coordinator.OnEnded();
        await rig.FlushAsync();

        var finishedPoint = await rig.ResumeRepo.GetAsync(ResumeObjectType.Album, album.ReleaseId);
        Assert.That(finishedPoint!.Finished, Is.True);

        await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Album, album.ReleaseId));
        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(album.TrackIds[0]));
            Assert.That(rig.Player.PositionMs, Is.Zero);
        });

        // 3. Playlist with saved track removed -> starts from next track in playlist at 0:00!
        var plPool = await CreateAlbumAsync("Пул плейлиста", trackCount: 25);
        rig.Playlists.Set(55, "Вечерний", plPool.TrackIds);
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Playlist, "55", "Вечерний"),
            plPool.TrackIds,
            StartIndex: 2));
        rig.AdvancePlaybackSeconds(42);
        await rig.FlushAsync();

        // Remove saved track (index 2) from playlist -> former index 3 becomes next track.
        var withoutSaved = plPool.TrackIds.Where((_, idx) => idx != 2).ToArray();
        rig.Playlists.Set(55, "Вечерний", withoutSaved);

        await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Playlist, 55));
        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(plPool.TrackIds[3]));
            Assert.That(rig.Player.PositionMs, Is.Zero);
        });

        // 4. Shuffle enabled on player when continuing playlist -> saved track plays at saved position, remainder is shuffled!
        rig.Playlists.Set(56, "Шаффл-плейлист", plPool.TrackIds);
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Playlist, "56", "Шаффл-плейлист"),
            plPool.TrackIds,
            StartIndex: 4));
        rig.AdvancePlaybackSeconds(65);
        await rig.FlushAsync();

        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, other.ReleaseId.ToString(CultureInfo.InvariantCulture)),
            other.TrackIds));
        await rig.Playback.SetShuffle(true);
        await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Playlist, 56));

        var expectedRemainder = plPool.TrackIds.Skip(5).ToArray();
        var actualUpcoming = rig.Coordinator.State.Queue.Upcoming.Select(e => e.TrackId).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Shuffle, Is.True);
            Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(plPool.TrackIds[4]));
            Assert.That(rig.Player.PositionMs, Is.EqualTo(65_000));
            Assert.That(actualUpcoming, Is.EquivalentTo(expectedRemainder));
            Assert.That(actualUpcoming, Is.Not.EqualTo(expectedRemainder));
        });
    }

    [Test]
    public async Task CoordinatorWithListeningJournal_RecordsSeekPreviousNextSleepTimerAndStopThroughPorts()
    {
        using var rig = await CreateRigAsync();
        var album = await CreateAlbumAsync("Тестовый альбом", trackCount: 3);

        // Start track 1, play 0..60s, seek back to 30s, play 30..90s (unique = 90s), press Next -> skip_next!
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, album.ReleaseId.ToString(CultureInfo.InvariantCulture)),
            album.TrackIds,
            StartIndex: 0));
        rig.AdvancePlaybackSeconds(60);
        await rig.Playback.SeekTo(30_000);
        rig.AdvancePlaybackSeconds(60);
        await rig.Playback.Next();

        // Track 2: play 20s, press Previous (> 3s -> restarts track 2, same event!), play 10s, sleep timer expires!
        rig.AdvancePlaybackSeconds(20);
        await rig.Playback.Previous();
        Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(album.TrackIds[1]));
        rig.AdvancePlaybackSeconds(10);
        rig.Coordinator.SetDebugTimer(TimeSpan.FromSeconds(5));
        rig.AdvancePlaybackSeconds(5);

        await rig.FlushAsync();
        var events = await rig.EventsRepo.GetAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[0].TrackId, Is.EqualTo(album.TrackIds[0]));
            Assert.That(events[0].EndReason, Is.EqualTo(PlayEndReason.SkipNext));
            Assert.That(events[0].PlayedMs, Is.EqualTo(90_000));
            Assert.That(events[0].MaxPosMs, Is.EqualTo(90_000));
            Assert.That(events[0].InitiatedBy, Is.EqualTo("user"));

            Assert.That(events[1].TrackId, Is.EqualTo(album.TrackIds[1]));
            Assert.That(events[1].EndReason, Is.EqualTo(PlayEndReason.Stop));
            Assert.That(events[1].PlayedMs, Is.EqualTo(20_000)); // [0..20s) merged with [0..15s) = 20s!
            Assert.That(events[1].InitiatedBy, Is.EqualTo("auto"));
        });
    }

    [Test]
    public async Task DatabaseContinuePlaylistSource_ReturnsNullForAbsentPlaylist_AndResolvesSavedTracks()
    {
        var sqlPlaylists = new DatabaseContinuePlaylistSource(_library.Database);
        Assert.That(await sqlPlaylists.GetPlaylistAsync(1), Is.Null);

        var album = await CreateAlbumAsync("Для SQL плейлиста", trackCount: 3);
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist (id, name) VALUES (7, 'Утренний')");
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (7, 0, @t0), (7, 1, @t1)",
                ("@t0", album.TrackIds[0]), ("@t1", album.TrackIds[2]));
        });

        var info = await sqlPlaylists.GetPlaylistAsync(7);
        Assert.Multiple(() =>
        {
            Assert.That(info, Is.Not.Null);
            Assert.That(info!.Title, Is.EqualTo("Утренний"));
            Assert.That(info.TrackIds, Is.EqualTo(new[] { album.TrackIds[0], album.TrackIds[2] }));
        });
    }

    [Test]
    public async Task ContinueWithAlreadyConnectedLooperAffineController_DispatchesCommandSubmissionToApplicationLooper()
    {
        using var rig = await CreateRigAsync();
        var album = await CreateAlbumAsync("Альбом Looper", trackCount: 3);

        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, album.ReleaseId.ToString(CultureInfo.InvariantCulture), "Альбом Looper"),
            album.TrackIds,
            StartIndex: 1));
        rig.AdvancePlaybackSeconds(42);
        await rig.FlushAsync();

        // Spin up a real single-threaded application looper that enforces Media3-style verifyApplicationThread() on every controller call!
        using var looper = new DedicatedApplicationLooper();
        var affineTransport = new LooperAffinePlaybackService(rig.Coordinator, looper);

        // Pre-connect the controller BEFORE calling ContinueService.ResumeAsync!
        await affineTransport.ConnectAsync();
        Assert.That(affineTransport.ConnectCount, Is.EqualTo(1));

        using var looperContinue = new ContinueService(
            _library.Database,
            rig.ResumeRepo,
            rig.ResumeStore,
            _library.Events,
            rig.Playlists,
            new LibraryPlaybackCatalogue(_library.Database, _library.Storage, _library.Scanner, new Core.Platform.LocalFileSystem()),
            affineTransport,
            NullLogger<ContinueService>.Instance,
            _library.Storage);

        // ResumeAsync awaits async SQLite reads (ConfigureAwait(false) -> ThreadPool worker thread) and then calls PlayContext on the already-connected controller!
        var resumed = await looperContinue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Album, album.ReleaseId));
        Assert.Multiple(() =>
        {
            Assert.That(resumed, Is.True);
            Assert.That(affineTransport.ConnectCount, Is.EqualTo(1), "Reused the already-connected controller.");
            Assert.That(affineTransport.SubmittedCommands, Is.EqualTo(1));
            Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(album.TrackIds[1]));
            Assert.That(rig.Player.PositionMs, Is.InRange(35_000L, 42_000L));
        });
    }

    [Test]
    public async Task ContinueStorageAccess_RevocationEmptiesFeedAndBlocksResume_AndRestorationRefreshesFeed()
    {
        using var rig = await CreateRigAsync();
        var album = await CreateAlbumAsync("Доступ к памяти", trackCount: 2);

        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, album.ReleaseId.ToString(CultureInfo.InvariantCulture), "Доступ к памяти"),
            album.TrackIds,
            StartIndex: 0));
        rig.AdvancePlaybackSeconds(25);
        rig.Coordinator.Pause();
        await rig.FlushAsync();

        var initialFeed = await rig.Continue.GetRecentAsync();
        Assert.That(initialFeed, Has.Count.EqualTo(1));

        var changedWaiter = new TaskCompletionSource<IReadOnlyList<ContinueItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, IReadOnlyList<ContinueItem> items) => changedWaiter.TrySetResult(items);
        rig.Continue.Changed += OnChanged;

        // Revoke all-files access -> Changed fires with empty feed and ResumeAsync returns false without installing an empty window!
        _library.Storage.HasCollectionAccess = false;
        _library.Storage.RaiseChanged();
        var revokedItems = await changedWaiter.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resumeWhileRevoked = await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Album, album.ReleaseId));

        Assert.Multiple(() =>
        {
            Assert.That(revokedItems, Is.Empty);
            Assert.That(rig.Continue.Items, Is.Empty);
            Assert.That(resumeWhileRevoked, Is.False);
        });

        // Restore access -> Changed fires with the restored album and ResumeAsync succeeds!
        rig.Continue.Changed -= OnChanged;
        var restoredWaiter = new TaskCompletionSource<IReadOnlyList<ContinueItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Continue.Changed += (_, items) => restoredWaiter.TrySetResult(items);

        _library.Storage.HasCollectionAccess = true;
        _library.Storage.RaiseChanged();
        var restoredItems = await restoredWaiter.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resumeAfterRestore = await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Album, album.ReleaseId));

        Assert.Multiple(() =>
        {
            Assert.That(restoredItems, Has.Count.EqualTo(1));
            Assert.That(resumeAfterRestore, Is.True);
        });
    }

    [Test]
    public async Task PreservedSourceIndices_PlaylistWithLeadingMissingTrack_ResumingBCheckpointRemovingBResumesCNotA()
    {
        using var rig = await CreateRigAsync();
        var tracks = await CreateAlbumAsync("Индексы плейлиста", trackCount: 4);
        var missingTrack = tracks.TrackIds[0];
        var trackA = tracks.TrackIds[1];
        var trackB = tracks.TrackIds[2];
        var trackC = tracks.TrackIds[3];

        // Delete missingTrack's file so playlist [missing, A, B, C] filters out index 0 during resumption.
        var missingRow = (await _library.Queries.GetTrackAsync(missingTrack))!;
        File.Delete(missingRow.PlayablePath!);

        rig.Playlists.Set(77, "Плейлист [missing, A, B, C]", [missingTrack, trackA, trackB, trackC]);

        // Seed resume_point at B (original playlist index 2, position 30_000 ms).
        await rig.ResumeRepo.UpsertAsync(new ResumePointRecord(
            ResumeObjectType.Playlist, 77, trackB, SourceIndex: 2, PositionMs: 30_000, Finished: false, null, 1_000_000));

        // 1. Resume playlist -> plays B from filtered list [A, B, C], then checkpoint 15s later (must preserve SourceIndex == 2, NOT 1!).
        Assert.That(await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Playlist, 77)), Is.True);
        Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(trackB));
        rig.AdvancePlaybackSeconds(15);
        await rig.FlushAsync();

        var checkpointed = await rig.ResumeRepo.GetAsync(ResumeObjectType.Playlist, 77);
        Assert.That(checkpointed!.SourceIndex, Is.EqualTo(2), "Original playlist index 2 preserved across filtered resumption checkpoint.");

        // 2. Remove B from the playlist -> playlist is now [missing, A, C]; resume again -> must start C (now at index 2), NOT A!
        rig.Playlists.Set(77, "Плейлист [missing, A, C]", [missingTrack, trackA, trackC]);
        Assert.That(await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Playlist, 77)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(trackC));
            Assert.That(rig.Player.PositionMs, Is.Zero);
        });
    }

    [Test]
    public async Task ClearingUpcomingEntriesHalfwayThroughAlbumAndFinishingCurrentTrack_SavesNextAlbumTrackNotFinished()
    {
        using var rig = await CreateRigAsync();
        var album = await CreateAlbumAsync("Половина альбома", trackCount: 4);

        // Start 4-track album at track 2 (index 1), clear upcoming tracks [3, 4], and allow track 2 to finish naturally!
        await rig.Playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, album.ReleaseId.ToString(CultureInfo.InvariantCulture), "Половина альбома"),
            album.TrackIds,
            StartIndex: 1));
        rig.AdvancePlaybackSeconds(20);
        await rig.Playback.Clear();

        rig.Player.PositionMs = 180_000;
        rig.Coordinator.OnEnded();
        await rig.FlushAsync();

        var point = await rig.ResumeRepo.GetAsync(ResumeObjectType.Album, album.ReleaseId);
        Assert.Multiple(() =>
        {
            Assert.That(point, Is.Not.Null);
            Assert.That(point!.Finished, Is.False, "Clearing the playback queue must not mark the underlying album finished.");
            Assert.That(point.TrackId, Is.EqualTo(album.TrackIds[2]), "Saved track 3 (index 2) as next track of the album.");
            Assert.That(point.SourceIndex, Is.EqualTo(2));
            Assert.That(point.PositionMs, Is.Zero);
        });

        // Tapping Continue on the album starts at track 3 (NOT track 1!).
        Assert.That(await rig.Continue.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Album, album.ReleaseId)), Is.True);
        Assert.That(rig.Coordinator.State.Queue.Current!.TrackId, Is.EqualTo(album.TrackIds[2]));
    }

    [Test]
    public async Task QueueSourceTrackCache_BuildsOnceAcrossRepeatedCheckpoints_AndRetriesAfterFailedFirstWrite()
    {
        // Part 1: Repeated 5-second checkpoints on an unchanged queue build source_track_ids only once!
        using (var rig = await CreateRigAsync())
        {
            var tracks = await CreateAlbumAsync("Большая очередь", trackCount: 6);
            await rig.Playback.PlayContext(new QueueContext(
                new QueueSource(PlaybackSurfaces.Tracks, null, "Все треки"),
                tracks.TrackIds,
                StartIndex: 0));

            rig.AdvancePlaybackSeconds(30); // Triggers initial write + multiple 5s checkpoints!
            await rig.FlushAsync();

            Assert.That(rig.ResumeStore.QueueSourceRebuilds, Is.EqualTo(1));
        }

        // Part 2: If the first DB write fails (simulated SQLite write error via trigger), cache is NOT prematurely marked persisted, so retry writes source_track_ids!
        var retryDir = Path.Combine(Path.GetTempPath(), "pm-resume-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(retryDir);
        try
        {
            var db = new LibraryDatabase(Path.Combine(retryDir, "retry.db"));
            await using var writer = new LibraryDbWriter(db, NullLogger<LibraryDbWriter>.Instance);
            await writer.MigrateAsync(new MigrationRunner());
            await writer.ExecuteAsync(c => c.Execute(
                """
                CREATE TRIGGER fail_resume_once BEFORE INSERT ON resume_point
                BEGIN
                    SELECT RAISE(ABORT, 'simulated disk full');
                END;
                """));

            var repo = new ResumePointRepository(writer);
            var store = new ResumePointStore(repo, _library.Time, NullLogger<ResumePointStore>.Instance);

            var queue = PlaybackQueue.Empty.Start(new QueueContext(new QueueSource(PlaybackSurfaces.Tracks), [101, 102, 103]), new HashSet<long>(), replace: true, seed: 1);

            // First checkpoint hits the failing trigger -> throws inside ChainWriteAsync, leaving cache uncommitted!
            store.OnSnapshotSaved(new PlaybackSnapshot(queue, 5_000));
            await store.FlushAsync();

            // Clear the write fault and send the next 5s checkpoint on the exact same queue -> must persist source_track_ids!
            await writer.ExecuteAsync(c => c.Execute("DROP TRIGGER fail_resume_once;"));
            store.OnSnapshotSaved(new PlaybackSnapshot(queue, 10_000));
            await store.FlushAsync();

            var saved = await repo.GetAsync(ResumeObjectType.Queue, 0);
            Assert.Multiple(() =>
            {
                Assert.That(saved, Is.Not.Null);
                Assert.That(saved!.PositionMs, Is.EqualTo(10_000));
                Assert.That(saved.SourceTrackIds, Is.EqualTo(new long[] { 101, 102, 103 }));
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(retryDir))
            {
                Directory.Delete(retryDir, recursive: true);
            }
        }
    }

    private async Task<(long ReleaseId, IReadOnlyList<long> TrackIds)> CreateAlbumAsync(string albumTitle, int trackCount)
    {
        for (var i = 1; i <= trackCount; i++)
        {
            var path = _library.Lib(albumTitle, $"{i:00}.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [1, 2, 3, (byte)i]);
            await _library.IndexAsync(path, new TagSnapshot
            {
                Title = $"{albumTitle} — Трек {i}",
                Artists = ["Кино"],
                Album = albumTitle,
                TrackNumber = i,
                DurationMs = 180_000,
            });
        }

        var release = (await _library.Queries.GetReleasesAsync()).Single(r => r.Title == albumTitle);
        var tracks = await _library.Queries.GetReleaseTracksAsync(release.Id);
        return (release.Id, tracks.Select(t => t.Id).ToArray());
    }

    [Test]
    public async Task ContinueKeepsTheExactMixTrackAndPositionAfterItsPlaylistHasBeenCompacted()
    {
        using var rig = await CreateRigAsync();
        var (release, tracks) = await CreateAlbumAsync("Рок", 18);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime)
            VALUES (101,'one','folder','a','image/png'),(102,'two','folder','b','image/png');
            UPDATE release SET artwork_id=101 WHERE id=@release;
            UPDATE file SET artwork_id=102;
            """, ("@release", release)));
        var store = new EditionStore(_library.Writer, _library.Time);
        var day = DateOnly.FromDateTime(_library.Time.GetLocalNow().DateTime);
        async Task Publish(int n)
        {
            var rows = tracks.Skip(n).Take(EditionGenerators.MixMinimum).Select(id => new DraftRow(new ExposureEntry("library", 1, null, null, id), id)).ToArray();
            await store.PublishAsync([new EditionDraft(EditionCatalog.Mix, 1, day.AddDays(n), rows)]);
        }

        await Publish(0);
        var old = (await store.OpenAsync((await store.StateAsync(EditionCatalog.Mix, 1)).IssueId!.Value))!;
        await rig.Playback.PlayContext(new(EditionCatalog.Source(old), tracks.Take(3).ToArray(), StartIndex: 1));
        rig.AdvancePlaybackSeconds(35);
        await rig.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [tracks[5]]));
        await rig.FlushAsync();
        for (int n = 1; n <= 3; n++)
        {
            _library.Time.Advance(TimeSpan.FromDays(1));
            await Publish(n);
        }
        Assert.That((await store.OpenAsync(old.Id))!.PlaylistId, Is.Null);
        var item = (await rig.Continue.GetRecentAsync()).Single(i => i.ObjectType == ResumeObjectType.Edition);
        Assert.That(item.ArtworkId, Is.EqualTo(101));
        Assert.That((await store.CoversAsync(old.Id)).First(), Is.EqualTo(item.ArtworkId));
        Assert.That((item.Title, item.ObjectId, item.TrackId, item.PositionMs), Is.EqualTo(("Микс 1", old.Id, tracks[1], 35000L)));
        Assert.That(await rig.Continue.ResumeAsync(item.Target), Is.True);
        Assert.That(rig.Playback.State.Queue.Source, Is.EqualTo(EditionCatalog.Source(old)));
        Assert.That(rig.Playback.State.Queue.Current!.TrackId, Is.EqualTo(tracks[1]));
        Assert.That(rig.Playback.PositionMs, Is.EqualTo(35000));
        await rig.FlushAsync();
    }

    [Test]
    public async Task AMixWhoseLastRowsAreDislikedIsFinishedWithTheLastTrackBeforeThem()
    {
        using var rig = await CreateRigAsync();
        var (_, tracks) = await CreateAlbumAsync("Рок", 18);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO taste_signal(action_id,kind,target_type,target_id,created_at_utc,surface,context_track_id)
            SELECT 'a'||id,'less_like','recording',recording_id,1,'x',id FROM track WHERE id IN (@a,@b);
            """, ("@a", tracks[1]), ("@b", tracks[2])));
        var store = new EditionStore(_library.Writer, _library.Time);
        var day = DateOnly.FromDateTime(_library.Time.GetLocalNow().DateTime);
        var rows = tracks.Take(EditionGenerators.MixMinimum).Select(id => new DraftRow(new ExposureEntry("library", 1, null, null, id), id)).ToArray();
        await store.PublishAsync([new EditionDraft(EditionCatalog.Mix, 1, day, rows)]);
        var mix = (await store.OpenAsync((await store.StateAsync(EditionCatalog.Mix, 1)).IssueId!.Value))!;
        await rig.Playback.PlayContext(new(EditionCatalog.Source(mix), tracks.Take(3).ToArray()) { AsWhole = true });
        rig.AdvancePlaybackSeconds(35);

        rig.Player.PositionMs = 180_000;
        rig.Coordinator.OnEnded();
        await rig.FlushAsync();

        Assert.That((await rig.ResumeRepo.GetAsync(ResumeObjectType.Edition, mix.Id))!.Finished, Is.True);
    }

    [Test]
    public async Task TheTileOfAMixCallsItByTheNumberItsCardHas()
    {
        using var rig = await CreateRigAsync();
        var (_, tracks) = await CreateAlbumAsync("Рок", 18);
        var store = new EditionStore(_library.Writer, _library.Time);
        var day = DateOnly.FromDateTime(_library.Time.GetLocalNow().DateTime);
        var rows = tracks.Take(EditionGenerators.MixMinimum).Select(id => new DraftRow(new ExposureEntry("library", 1, null, null, id), id)).ToArray();

        // The second mix has no edition: the one of the fourth slot is the third card.
        await store.PublishAsync([.. new[] { 1, 3, 4 }.Select(slot => new EditionDraft(EditionCatalog.Mix, slot, day, rows))]);
        var card = (await store.HomeAsync(EditionCatalog.Mix)).Single(s => s.Slot == 4);
        Assert.That(card.Title, Is.EqualTo("Микс 3"));
        var mix = (await store.OpenAsync(card.IssueId!.Value))!;
        await rig.Playback.PlayContext(new(EditionCatalog.Source(mix), tracks.Take(3).ToArray(), StartIndex: 1));
        rig.AdvancePlaybackSeconds(35);
        await rig.Playback.PlayContext(new(new(PlaybackSurfaces.Tracks), [tracks[5]]));
        await rig.FlushAsync();

        var item = (await rig.Continue.GetRecentAsync()).Single(i => i.ObjectType == ResumeObjectType.Edition);
        Assert.That((item.Title, item.GeneratedSlot, item.ObjectId), Is.EqualTo(("Микс 3", 4, mix.Id)));
        await rig.FlushAsync();
    }

    private async Task<ContinueRig> CreateRigAsync()
    {
        var eventsRepo = new PlayEventRepository(_library.Writer);
        var resumeRepo = new ResumePointRepository(_library.Writer);
        var journal = new ListeningJournal(eventsRepo, _library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        var playlists = new InMemoryPlaylistSource();
        var resumeStore = new ResumePointStore(resumeRepo, _library.Time, NullLogger<ResumePointStore>.Instance, _library.Database, playlists);
        var snapshotStore = new PlaybackSnapshotStore(_library.Writer, _library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var catalogue = new LibraryPlaybackCatalogue(_library.Database, _library.Storage, _library.Scanner, new Core.Platform.LocalFileSystem());
        var player = new FakePlayer();
        var coordinator = new PlaybackCoordinator(
            player,
            catalogue,
            playlists: null,
            snapshotStore,
            _library.Time,
            NullLogger<PlaybackCoordinator>.Instance,
            journal: journal,
            resumePoints: resumeStore);
        var playback = new DirectPlaybackService(coordinator);
        var continueService = new ContinueService(
            _library.Database,
            resumeRepo,
            resumeStore,
            _library.Events,
            playlists,
            catalogue,
            playback,
            NullLogger<ContinueService>.Instance,
            _library.Storage, new EditionStore(_library.Writer, _library.Time));

        return new ContinueRig(_library, eventsRepo, resumeRepo, journal, resumeStore, player, coordinator, playback, playlists, continueService);
    }

    private sealed class ContinueRig(
        TempLibrary library,
        PlayEventRepository eventsRepo,
        ResumePointRepository resumeRepo,
        ListeningJournal journal,
        ResumePointStore resumeStore,
        FakePlayer player,
        PlaybackCoordinator coordinator,
        DirectPlaybackService playback,
        InMemoryPlaylistSource playlists,
        ContinueService continueService) : IDisposable
    {
        public PlayEventRepository EventsRepo => eventsRepo;

        public ResumePointRepository ResumeRepo => resumeRepo;

        public ListeningJournal Journal => journal;

        public ResumePointStore ResumeStore => resumeStore;

        public FakePlayer Player => player;

        public PlaybackCoordinator Coordinator => coordinator;

        public IPlaybackService Playback => playback;

        public InMemoryPlaylistSource Playlists => playlists;

        public ContinueService Continue => continueService;

        public void AdvancePlaybackSeconds(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                library.Time.Advance(TimeSpan.FromSeconds(1));
                if (player.IsPlaying)
                {
                    player.PositionMs += 1_000;
                }

                coordinator.Tick();
            }
        }

        public async Task FlushAsync()
        {
            await journal.FlushAsync();
            await resumeStore.FlushAsync();
            await library.Writer.ExecuteAsync(_ => { });
        }

        public void Dispose() => continueService.Dispose();
    }

    private sealed class InMemoryPlaylistSource : IContinuePlaylistSource
    {
        private readonly Dictionary<long, ContinuePlaylistInfo> _playlists = [];

        public event EventHandler? Changed;

        public void Set(long id, string title, IReadOnlyList<long> trackIds, long? artworkId = null)
        {
            _playlists[id] = new ContinuePlaylistInfo(id, title, trackIds, artworkId);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Delete(long id)
        {
            if (_playlists.Remove(id))
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        public Task<ContinuePlaylistInfo?> GetPlaylistAsync(long playlistId, CancellationToken cancellationToken = default)
            => Task.FromResult(_playlists.GetValueOrDefault(playlistId));
    }

    private sealed class DirectPlaybackService(PlaybackCoordinator coordinator) : IPlaybackService
    {
        public PlaybackState State => coordinator.State;

        public long PositionMs => coordinator.PositionMs;

        public event EventHandler<PlaybackState>? StateChanged
        {
            add => coordinator.StateChanged += value;
            remove => coordinator.StateChanged -= value;
        }

        public event EventHandler<PlaybackMessage>? Message
        {
            add => coordinator.Message += value;
            remove => coordinator.Message -= value;
        }

        public Task PlayContext(QueueContext context)
        {
            coordinator.PlayContext(context);
            return Task.CompletedTask;
        }

        public Task ReplaceQueue(QueueContext context)
        {
            coordinator.PlayContext(context, replace: true);
            return Task.CompletedTask;
        }

        public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null)
        {
            coordinator.Insert(trackIds, next: true, title);
            return Task.CompletedTask;
        }

        public Task AddToEnd(IReadOnlyList<long> trackIds)
        {
            coordinator.Insert(trackIds, next: false);
            return Task.CompletedTask;
        }

        public Task Remove(long entryId)
        {
            coordinator.Remove(entryId);
            return Task.CompletedTask;
        }

        public Task MoveUp(long entryId)
        {
            coordinator.MoveBy(entryId, -1);
            return Task.CompletedTask;
        }

        public Task MoveDown(long entryId)
        {
            coordinator.MoveBy(entryId, 1);
            return Task.CompletedTask;
        }

        public Task Move(long entryId, int upcomingIndex)
        {
            coordinator.Move(entryId, upcomingIndex);
            return Task.CompletedTask;
        }

        public Task Refill(QueueRefill refill) => Task.CompletedTask;

        public Task SetAutoplay(bool enabled) => Task.CompletedTask;

        public Task Clear()
        {
            coordinator.Clear();
            return Task.CompletedTask;
        }

        public Task JumpTo(long entryId)
        {
            coordinator.JumpTo(entryId);
            return Task.CompletedTask;
        }

        public Task SkipForReaction(long entryId)
        {
            coordinator.SkipForReaction(entryId);
            return Task.CompletedTask;
        }

        public Task Next()
        {
            coordinator.Next();
            return Task.CompletedTask;
        }

        public Task Previous()
        {
            coordinator.Previous();
            return Task.CompletedTask;
        }

        public Task SeekTo(long positionMs)
        {
            coordinator.SeekTo(positionMs);
            return Task.CompletedTask;
        }

        public Task Play()
        {
            coordinator.Play();
            return Task.CompletedTask;
        }

        public Task Pause()
        {
            coordinator.Pause();
            return Task.CompletedTask;
        }

        public Task SetShuffle(bool enabled)
        {
            coordinator.SetShuffle(enabled);
            return Task.CompletedTask;
        }

        public Task CycleRepeat()
        {
            coordinator.SetRepeat(coordinator.State.Queue.NextRepeat());
            return Task.CompletedTask;
        }

        public Task SetLoudness(LoudnessMode mode, double preampDb = 0)
        {
            coordinator.SetLoudness(mode, preampDb);
            return Task.CompletedTask;
        }

        public Task SetSleepTimer(SleepChoice choice)
        {
            coordinator.SetTimer(choice);
            return Task.CompletedTask;
        }

        public Task CancelSleepTimer()
        {
            coordinator.SetTimer(SleepChoice.Off);
            return Task.CompletedTask;
        }

        public Task ShowOutputSwitcher() => Task.CompletedTask;

        public Task Undo(Guid token)
        {
            coordinator.Undo(token);
            return Task.CompletedTask;
        }

        public Task SaveQueueAsPlaylist(string name) => coordinator.SaveQueueAsPlaylist(name);

        public Task Rescan() => coordinator.ScanLibraryAsync();
    }

    private sealed class FakePlayer : IPlaybackPlayer
    {
        public List<WindowItem> Items { get; private set; } = [];

        public int CurrentIndex { get; private set; } = -1;

        public long PositionMs { get; set; }

        public long? DurationMs => 180_000;

        public bool IsPlaying { get; set; }

        public bool WantsPlayback { get; private set; }

        public bool LoudnessAvailable => true;

        public void SetWindow(PlaybackWindow window, long positionMs)
        {
            Items = window.Items.ToList();
            CurrentIndex = window.CurrentIndex;
            PositionMs = positionMs;
        }

        public void AddItems(int index, IReadOnlyList<WindowItem> items)
        {
            Items.InsertRange(index, items);
            if (index <= CurrentIndex)
            {
                CurrentIndex += items.Count;
            }
        }

        public void RemoveItems(int start, int end)
        {
            Items.RemoveRange(start, end - start);
            if (start < CurrentIndex)
            {
                CurrentIndex -= end - start;
            }
        }

        public void Seek(int index, long positionMs)
        {
            CurrentIndex = index;
            PositionMs = positionMs;
        }

        public void Pause() => IsPlaying = WantsPlayback = false;

        public void Play() => IsPlaying = WantsPlayback = Items.Count > 0;

        public void SetRepeatOne(bool enabled)
        {
        }

        public void SetPauseAtEnd(bool enabled)
        {
        }

        public void SetVolume(float volume)
        {
        }

        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
        {
        }
    }

    private sealed class DedicatedApplicationLooper : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = [];
        private readonly Thread _thread;

        public DedicatedApplicationLooper()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "TestPlaybackLooper" };
            _thread.Start();
        }

        public bool IsCurrentThread => Thread.CurrentThread == _thread;

        public void VerifyThread()
        {
            if (!IsCurrentThread)
            {
                throw new InvalidOperationException("MediaController accessed off its application looper thread.");
            }
        }

        public bool Post(Action action)
        {
            if (_queue.IsAddingCompleted)
            {
                return false;
            }

            try
            {
                _queue.Add(action);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }

        private void Run()
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }
    }

    private sealed class LooperAffineController(PlaybackCoordinator coordinator, DedicatedApplicationLooper looper)
    {
        public Task<bool> SendCustomCommandAsync(Action<PlaybackCoordinator> command)
        {
            looper.VerifyThread();
            command(coordinator);
            return Task.FromResult(true);
        }
    }

    private sealed class LooperAffinePlaybackService : IPlaybackService
    {
        private readonly PlaybackCoordinator _coordinator;
        private readonly DedicatedApplicationLooper _looper;
        private readonly PlaybackControllerHost<LooperAffineController> _host;

        public LooperAffinePlaybackService(PlaybackCoordinator coordinator, DedicatedApplicationLooper looper)
        {
            _coordinator = coordinator;
            _looper = looper;
            _host = new PlaybackControllerHost<LooperAffineController>(
                isOnApplicationThread: () => _looper.IsCurrentThread,
                postToApplicationThread: _looper.Post,
                connectOnApplicationThread: () =>
                {
                    _looper.VerifyThread();
                    ConnectCount++;
                    return Task.FromResult(new LooperAffineController(_coordinator, _looper));
                },
                releaseOnApplicationThread: () => _looper.VerifyThread());
        }

        public int ConnectCount { get; private set; }

        public int SubmittedCommands { get; private set; }

        public PlaybackState State => _coordinator.State;

        public long PositionMs => _coordinator.PositionMs;

        public event EventHandler<PlaybackState>? StateChanged
        {
            add => _coordinator.StateChanged += value;
            remove => _coordinator.StateChanged -= value;
        }

        public event EventHandler<PlaybackMessage>? Message
        {
            add => _coordinator.Message += value;
            remove => _coordinator.Message -= value;
        }

        public Task ConnectAsync() => _host.GetControllerAsync();

        public Task PlayContext(QueueContext context) => _host.SubmitAsync(controller =>
        {
            SubmittedCommands++;
            return controller.SendCustomCommandAsync(c => c.PlayContext(context));
        });

        public Task ReplaceQueue(QueueContext context) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.PlayContext(context, replace: true)));
        public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.Insert(trackIds, next: true, title)));
        public Task AddToEnd(IReadOnlyList<long> trackIds) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.Insert(trackIds, next: false)));
        public Task Remove(long entryId) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.Remove(entryId)));
        public Task MoveUp(long entryId) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.MoveBy(entryId, -1)));
        public Task MoveDown(long entryId) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.MoveBy(entryId, 1)));
        public Task Move(long entryId, int upcomingIndex) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.Move(entryId, upcomingIndex)));
        public Task Refill(QueueRefill refill) => Task.CompletedTask;
        public Task SetAutoplay(bool enabled) => Task.CompletedTask;
        public Task Clear() => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.Clear()));
        public Task JumpTo(long entryId) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.JumpTo(entryId)));
        public Task Next() => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.Next()));

        public Task SkipForReaction(long entryId) => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.SkipForReaction(entryId)));
        public Task Previous() => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.Previous()));
        public Task SeekTo(long positionMs) => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.SeekTo(positionMs)));
        public Task Play() => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.Play()));
        public Task Pause() => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.Pause()));
        public Task SetShuffle(bool enabled) => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.SetShuffle(enabled)));
        public Task CycleRepeat() => _host.InvokeAsync(controller => _ = controller.SendCustomCommandAsync(c => c.SetRepeat(c.State.Queue.NextRepeat())));
        public Task SetLoudness(LoudnessMode mode, double preampDb = 0) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.SetLoudness(mode, preampDb)));
        public Task SetSleepTimer(SleepChoice choice) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.SetTimer(choice)));
        public Task CancelSleepTimer() => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.SetTimer(SleepChoice.Off)));
        public Task ShowOutputSwitcher() => Task.CompletedTask;
        public Task Undo(Guid token) => _host.SubmitAsync(controller => controller.SendCustomCommandAsync(c => c.Undo(token)));
        public Task SaveQueueAsPlaylist(string name) => _coordinator.SaveQueueAsPlaylist(name);
        public Task Rescan() => _coordinator.ScanLibraryAsync();
    }
}
