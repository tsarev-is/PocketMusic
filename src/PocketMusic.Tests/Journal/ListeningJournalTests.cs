using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// Unit tests for <see cref="PlayedIntervals"/>, <see cref="QueueOrigin"/>, and <see cref="ListeningJournal"/>
/// across all scenarios of Tasks 2.1–2.8.
/// </summary>
public sealed class ListeningJournalTests
{
    private string _directory = string.Empty;

    [SetUp]
    public void CreateDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "pocketmusic-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void DeleteDirectory()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    public void PlayedIntervals_Rewind_CountsOverlappingRegionOnce()
    {
        var intervals = new PlayedIntervals(0);
        AdvanceSeconds(intervals, 0, 60);
        intervals.Seek(60_000, 30_000);
        AdvanceSeconds(intervals, 30, 90);

        Assert.Multiple(() =>
        {
            Assert.That(intervals.PlayedMs, Is.EqualTo(90_000));
            Assert.That(intervals.MaxPositionMs, Is.EqualTo(90_000));
            Assert.That(intervals.Segments, Is.EqualTo(new[] { (0L, 90_000L) }));
        });
    }

    [Test]
    public void PlayedIntervals_FastForward_SkipsUnplayedMiddleAndTracksMaxPosition()
    {
        var intervals = new PlayedIntervals(0);
        AdvanceSeconds(intervals, 0, 10);
        intervals.Seek(10_000, 200_000);
        AdvanceSeconds(intervals, 200, 210);

        Assert.Multiple(() =>
        {
            Assert.That(intervals.PlayedMs, Is.EqualTo(20_000));
            Assert.That(intervals.MaxPositionMs, Is.EqualTo(210_000));
            Assert.That(intervals.Segments, Is.EqualTo(new[] { (0L, 10_000L), (200_000L, 210_000L) }));
        });
    }

    [Test]
    public void PlayedIntervals_RestartTrackFromBeginning_MergesInto150Seconds()
    {
        var intervals = new PlayedIntervals(0);
        AdvanceSeconds(intervals, 0, 120);
        intervals.Seek(120_000, 0);
        AdvanceSeconds(intervals, 0, 150);

        Assert.Multiple(() =>
        {
            Assert.That(intervals.PlayedMs, Is.EqualTo(150_000));
            Assert.That(intervals.MaxPositionMs, Is.EqualTo(150_000));
        });
    }

    [Test]
    public void PlayedIntervals_UnannouncedJumpOver2500MsAndPausedSeek_DoNotAddGap()
    {
        var intervals = new PlayedIntervals(0);
        intervals.AdvanceTo(1_000);
        intervals.AdvanceTo(2_500); // delta = 1500 <= 2500: counted
        intervals.AdvanceTo(10_000); // delta = 7500 > 2500: jump, not counted
        intervals.AdvanceTo(11_000); // delta = 1000 <= 2500: counted
        intervals.Seek(11_000, 12_500, wasPlaying: false); // paused seek by +1500: not counted
        intervals.AdvanceTo(13_500); // delta = 1000 <= 2500: counted

        Assert.Multiple(() =>
        {
            Assert.That(intervals.PlayedMs, Is.EqualTo(4_500));
            Assert.That(intervals.MaxPositionMs, Is.EqualTo(13_500));
        });
    }

    [Test]
    public async Task EventLifecycle_RestoredPausedAndSkippedMissingCreateNoEvents_SoundAndRepeatOneCreateEvents()
    {
        await using var library = await TempLibrary.CreateAsync();
        var presentPath = library.Lib("A", "01.mp3");
        var missingPath = library.Lib("A", "02.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(presentPath)!);
        await File.WriteAllBytesAsync(presentPath, [1, 2, 3]);
        await File.WriteAllBytesAsync(missingPath, [4, 5, 6]);

        var t1 = (await library.IndexAsync(presentPath, new TagSnapshot { Title = "Живой", Artists = ["Кино"], Album = "Альбом", TrackNumber = 1, DurationMs = 60_000 })).TrackId!.Value;
        var t2 = (await library.IndexAsync(missingPath, new TagSnapshot { Title = "Пропавший", Artists = ["Кино"], Album = "Альбом", TrackNumber = 2, DurationMs = 60_000 })).TrackId!.Value;
        var releaseId = (await library.Queries.GetReleasesAsync()).Single().Id;

        var snapshotStore = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var persistedQueue = PlaybackQueue.Empty.Start(
            new QueueContext(new QueueSource(PlaybackSurfaces.Album, releaseId.ToString(CultureInfo.InvariantCulture)), [t2, t1], StartIndex: 0),
            new HashSet<long>(),
            replace: true,
            seed: 1);
        await snapshotStore.SaveAsync(new PlaybackSnapshot(persistedQueue, 12_000), writeQueue: true);

        // Delete t2's underlying file so selecting/starting t2 finds it missing on disk.
        File.Delete(missingPath);

        var eventsRepo = new PlayEventRepository(library.Writer);
        var journal = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
        var player = new CoordinatorFakePlayer();
        var coordinator = new PlaybackCoordinator(player, catalogue, null, snapshotStore, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal);

        // 1. Restore saved queue on pause -> 0 events created.
        var saved = await snapshotStore.ReadAsync();
        coordinator.Restore(saved, installWindow: true);
        await journal.FlushAsync();
        Assert.That(await eventsRepo.GetAllAsync(), Is.Empty, "Restoring a paused queue must not open an event.");

        // 2. Attempt to play starting on missing file t2 -> coordinator skips unavailable t2 without recording an event for t2, and opens t1!
        coordinator.Play();
        await journal.FlushAsync();
        var openAfterSkip = await eventsRepo.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(openAfterSkip, Has.Count.EqualTo(1));
            Assert.That(openAfterSkip[0].TrackId, Is.EqualTo(t1), "Unavailable track t2 never creates an event.");
            Assert.That(openAfterSkip[0].EndedAtUtc, Is.Null);
        });

        // 3. Repeat One: track t1 finishes 3 times in a row -> 3 events.
        coordinator.SetRepeat(RepeatMode.One);
        for (var loop = 0; loop < 3; loop++)
        {
            for (var s = 1; s <= 60; s++)
            {
                library.Time.Advance(TimeSpan.FromSeconds(1));
                player.PositionMs = s * 1_000L;
                coordinator.Tick();
            }

            if (loop < 2)
            {
                player.PositionMs = 0;
                coordinator.OnMediaTransition(repeatedEntryId: coordinator.State.Queue.Current!.EntryId, mediaReason: MediaTransitionReason.Repeat, outgoingPositionMs: 60_000);
            }
            else
            {
                coordinator.Stop();
            }
        }

        await journal.FlushAsync();
        var all = await eventsRepo.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(all, Has.Count.EqualTo(3));
            Assert.That(all[0].EndReason, Is.EqualTo(PlayEndReason.Completed));
            Assert.That(all[1].EndReason, Is.EqualTo(PlayEndReason.Completed));
            Assert.That(all[2].EndReason, Is.EqualTo(PlayEndReason.Stop));
            Assert.That(all.Select(e => e.PlayedMs), Has.All.EqualTo(60_000));
        });
    }

    [Test]
    public async Task EndReasons_CoversAllIntentsRestartOnPreviousSleepTimerStopAndMedia3Fallbacks()
    {
        await using var harness = await JournalHarness.CreateAsync(_directory);

        // 1. Completed
        var e1 = AlbumEntry(1, 10, "1", PlaybackInitiator.User);
        var e2 = AlbumEntry(2, 11, "1", PlaybackInitiator.Auto);
        harness.Journal.SoundStarted(e1, 100, 120_000);
        harness.PlaySeconds(0, 120);
        harness.Journal.Transition(e2, JournalTransitionIntent.Completed);

        // 2. SkipNext (e.g. headset double-press)
        harness.Journal.SoundStarted(e2, 101, 120_000);
        harness.PlaySeconds(0, 25);
        harness.Journal.SetNextTransitionIntent(JournalTransitionIntent.SkipNext);
        var e3 = AlbumEntry(3, 12, "1", PlaybackInitiator.Auto);
        harness.Journal.Transition(e3);

        // 3. Previous at 0:02 -> moves to previous track -> skip_prev
        harness.Journal.SoundStarted(e3, 102, 120_000);
        harness.PlaySeconds(0, 2);
        harness.Journal.Transition(e2, JournalTransitionIntent.SkipPrev);

        // 4. Previous at 1:30 -> restarts same track -> Discontinuity(Seek), same event continues!
        harness.Journal.SoundStarted(e2, 101, 180_000);
        harness.PlaySeconds(0, 90);
        harness.Journal.Discontinuity(90_000, 0, DiscontinuityKind.Seek);
        harness.PlaySeconds(0, 100);
        // Then tap another track in queue -> seek_away
        var e4 = AlbumEntry(4, 13, "1", PlaybackInitiator.User);
        harness.Journal.Transition(e4, JournalTransitionIntent.SeekAway);

        // 5. Sleep timer stops music -> stop
        harness.Journal.SoundStarted(e4, 103, 180_000);
        harness.PlaySeconds(0, 30);
        harness.Journal.Paused(PauseReason.SleepTimer, 30_000);

        // 6. Fallback Media3 AUTO and SEEK when no explicit command intent was set
        harness.Journal.SoundStarted(e1, 100, 60_000);
        harness.PlaySeconds(0, 60);
        harness.Journal.Transition(e2, JournalTransitionIntent.None, MediaTransitionReason.Auto);

        harness.Journal.SoundStarted(e2, 101, 60_000);
        harness.PlaySeconds(0, 10);
        harness.Journal.Transition(e3, JournalTransitionIntent.None, MediaTransitionReason.Seek);

        await harness.Journal.FlushAsync();
        var events = await harness.Events.GetAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(events.Select(e => e.EndReason), Is.EqualTo(new PlayEndReason?[]
            {
                PlayEndReason.Completed,
                PlayEndReason.SkipNext,
                PlayEndReason.SkipPrev,
                PlayEndReason.SeekAway,
                PlayEndReason.Stop,
                PlayEndReason.Completed,
                PlayEndReason.SeekAway,
            }));
            // Event #4 restarted at 1:30 and played 0..1:40 -> unique played = 100_000 ms in one event.
            Assert.That(events[3].PlayedMs, Is.EqualTo(100_000));
        });
    }

    [Test]
    public async Task PauseAndLongPause_ShortPauseContinues_40MinPauseClosesInterruptedAtPauseAndOpensNewEvent()
    {
        await using var harness = await JournalHarness.CreateAsync(_directory);
        var entry = AlbumEntry(1, 10, "5", PlaybackInitiator.User);

        harness.Journal.SoundStarted(entry, 100, 240_000);
        harness.PlaySeconds(0, 30);

        // Short 5-minute pause -> same event continues.
        var firstPauseUtc = harness.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        harness.Journal.Paused(PauseReason.User, 30_000);
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        harness.Journal.Resumed(30_000);
        harness.PlaySeconds(30, 80);

        // Long 40-minute pause -> closes interrupted at pause moment, resume opens new event at 80_000 ms.
        var longPauseUtc = harness.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        harness.Journal.Paused(PauseReason.User, 80_000);
        harness.Clock.Advance(TimeSpan.FromMinutes(40));
        harness.Journal.Resumed(80_000);
        var secondStartUtc = harness.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        harness.PlaySeconds(80, 120);
        harness.Journal.Stopped(StopReason.Stop, 120_000);

        await harness.Journal.FlushAsync();
        var events = await harness.Events.GetAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(firstPauseUtc, Is.LessThan(longPauseUtc));

            Assert.That(events[0].EndReason, Is.EqualTo(PlayEndReason.Interrupted));
            Assert.That(events[0].EndedAtUtc, Is.EqualTo(longPauseUtc));
            Assert.That(events[0].PlayedMs, Is.EqualTo(80_000));
            Assert.That(events[0].SignalIgnore, Is.EqualTo(SignalIgnoreReason.LongPause));

            Assert.That(events[1].StartedAtUtc, Is.EqualTo(secondStartUtc));
            Assert.That(events[1].PlayedMs, Is.EqualTo(40_000));
            Assert.That(events[1].MaxPosMs, Is.EqualTo(120_000));
            Assert.That(events[1].InitiatedBy, Is.EqualTo("user"));
            Assert.That(events[1].SurfaceType, Is.EqualTo("album"));
            Assert.That(events[1].SurfaceId, Is.EqualTo("5"));
            Assert.That(events[1].SessionId, Is.Not.EqualTo(events[0].SessionId));
            Assert.That(events[1].PrevTrackId, Is.Null);
        });
    }

    [Test]
    public async Task EventFieldsAndSessions_MoscowOffset_ChainedPrevTrack_45MinBreak_AndMidEventTimeZoneShift()
    {
        // Moscow UTC+3: 21:00 local = 18:00 UTC.
        var moscow = TimeZoneInfo.CreateCustomTimeZone("MSK", TimeSpan.FromHours(3), "Moscow", "Moscow");
        var berlin = TimeZoneInfo.CreateCustomTimeZone("CET", TimeSpan.FromHours(1), "Berlin", "Berlin");
        var startLocal = new DateTimeOffset(2026, 5, 10, 21, 0, 0, TimeSpan.FromHours(3));

        await using var harness = await JournalHarness.CreateAsync(_directory, startLocal, moscow);
        harness.Journal.SetInitialRoute(new OutputDevice(OutputKind.Wired));

        // Event 1: 3:00 track played to completion while time zone changes mid-song.
        var t1 = AlbumEntry(1, 101, "9", PlaybackInitiator.User);
        var t2 = AlbumEntry(2, 102, "9", PlaybackInitiator.Auto);
        harness.Journal.SoundStarted(t1, 1001, 180_000);
        harness.PlaySeconds(0, 90);

        // Owner crosses time zone mid-event (+03:00 -> +01:00).
        harness.Clock.SetLocalTimeZone(berlin);
        harness.PlaySeconds(90, 180);
        harness.Journal.Transition(t2, JournalTransitionIntent.Completed);

        // Event 2 immediately after: same session, prev_track_id = 101, new time zone +01:00.
        harness.Journal.SoundStarted(t2, 1002, 120_000);
        harness.PlaySeconds(0, 120);
        harness.Journal.Transition(null, JournalTransitionIntent.Completed);

        // 45 minutes of silence -> new session, prev_track_id = null.
        harness.Clock.Advance(TimeSpan.FromMinutes(45));
        var t3 = AlbumEntry(3, 103, "9", PlaybackInitiator.User);
        harness.Journal.SoundStarted(t3, 1003, 120_000);
        harness.PlaySeconds(0, 60);
        harness.Journal.Stopped();

        await harness.Journal.FlushAsync();
        var events = await harness.Events.GetAllAsync();

        var expected1800Utc = new DateTimeOffset(2026, 5, 10, 18, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(3));

            Assert.That(events[0].StartedAtUtc, Is.EqualTo(expected1800Utc));
            Assert.That(events[0].TzOffsetMin, Is.EqualTo(180));
            Assert.That(events[0].EndedAtUtc, Is.EqualTo(expected1800Utc + 180_000));
            Assert.That(events[0].PlayedMs, Is.EqualTo(180_000));
            Assert.That(events[0].Route, Is.EqualTo(EventRoute.Wired));
            Assert.That(events[0].EndReason, Is.EqualTo(PlayEndReason.Completed));
            Assert.That(events[0].PrevTrackId, Is.Null);

            Assert.That(events[1].SessionId, Is.EqualTo(events[0].SessionId));
            Assert.That(events[1].PrevTrackId, Is.EqualTo(101));
            Assert.That(events[1].TzOffsetMin, Is.EqualTo(60));

            Assert.That(events[2].SessionId, Is.Not.EqualTo(events[0].SessionId));
            Assert.That(events[2].PrevTrackId, Is.Null);
        });
    }

    [Test]
    public void QueueOrigins_PopulatedAcrossPlayContextManualInsertJumpToAndContinue()
    {
        var queue = PlaybackQueue.Empty.Start(
            new QueueContext(new QueueSource(PlaybackSurfaces.Album, "42", "Album"), [10, 20, 30, 40], StartIndex: 2),
            new HashSet<long>(),
            replace: false,
            seed: 1);

        Assert.Multiple(() =>
        {
            // Tapped track 3 (index 2 -> TrackId 30) is user, neighbors are auto.
            Assert.That(queue.Current!.TrackId, Is.EqualTo(30));
            Assert.That(queue.Current.EffectiveOrigin, Is.EqualTo(new QueueOrigin("album", "42", PlaybackInitiator.User)));
            Assert.That(queue.Upcoming.Single().EffectiveOrigin, Is.EqualTo(new QueueOrigin("album", "42", PlaybackInitiator.Auto)));
            Assert.That(queue.History.First().EffectiveOrigin, Is.EqualTo(new QueueOrigin("album", "42", PlaybackInitiator.Auto)));
        });

        // Play Next & Add to End -> queue_manual, user.
        queue = queue.Insert([99], next: true, out _).Insert([98], next: false, out _);
        var upcoming = queue.Upcoming.ToList();
        Assert.Multiple(() =>
        {
            Assert.That(upcoming[0].TrackId, Is.EqualTo(99));
            Assert.That(upcoming[0].EffectiveOrigin, Is.EqualTo(new QueueOrigin("queue_manual", null, PlaybackInitiator.User)));
            Assert.That(upcoming[1].TrackId, Is.EqualTo(98));
            Assert.That(upcoming[1].EffectiveOrigin, Is.EqualTo(new QueueOrigin("queue_manual", null, PlaybackInitiator.User)));
        });

        // JumpTo on an auto source entry marks it user for this selection; default Jump (transport Previous) preserves auto.
        var transportJump = queue.Jump(0, userSelected: false);
        Assert.That(transportJump.Current!.EffectiveOrigin.InitiatedBy, Is.EqualTo(PlaybackInitiator.Auto));

        var userJump = queue.Jump(0, userSelected: true);
        Assert.That(userJump.Current!.EffectiveOrigin.InitiatedBy, Is.EqualTo(PlaybackInitiator.User));

        // Continue launch sets surface = "continue" with source ID, while keeping Queue.Source as "album".
        var continued = queue.Start(
            new QueueContext(
                new QueueSource(PlaybackSurfaces.Album, "42", "Album"),
                [10, 20, 30, 40],
                StartIndex: 1,
                StartPositionMs: 75_000,
                OriginSurface: PlaybackSurfaces.Continue),
            new HashSet<long>(),
            replace: false,
            seed: 2);

        Assert.Multiple(() =>
        {
            Assert.That(continued.Source, Is.EqualTo(new QueueSource("album", "42", "Album")));
            Assert.That(continued.Current!.EffectiveOrigin, Is.EqualTo(new QueueOrigin("continue", "42", PlaybackInitiator.User)));
            Assert.That(continued.Entries[^1].EffectiveOrigin, Is.EqualTo(new QueueOrigin("continue", "42", PlaybackInitiator.Auto)));
        });
    }

    [Test]
    public async Task OutputRouteAndSignalIgnore_CoversBluetoothCarM1MidTrackSwitchAndAllInterruptions()
    {
        await using var harness = await JournalHarness.CreateAsync(_directory);

        // 1. Bluetooth headphones WH-1000XM4 -> bt_headphones + name; mid-track unplug to speaker keeps start route.
        harness.Journal.SetInitialRoute(new OutputDevice(OutputKind.Bluetooth, "WH-1000XM4"));
        var e1 = AlbumEntry(1, 10, "1", PlaybackInitiator.User);
        harness.Journal.SoundStarted(e1, 100, 120_000);
        harness.PlaySeconds(0, 20);
        harness.Journal.RouteChanged(new OutputDevice(OutputKind.Speaker)); // Mid-track switch
        harness.Clock.Advance(TimeSpan.FromSeconds(10)); // Move past 3s window
        harness.PlaySeconds(20, 60);
        harness.Journal.Transition(null, JournalTransitionIntent.Completed);

        // 2. Car Bluetooth stereo in M1 -> recorded as bt_headphones + "CAR-BT"; skip within 2s -> route_change_skip!
        harness.Journal.RouteChanged(new OutputDevice(OutputKind.Bluetooth, "CAR-BT"));
        harness.Clock.Advance(TimeSpan.FromMilliseconds(300));
        var e2 = AlbumEntry(2, 11, "1", PlaybackInitiator.Auto);
        harness.Journal.SoundStarted(e2, 101, 120_000);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        harness.Journal.Tick(2_000);
        harness.Journal.Transition(AlbumEntry(3, 12, "1", PlaybackInitiator.Auto), JournalTransitionIntent.SkipNext);

        // 3. Ordinary skip after 20s without route change -> no signal_ignore.
        var e3 = AlbumEntry(3, 12, "1", PlaybackInitiator.Auto);
        harness.Journal.SoundStarted(e3, 102, 120_000);
        harness.PlaySeconds(0, 20);
        harness.Journal.Transition(AlbumEntry(4, 13, "1", PlaybackInitiator.Auto), JournalTransitionIntent.SkipNext);

        // 4. Incoming call (focus_loss) + secondary user pause after 5 min + 40 min elapsed -> interrupted + focus_loss.
        var e4 = AlbumEntry(4, 13, "1", PlaybackInitiator.Auto);
        harness.Journal.SoundStarted(e4, 103, 120_000);
        harness.PlaySeconds(0, 15);
        var callPausedUtc = harness.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        harness.Journal.Paused(PauseReason.FocusLoss, 15_000);
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        harness.Journal.Paused(PauseReason.User, 15_000); // FocusPolicy fallback pause must not overwrite focus_loss!
        harness.Clock.Advance(TimeSpan.FromMinutes(36));
        Assert.That(harness.Journal.CheckPauseTimeout(), Is.True);

        // 5. Headphones unplugged (noisy) without resume for 40 min -> interrupted + output_disconnected.
        var e5 = AlbumEntry(5, 14, "1", PlaybackInitiator.User);
        harness.Journal.SoundStarted(e5, 104, 120_000);
        harness.PlaySeconds(0, 10);
        harness.Journal.Paused(PauseReason.Noisy, 10_000);
        harness.Clock.Advance(TimeSpan.FromMinutes(40));
        Assert.That(harness.Journal.CheckPauseTimeout(), Is.True);

        await harness.Journal.FlushAsync();
        var events = await harness.Events.GetAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(5));

            Assert.That(events[0].Route, Is.EqualTo(EventRoute.BtHeadphones));
            Assert.That(events[0].RouteName, Is.EqualTo("WH-1000XM4"));
            Assert.That(events[0].SignalIgnore, Is.Null);

            Assert.That(events[1].Route, Is.EqualTo(EventRoute.BtHeadphones));
            Assert.That(events[1].RouteName, Is.EqualTo("CAR-BT"));
            Assert.That(events[1].EndReason, Is.EqualTo(PlayEndReason.SkipNext));
            Assert.That(events[1].SignalIgnore, Is.EqualTo(SignalIgnoreReason.RouteChangeSkip));

            Assert.That(events[2].EndReason, Is.EqualTo(PlayEndReason.SkipNext));
            Assert.That(events[2].SignalIgnore, Is.Null);

            Assert.That(events[3].EndReason, Is.EqualTo(PlayEndReason.Interrupted));
            Assert.That(events[3].SignalIgnore, Is.EqualTo(SignalIgnoreReason.FocusLoss));
            Assert.That(events[3].EndedAtUtc, Is.EqualTo(callPausedUtc));

            Assert.That(events[4].EndReason, Is.EqualTo(PlayEndReason.Interrupted));
            Assert.That(events[4].SignalIgnore, Is.EqualTo(SignalIgnoreReason.OutputDisconnected));
        });
    }

    [Test]
    public async Task CountedPlay_OverHalfOrOver4MinutesCounts_ExactEqualityEarlySkipAndSeekToEndDoNotCount_AndRecentlyPlayedOrdersByLastCountedTimestamp()
    {
        await using var library = await TempLibrary.CreateAsync();
        var trackIds = new List<long>();
        var durations = new[] { 200_000L, 200_000L, 600_000L, 600_000L, 240_000L };
        for (var i = 0; i < durations.Length; i++)
        {
            var path = library.Lib("Counted", $"{i + 1:00}.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [1, (byte)i]);
            var outcome = await library.IndexAsync(path, new TagSnapshot
            {
                Title = $"Трек {i + 1}",
                Artists = ["Кино"],
                Album = "Проверка зачёта",
                TrackNumber = i + 1,
                DurationMs = (int)durations[i],
            });
            trackIds.Add(outcome.TrackId!.Value);
        }

        var eventsRepo = new PlayEventRepository(library.Writer);
        var statsRepo = new ListenStatsRepository(library.Writer);
        var journal = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();

        void PlayForSeconds(int seconds)
        {
            for (var s = 1; s <= seconds; s++)
            {
                library.Time.Advance(TimeSpan.FromSeconds(1));
                journal.Tick(s * 1_000L);
            }
        }

        // 1. Exactly 50% (100_000 ms of 200_000 ms, < 4 min) -> NOT counted!
        journal.SoundStarted(AlbumEntry(1, trackIds[0], "1", PlaybackInitiator.User), 0, 200_000);
        PlayForSeconds(100);
        journal.Transition(null, JournalTransitionIntent.SkipNext);

        // 2. Strictly over 50% (101_000 ms of 200_000 ms) -> counted at tCounted1!
        journal.SoundStarted(AlbumEntry(2, trackIds[1], "1", PlaybackInitiator.User), 0, 200_000);
        PlayForSeconds(101);
        var tCounted1 = library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        journal.Transition(null, JournalTransitionIntent.SkipNext);

        // 3. Exactly 4 minutes (240_000 ms of 600_000 ms, 40% < 50%) -> NOT counted!
        journal.SoundStarted(AlbumEntry(3, trackIds[2], "1", PlaybackInitiator.User), 0, 600_000);
        PlayForSeconds(240);
        journal.Transition(null, JournalTransitionIntent.SkipNext);

        // 4. Strictly over 4 minutes (241_000 ms of 600_000 ms, < 50%) -> counted at tCounted2!
        library.Time.Advance(TimeSpan.FromMinutes(1));
        journal.SoundStarted(AlbumEntry(4, trackIds[3], "1", PlaybackInitiator.User), 0, 600_000);
        PlayForSeconds(241);
        var tCounted2 = library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        journal.Transition(null, JournalTransitionIntent.SkipNext);

        // 5. Seek 4:00 track to 3:40 and listen 20s to end -> completed, 20s unique -> NOT counted!
        journal.SoundStarted(AlbumEntry(5, trackIds[4], "1", PlaybackInitiator.User), 0, 240_000);
        journal.Discontinuity(0, 220_000, DiscontinuityKind.Seek);
        for (var s = 221; s <= 240; s++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            journal.Tick(s * 1_000L);
        }

        journal.Transition(null, JournalTransitionIntent.Completed);

        // 6. Follow trackIds[1]'s counted play (tCounted1) with an early 5s skip 10 minutes later:
        //    play_count must stay 1, last_played_at_utc must stay tCounted1, and Recently Played order stays [trackIds[3], trackIds[1]]!
        library.Time.Advance(TimeSpan.FromMinutes(10));
        journal.SoundStarted(AlbumEntry(6, trackIds[1], "1", PlaybackInitiator.User), 0, 200_000);
        PlayForSeconds(5);
        journal.Transition(null, JournalTransitionIntent.SkipNext);

        await journal.FlushAsync();
        var events = await eventsRepo.GetAllAsync();
        var statsExactHalf = await statsRepo.GetAsync(trackIds[0]);
        var statsOverHalf = await statsRepo.GetAsync(trackIds[1]);
        var statsExact4Min = await statsRepo.GetAsync(trackIds[2]);
        var statsOver4Min = await statsRepo.GetAsync(trackIds[3]);
        var statsSeekEnd = await statsRepo.GetAsync(trackIds[4]);
        var recent = await statsRepo.GetRecentlyPlayedAsync();

        Assert.Multiple(() =>
        {
            Assert.That(events.Select(e => e.Counted), Is.EqualTo(new[] { false, true, false, true, false, false }));
            Assert.That(statsExactHalf, Is.Null, "Exactly 50% (< 4 min) does not count.");
            Assert.That(statsExact4Min, Is.Null, "Exactly 4:00 (< 50%) does not count.");
            Assert.That(statsSeekEnd, Is.Null);
            Assert.That(statsOverHalf, Is.EqualTo(new TrackListenStats(trackIds[1], 1, tCounted1)));
            Assert.That(statsOver4Min, Is.EqualTo(new TrackListenStats(trackIds[3], 1, tCounted2)));
            Assert.That(recent.Select(r => r.TrackId), Is.EqualTo(new[] { trackIds[3], trackIds[1] }));
            Assert.That(recent.Select(r => r.LastPlayedAtUtc), Is.EqualTo(new[] { tCounted2, tCounted1 }));
        });
    }

    [Test]
    public async Task ProcessDeath_CoordinatorPersistedQueueHeadsetResumptionPreservesTrackPositionAndInitiator()
    {
        await using var library = await TempLibrary.CreateAsync();
        var p1 = library.Lib("Crash", "01.mp3");
        var p2 = library.Lib("Crash", "02.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [1, 2]);
        await File.WriteAllBytesAsync(p2, [3, 4]);
        var t1 = (await library.IndexAsync(p1, new TagSnapshot { Title = "Один", Artists = ["Кино"], Album = "Концерт", TrackNumber = 1, DurationMs = 240_000 })).TrackId!.Value;
        var t2 = (await library.IndexAsync(p2, new TagSnapshot { Title = "Два", Artists = ["Кино"], Album = "Концерт", TrackNumber = 2, DurationMs = 200_000 })).TrackId!.Value;
        var releaseId = (await library.Queries.GetReleasesAsync()).Single().Id;

        var snapshotStore = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var eventsRepo = new PlayEventRepository(library.Writer);
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());

        // Run 1: Start album at track 1, let track 1 finish naturally into track 2 (so track 2 has auto initiator),
        // play track 2 to 2:47 (167s) with 5s checkpoints, then simulate abrupt process death!
        {
            var journal1 = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
            await journal1.RecoverAsync();
            var player1 = new CoordinatorFakePlayer { TrackDurationMs = 240_000 };
            var coord1 = new PlaybackCoordinator(player1, catalogue, null, snapshotStore, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal1);

            coord1.PlayContext(new QueueContext(
                new QueueSource(PlaybackSurfaces.Album, releaseId.ToString(CultureInfo.InvariantCulture)),
                [t1, t2],
                StartIndex: 0));
            for (var s = 1; s <= 10; s++)
            {
                library.Time.Advance(TimeSpan.FromSeconds(1));
                player1.PositionMs = s * 1_000L;
                coord1.Tick();
            }

            // Natural transition from t1 -> t2 (auto initiator on t2).
            player1.TrackDurationMs = 200_000;
            coord1.OnEnded();
            for (var sec = 1; sec <= 167; sec++)
            {
                library.Time.Advance(TimeSpan.FromSeconds(1));
                player1.PositionMs = sec * 1_000L;
                coord1.Tick();
            }

            await journal1.FlushAsync();
            await library.Writer.ExecuteAsync(_ => { }); // Flush snapshot writer before simulating process kill.
        }

        // Run 2: Starts 2 minutes later, recovers dangling t2 event as killed, restores persisted queue,
        // and headset triggers resumption (PrepareResumption + Play) on the SAME track t2 at its saved checkpoint position!
        long pauseMomentUtc;
        string firstSessionId;
        {
            library.Time.Advance(TimeSpan.FromMinutes(2));
            var journal2 = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
            await journal2.RecoverAsync();

            var beforeResume = await eventsRepo.GetAllAsync();
            Assert.That(beforeResume, Has.Count.EqualTo(2));
            firstSessionId = beforeResume[1].SessionId;
            Assert.Multiple(() =>
            {
                Assert.That(beforeResume[1].TrackId, Is.EqualTo(t2));
                Assert.That(beforeResume[1].EndReason, Is.EqualTo(PlayEndReason.Killed));
                Assert.That(beforeResume[1].SignalIgnore, Is.EqualTo(SignalIgnoreReason.ProcessKilled));
                Assert.That(beforeResume[1].PlayedMs, Is.InRange(157_000L, 167_000L));
            });

            var savedSnapshot = await snapshotStore.ReadAsync();
            var player2 = new CoordinatorFakePlayer { TrackDurationMs = 200_000 };
            var coord2 = new PlaybackCoordinator(player2, catalogue, null, snapshotStore, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal2);
            coord2.Restore(savedSnapshot, installWindow: false);
            var window = coord2.PrepareResumption();
            player2.SetWindow(window, coord2.PositionMs);
            var resumedStartPos = coord2.PositionMs;
            Assert.That(resumedStartPos, Is.InRange(157_000L, 167_000L));

            coord2.Play();
            for (var sec = 1; sec <= 20; sec++)
            {
                library.Time.Advance(TimeSpan.FromSeconds(1));
                player2.PositionMs = resumedStartPos + (sec * 1_000L);
                coord2.Tick();
            }

            pauseMomentUtc = library.Time.GetUtcNow().ToUnixTimeMilliseconds();
            coord2.Pause();
            await journal2.FlushAsync();

            // 10 minutes pass while paused, then process dies again!
            library.Time.Advance(TimeSpan.FromMinutes(10));
        }

        // Run 3: Recovers paused event as killed with ended_at_utc == pauseMomentUtc and inherited 'auto' initiator!
        {
            var journal3 = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
            await journal3.RecoverAsync();

            var all = await eventsRepo.GetAllAsync();
            Assert.Multiple(() =>
            {
                Assert.That(all, Has.Count.EqualTo(3));
                Assert.That(all[2].TrackId, Is.EqualTo(t2), "Resumed the exact persisted track.");
                Assert.That(all[2].SessionId, Is.EqualTo(firstSessionId));
                Assert.That(all[2].PrevTrackId, Is.EqualTo(t2));
                Assert.That(all[2].SurfaceType, Is.EqualTo(PlaybackSurfaces.Album));
                Assert.That(all[2].InitiatedBy, Is.EqualTo("auto"), "Inherited persisted 'auto' initiator from queue_entry.");
                Assert.That(all[2].PlayedMs, Is.EqualTo(20_000));
                Assert.That(all[2].MaxPosMs, Is.InRange(177_000L, 187_000L));
                Assert.That(all[2].EndReason, Is.EqualTo(PlayEndReason.Killed));
                Assert.That(all[2].SignalIgnore, Is.EqualTo(SignalIgnoreReason.ProcessKilled));
                Assert.That(all[2].EndedAtUtc, Is.EqualTo(pauseMomentUtc));
            });
        }
    }

    [Test]
    public async Task CoordinatorSeeks_ShortBackwardRewindCountedOnce_AndDelayedSeekAfterNextIgnored()
    {
        await using var library = await TempLibrary.CreateAsync();
        var p1 = library.Lib("Seek", "01.mp3");
        var p2 = library.Lib("Seek", "02.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [1]);
        await File.WriteAllBytesAsync(p2, [2]);
        var tA = (await library.IndexAsync(p1, new TagSnapshot { Title = "A", Artists = ["A"], Album = "S", TrackNumber = 1, DurationMs = 180_000 })).TrackId!.Value;
        var tB = (await library.IndexAsync(p2, new TagSnapshot { Title = "B", Artists = ["A"], Album = "S", TrackNumber = 2, DurationMs = 180_000 })).TrackId!.Value;

        var eventsRepo = new PlayEventRepository(library.Writer);
        var journal = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        var snapshotStore = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
        var player = new CoordinatorFakePlayer();
        var coordinator = new PlaybackCoordinator(player, catalogue, null, snapshotStore, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal);

        // Start Track A resumed at 60_000 ms, play 1s to 61_000 ms, then rewind 2s to 59_000 ms and deliver posted native callback!
        coordinator.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Tracks), [tA, tB], StartIndex: 0, StartPositionMs: 60_000));
        var entryA = coordinator.State.Queue.Current!.EntryId;

        library.Time.Advance(TimeSpan.FromSeconds(1));
        player.PositionMs = 61_000;
        coordinator.Tick();

        coordinator.SeekTo(59_000);
        // Simulate Media3's posted onPositionDiscontinuity callback arriving after SeekTo.
        coordinator.OnPositionDiscontinuity(entryA, 61_000, entryA, 59_000, DiscontinuityKind.Seek);

        // Jump forward to 10_000 and advance to Track B BEFORE Track A's second posted seek callback arrives!
        coordinator.SeekTo(10_000);
        coordinator.Next();
        var entryB = coordinator.State.Queue.Current!.EntryId;
        Assert.That(entryB, Is.Not.EqualTo(entryA));

        library.Time.Advance(TimeSpan.FromSeconds(1));
        player.PositionMs = 1_000;
        coordinator.Tick();

        // Delayed seek callback from Track A arrives while Track B is playing: must NOT reset Track B's anchor!
        coordinator.OnPositionDiscontinuity(entryA, 59_000, entryA, 10_000, DiscontinuityKind.Seek);

        library.Time.Advance(TimeSpan.FromSeconds(1));
        player.PositionMs = 2_000;
        coordinator.Tick();
        coordinator.Stop();

        await journal.FlushAsync();
        var events = await eventsRepo.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[0].TrackId, Is.EqualTo(tA));
            Assert.That(events[0].PlayedMs, Is.EqualTo(1_000), "Short backward seek + posted callback did not count [59_000, 61_000).");
            Assert.That(events[1].TrackId, Is.EqualTo(tB));
            Assert.That(events[1].PlayedMs, Is.EqualTo(2_000), "Delayed seek callback from Track A did not corrupt Track B's anchor.");
        });
    }

    [Test]
    public async Task Recovery_SynchronizesConcurrentCallers_PropagatesAndRetriesAfterFailure_AndMeasuresSilenceFromLastSound()
    {
        // Part 1: Failure during RecoverAsync propagates and does NOT cache success, allowing retry before playback!
        var brokenDir = Path.Combine(_directory, "broken");
        Directory.CreateDirectory(brokenDir);
        var dbPath = Path.Combine(brokenDir, "recover.db");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 10, 11, 55, 0, TimeSpan.Zero));
        var db = new LibraryDatabase(dbPath);

        // Writer migrated with schema, seeded with a dangling open event, and armed with a failing UPDATE trigger so CloseDanglingAsKilledAsync fails!
        await using (var faultedWriter = new LibraryDbWriter(db, NullLogger<LibraryDbWriter>.Instance))
        {
            await faultedWriter.MigrateAsync(new MigrationRunner());
            var repo = new PlayEventRepository(faultedWriter);
            await repo.InsertOpenAsync(new NewPlayEvent(
                10, 100, "sess-old", clock.GetUtcNow().ToUnixTimeMilliseconds(), 0, 180_000, 0,
                PlaybackSurfaces.Tracks, null, "user", EventRoute.Speaker, null, null));
            await faultedWriter.ExecuteAsync(c => c.Execute(
                """
                CREATE TRIGGER fail_recover_once BEFORE UPDATE ON play_event
                BEGIN
                    SELECT RAISE(ABORT, 'simulated recovery write failure');
                END;
                """));

            var journal = new ListeningJournal(repo, clock, NullLogger<ListeningJournal>.Instance);

            // Launch two concurrent RecoverAsync calls -> both observe the SqliteException and recovery is NOT cached as succeeded!
            var t1 = journal.RecoverAsync();
            var t2 = journal.RecoverAsync();
            Assert.ThrowsAsync<SqliteException>(async () => await t1);
            Assert.ThrowsAsync<SqliteException>(async () => await t2);

            // Drop the fault trigger and retry RecoverAsync() concurrently on the SAME ListeningJournal instance!
            await faultedWriter.ExecuteAsync(c => c.Execute("DROP TRIGGER fail_recover_once;"));
            await Task.WhenAll(journal.RecoverAsync(), journal.RecoverAsync());
            var recoveredRow = (await repo.GetAllAsync()).Single();
            Assert.That(recoveredRow.EndReason, Is.EqualTo(PlayEndReason.Killed));
        }

        // Part 2: Pause at 12:00, press Stop at 12:20, restart process, and play at 12:35 -> 35 min since last sound (> 30 min) -> NEW session and null prev_track_id!
        var sessionDbPath = Path.Combine(_directory, "session-silence.db");
        var sessionClock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 10, 11, 55, 0, TimeSpan.Zero));
        string initialSessionId;
        {
            var sdb = new LibraryDatabase(sessionDbPath);
            await using var writer = new LibraryDbWriter(sdb, NullLogger<LibraryDbWriter>.Instance);
            await writer.MigrateAsync(new MigrationRunner());
            var repo = new PlayEventRepository(writer);
            var journal = new ListeningJournal(repo, sessionClock, NullLogger<ListeningJournal>.Instance);
            await journal.RecoverAsync();

            journal.SoundStarted(AlbumEntry(1, 101, "1", PlaybackInitiator.User), 1001, 300_000);
            for (var min = 1; min <= 5; min++)
            {
                for (var s = 1; s <= 60; s++)
                {
                    sessionClock.Advance(TimeSpan.FromSeconds(1));
                    journal.Tick(((min - 1) * 60 + s) * 1_000L);
                }
            }

            // Now at 12:00: pause!
            journal.Paused(PauseReason.User, 300_000);
            // Advance 20 minutes to 12:20 while silent on pause, then Stop!
            sessionClock.Advance(TimeSpan.FromMinutes(20));
            journal.Stopped(StopReason.Stop, 300_000);
            await journal.FlushAsync();

            initialSessionId = (await repo.GetAllAsync()).Single().SessionId;
        }

        // Process restarts; play at 12:35 (15 min after Stop, 35 min after last sound at 12:00!).
        {
            sessionClock.Advance(TimeSpan.FromMinutes(15));
            var sdb = new LibraryDatabase(sessionDbPath);
            await using var writer = new LibraryDbWriter(sdb, NullLogger<LibraryDbWriter>.Instance);
            await writer.MigrateAsync(new MigrationRunner());
            var repo = new PlayEventRepository(writer);
            var journal = new ListeningJournal(repo, sessionClock, NullLogger<ListeningJournal>.Instance);
            await journal.RecoverAsync();

            journal.SoundStarted(AlbumEntry(2, 102, "1", PlaybackInitiator.User), 1002, 180_000);
            sessionClock.Advance(TimeSpan.FromSeconds(5));
            journal.Tick(5_000);
            journal.Stopped();
            await journal.FlushAsync();

            var all = await repo.GetAllAsync();
            Assert.Multiple(() =>
            {
                Assert.That(all, Has.Count.EqualTo(2));
                Assert.That(all[1].SessionId, Is.Not.EqualTo(initialSessionId), "35 minutes of silence since 12:00 pause must open a new session.");
                Assert.That(all[1].PrevTrackId, Is.Null, "First event of the new session must have null prev_track_id.");
            });
        }
    }

    [Test]
    public async Task QueueSelectionOverride_SurvivesPauseAndRecovery_AndClearsWhenRepeatAllReachesEntryAutomatically()
    {
        await using var library = await TempLibrary.CreateAsync();
        var p1 = library.Lib("Rep", "01.mp3");
        var p2 = library.Lib("Rep", "02.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [1]);
        await File.WriteAllBytesAsync(p2, [2]);
        var t1 = (await library.IndexAsync(p1, new TagSnapshot { Title = "T1", Artists = ["A"], Album = "Alb", TrackNumber = 1, DurationMs = 60_000 })).TrackId!.Value;
        var t2 = (await library.IndexAsync(p2, new TagSnapshot { Title = "T2", Artists = ["A"], Album = "Alb", TrackNumber = 2, DurationMs = 60_000 })).TrackId!.Value;
        var releaseId = (await library.Queries.GetReleasesAsync()).Single().Id;

        var snapshotStore = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var eventsRepo = new PlayEventRepository(library.Writer);
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());

        long entry2Id;
        {
            var journal1 = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
            await journal1.RecoverAsync();
            var player1 = new CoordinatorFakePlayer();
            var coord1 = new PlaybackCoordinator(player1, catalogue, null, snapshotStore, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal1);

            coord1.PlayContext(new QueueContext(
                new QueueSource(PlaybackSurfaces.Album, releaseId.ToString(CultureInfo.InvariantCulture)),
                [t1, t2],
                StartIndex: 0));
            coord1.SetRepeat(RepeatMode.All);
            entry2Id = coord1.State.Queue.Entries[1].EntryId;

            // Tap entry 2 in the queue -> user-selected override for this occurrence!
            coord1.JumpTo(entry2Id);
            library.Time.Advance(TimeSpan.FromSeconds(5));
            player1.PositionMs = 5_000;
            coord1.Tick();
            coord1.Pause();
            await journal1.FlushAsync();
            await library.Writer.ExecuteAsync(_ => { });
        }

        // Simulate process restart: restore persisted snapshot, resume entry 2 (still 'user'), then advance t2 -> t1 -> Repeat All back to entry 2 ('auto')!
        {
            library.Time.Advance(TimeSpan.FromMinutes(1));
            var journal2 = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
            await journal2.RecoverAsync();
            var player2 = new CoordinatorFakePlayer();
            var coord2 = new PlaybackCoordinator(player2, catalogue, null, snapshotStore, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal2);

            var snapshot = await snapshotStore.ReadAsync();
            coord2.Restore(snapshot, installWindow: true);
            coord2.Play(); // Resumes entry 2 after process recovery -> must STILL be 'user'!
            library.Time.Advance(TimeSpan.FromSeconds(5));
            player2.PositionMs = 10_000;
            coord2.Tick();

            // Natural completion of entry 2 -> wraps via Repeat All to entry 1 ('auto'), then entry 1 finishes -> wraps back to entry 2 ('auto')!
            coord2.OnEnded(); // -> t1
            library.Time.Advance(TimeSpan.FromSeconds(5));
            player2.PositionMs = 5_000;
            coord2.Tick();

            coord2.OnEnded(); // -> back to entry 2 automatically!
            Assert.That(coord2.State.Queue.Current!.EntryId, Is.EqualTo(entry2Id));
            library.Time.Advance(TimeSpan.FromSeconds(5));
            player2.PositionMs = 5_000;
            coord2.Tick();
            coord2.Stop();
            await journal2.FlushAsync();

            var all = await eventsRepo.GetAllAsync();
            Assert.Multiple(() =>
            {
                Assert.That(all, Has.Count.EqualTo(5));
                Assert.That(all[1].TrackId, Is.EqualTo(t2));
                Assert.That(all[1].InitiatedBy, Is.EqualTo("user"));
                Assert.That(all[2].TrackId, Is.EqualTo(t2));
                Assert.That(all[2].InitiatedBy, Is.EqualTo("user"), "Selection override survived process recovery.");
                Assert.That(all[3].TrackId, Is.EqualTo(t1));
                Assert.That(all[3].InitiatedBy, Is.EqualTo("auto"), "Initial PlayContext override on t1 also cleared.");
                Assert.That(all[4].TrackId, Is.EqualTo(t2));
                Assert.That(all[4].InitiatedBy, Is.EqualTo("auto"), "Repeat All reaching tapped entry 2 recorded 'auto'.");
            });
        }
    }

    [Test]
    public async Task BufferingFollowedByNoisyOrFocusLoss_AndNoOpNextBeforeAppend_AndBluetoothScoMapping()
    {
        await using var library = await TempLibrary.CreateAsync();
        var p1 = library.Lib("Buf", "01.mp3");
        var p2 = library.Lib("Buf", "02.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [1]);
        await File.WriteAllBytesAsync(p2, [2]);
        var t1 = (await library.IndexAsync(p1, new TagSnapshot { Title = "B1", Artists = ["A"], Album = "Buf", TrackNumber = 1, DurationMs = 60_000 })).TrackId!.Value;
        var t2 = (await library.IndexAsync(p2, new TagSnapshot { Title = "B2", Artists = ["A"], Album = "Buf", TrackNumber = 2, DurationMs = 60_000 })).TrackId!.Value;

        var snapshotStore = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var eventsRepo = new PlayEventRepository(library.Writer);
        var journal = new ListeningJournal(eventsRepo, library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
        var player = new CoordinatorFakePlayer();
        var coordinator = new PlaybackCoordinator(player, catalogue, null, snapshotStore, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal);

        // Finding 17: Android AudioDeviceInfo.TYPE_BLUETOOTH_SCO (7) classifies as Bluetooth -> bt_headphones with device name!
        var scoKind = AudioOutputPolicy.Classify(7);
        Assert.That(scoKind, Is.EqualTo(OutputKind.Bluetooth));
        coordinator.SetOutput(new OutputDevice(scoKind, "Car Hands-Free SCO"));

        // 1. Start single-track queue [t1]; press Next() at end (no successor, playback continues), then append t2 and finish naturally!
        coordinator.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Tracks), [t1], StartIndex: 0));
        library.Time.Advance(TimeSpan.FromSeconds(5));
        player.PositionMs = 5_000;
        coordinator.Tick();

        coordinator.Next(); // No-op Next on final track!
        coordinator.Insert([t2], next: false);
        player.PositionMs = 60_000;
        // Simulate natural Media3 auto-transition to appended t2: must record 'completed', NOT stale 'skip_next'!
        player.CurrentIndex = 1;
        player.PositionMs = 0;
        coordinator.OnMediaTransition(mediaReason: MediaTransitionReason.Auto, outgoingPositionMs: 60_000);

        // 2. Now on t2: simulate buffering (IsPlaying = false while WantsPlayback = true), followed by becoming-noisy callback!
        library.Time.Advance(TimeSpan.FromSeconds(4));
        player.PositionMs = 4_000;
        coordinator.Tick();

        player.EnterBuffering();
        coordinator.ObservePlayer(transientFocusLoss: false, pauseReason: null);
        Assert.That(journal.IsOpenEventPaused, Is.False, "Buffering must not prematurely mark a user pause.");

        // Headphones unplug during buffering -> WantsPlayback becomes false with PauseReason.Noisy!
        player.Pause();
        coordinator.ObservePlayer(transientFocusLoss: false, pauseReason: PauseReason.Noisy);
        Assert.That(journal.IsOpenEventPaused, Is.True);
        library.Time.Advance(TimeSpan.FromMinutes(31));
        coordinator.Tick();

        // 3. Resume playback, enter buffering again, then lose audio focus transiently during buffering!
        player.Play();
        coordinator.ObservePlayer(transientFocusLoss: false, pauseReason: null);
        library.Time.Advance(TimeSpan.FromSeconds(3));
        player.PositionMs = 7_000;
        coordinator.Tick();

        player.EnterBuffering();
        coordinator.ObservePlayer(transientFocusLoss: false, pauseReason: null);
        coordinator.ObservePlayer(transientFocusLoss: true, pauseReason: null);
        Assert.That(journal.IsOpenEventPaused, Is.True);
        library.Time.Advance(TimeSpan.FromMinutes(31));
        coordinator.Tick();

        await journal.FlushAsync();
        var events = await eventsRepo.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[0].Route, Is.EqualTo(EventRoute.BtHeadphones));
            Assert.That(events[0].RouteName, Is.EqualTo("Car Hands-Free SCO"));
            Assert.That(events[0].EndReason, Is.EqualTo(PlayEndReason.Completed), "No-op Next did not leave a stale SkipNext intent.");

            Assert.That(events[1].EndReason, Is.EqualTo(PlayEndReason.Interrupted));
            Assert.That(events[1].SignalIgnore, Is.EqualTo(SignalIgnoreReason.OutputDisconnected));

            Assert.That(events[2].EndReason, Is.EqualTo(PlayEndReason.Interrupted));
            Assert.That(events[2].SignalIgnore, Is.EqualTo(SignalIgnoreReason.FocusLoss));
        });
    }

    private static QueueEntry AlbumEntry(long entryId, long trackId, string albumId, PlaybackInitiator initiator)
        => new(entryId, trackId, QueuePart.Source, (int)entryId - 1, new QueueOrigin(PlaybackSurfaces.Album, albumId, initiator));

    private static void AdvanceSeconds(PlayedIntervals intervals, int fromSecond, int toSecond)
    {
        for (var s = fromSecond + 1; s <= toSecond; s++)
        {
            intervals.AdvanceTo(s * 1_000L);
        }
    }

    private sealed class JournalHarness : IAsyncDisposable
    {
        private JournalHarness(
            LibraryDatabase database,
            LibraryDbWriter writer,
            PlayEventRepository events,
            ListenStatsRepository stats,
            ListeningJournal journal,
            FakeTimeProvider clock)
        {
            Database = database;
            Writer = writer;
            Events = events;
            Stats = stats;
            Journal = journal;
            Clock = clock;
        }

        public LibraryDatabase Database { get; }

        public LibraryDbWriter Writer { get; }

        public PlayEventRepository Events { get; }

        public ListenStatsRepository Stats { get; }

        public ListeningJournal Journal { get; }

        public FakeTimeProvider Clock { get; }

        public static async Task<JournalHarness> CreateAsync(
            string directory,
            DateTimeOffset? start = null,
            TimeZoneInfo? localTimeZone = null)
        {
            var clock = new FakeTimeProvider((start ?? new DateTimeOffset(2026, 4, 1, 10, 0, 0, TimeSpan.Zero)).ToUniversalTime());
            if (localTimeZone is not null)
            {
                clock.SetLocalTimeZone(localTimeZone);
            }

            var db = new LibraryDatabase(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".db"));
            var writer = new LibraryDbWriter(db, NullLogger<LibraryDbWriter>.Instance);
            await writer.MigrateAsync(new MigrationRunner());
            var events = new PlayEventRepository(writer);
            var stats = new ListenStatsRepository(writer);
            var journal = new ListeningJournal(events, clock, NullLogger<ListeningJournal>.Instance, new JournalTuning());
            await journal.RecoverAsync();
            return new JournalHarness(db, writer, events, stats, journal, clock);
        }

        public void PlaySeconds(int fromSecond, int toSecond)
        {
            for (var s = fromSecond + 1; s <= toSecond; s++)
            {
                Clock.Advance(TimeSpan.FromSeconds(1));
                Journal.Tick(s * 1_000L);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Journal.FlushAsync();
            await Writer.DisposeAsync();
        }
    }

    private sealed class CoordinatorFakePlayer : IPlaybackPlayer
    {
        public List<WindowItem> Items { get; private set; } = [];

        public int CurrentIndex { get; set; } = -1;

        public long PositionMs { get; set; }

        public long TrackDurationMs { get; set; } = 60_000;

        public long? DurationMs => TrackDurationMs;

        public bool IsPlaying { get; private set; }

        public bool WantsPlayback { get; private set; }

        public bool LoudnessAvailable => true;

        public void EnterBuffering()
        {
            IsPlaying = false;
            WantsPlayback = true;
        }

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
}
