using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The queue, the listening journal and the saved state around a crossfade.
/// </summary>
public sealed class CrossfadeCoordinatorTests
{
    private const long Length = 240_000;

    [TearDown]
    public void ClearPools() => SqliteConnection.ClearAllPools();

    [Test]
    public async Task AnAlbumInOrderPlaysGaplessAndShuffledItCrossfades()
    {
        await using var rig = await Rig.CreateAsync(album: true);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(2);
        var resets = rig.Player.Resets;

        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Gapless), "the third track into the fourth");
            Assert.That(rig.Player.Plans.Last(), Is.EqualTo(rig.Coordinator.Transition), "the player knows the plan");
        });

        rig.Coordinator.SetShuffle(true);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Crossfade));
        Assert.That(rig.Coordinator.Transition.DurationMs, Is.EqualTo(6_000));

        rig.Coordinator.SetCrossfade(12);
        Assert.That(rig.Coordinator.Transition.DurationMs, Is.EqualTo(12_000), "a new setting applies to the next transition");
        rig.Coordinator.SetCrossfade(0);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Gapless), "off: gapless again");
        Assert.That(rig.Player.Resets, Is.EqualTo(resets + 0), "the track that plays is not restarted by the setting");

        rig.Coordinator.SetCrossfade(6);
        rig.Coordinator.SetTimer(SleepChoice.EndOfTrack);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.End), "the sleep timer «до конца трека»: nothing follows");
        rig.Coordinator.SetTimer(SleepChoice.Off);
        rig.Coordinator.SetRepeat(RepeatMode.One);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Gapless), "«Повтор одного»");
    }

    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public async Task ACopyTheOwnerPutInPlaceOfTheNextFileIsPreparedAgain(bool byOwner, int revision)
    {
        await using var rig = await Rig.CreateAsync(album: false);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        var plan = rig.Coordinator.Transition;

        rig.Coordinator.OnLibraryChange(new([rig.Tracks[1]], LibraryChangeKind.Updated)
        {
            PrimaryFilesChanged = true, CopiesReplaced = true, ByOwner = byOwner,
        });

        Assert.That(rig.Coordinator.Transition, Is.EqualTo(plan with { NextRevision = revision }));
    }

    [Test]
    public async Task AMixCrossfadesPastATrackTheOwnerDislikes()
    {
        await using var rig = await Rig.CreateAsync(album: false);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO taste_signal(action_id,kind,target_type,target_id,created_at_utc,surface,context_track_id)
            SELECT 'a','less_like','recording',recording_id,1,'x',id FROM track WHERE id=@id;
            """, ("@id", rig.Tracks[1])));
        rig.Coordinator.SetCrossfade(6);
        rig.Coordinator.PlayContext(new(new QueueSource(Core.Recommendations.RecommendationSurfaces.Mix, "issue:1"), rig.Tracks) { AsWhole = true });

        Assert.That(rig.Coordinator.Transition, Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, 6_000, rig.Entry(0), rig.Entry(2))));
    }

    [Test]
    public async Task TheJournalCompletesTheOldTrackAndStartsTheNewOneAtTheOverlap()
    {
        await using var rig = await Rig.CreateAsync(album: false);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        Assert.That(rig.Coordinator.Transition, Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, 6_000,
            rig.Entry(0), rig.Entry(1))), "a mix crossfades");

        rig.PlayTo(Length - 6_000);
        var overlapAt = rig.Library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        rig.Crossfade(Length - 6_000, 6_000);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Current!.EntryId, Is.EqualTo(rig.Entry(1)), "the queue is on the new track");
            Assert.That(rig.Coordinator.State.PositionMs, Is.Zero);
        });

        rig.PlayTo(4_000);
        rig.Coordinator.Next();
        await rig.Journal.FlushAsync();
        var events = await rig.Events.GetAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[0].TrackId, Is.EqualTo(rig.Tracks[0]));
            Assert.That(events[0].EndReason, Is.EqualTo(PlayEndReason.Completed), "the track that went into the crossfade at its end is completed");
            Assert.That(events[0].MaxPosMs, Is.EqualTo(Length), "the start of the overlap plus its length");
            Assert.That(events[1].TrackId, Is.EqualTo(rig.Tracks[1]));
            Assert.That(events[1].StartedAtUtc, Is.EqualTo(overlapAt), "the new track starts at the start of the overlap");
            Assert.That(events[1].InitiatedBy, Is.EqualTo("auto"));
            Assert.That(events[1].EndReason, Is.EqualTo(PlayEndReason.SkipNext), "a skip during the crossfade skips the new track");
            Assert.That(events[2].TrackId, Is.EqualTo(rig.Tracks[2]));
        });
    }

    [Test]
    public async Task PreviousDuringTheCrossfadeReturnsToTheStartOfTheNewTrack()
    {
        await using var rig = await Rig.CreateAsync(album: false);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        rig.PlayTo(Length - 6_000);
        rig.Crossfade(Length - 6_000, 6_000);
        rig.PlayTo(2_000);

        rig.Coordinator.Previous();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Current!.EntryId, Is.EqualTo(rig.Entry(1)), "the new track stays");
            Assert.That(rig.Player.PositionMs, Is.Zero);
        });

        // After the overlap «Предыдущий» in the first seconds goes back to the previous track as usual.
        rig.Player.IsCrossfading = false;
        rig.Coordinator.Previous();
        Assert.That(rig.Coordinator.State.Queue.Current!.EntryId, Is.EqualTo(rig.Entry(0)));
    }

    [Test]
    public async Task AProcessKilledRightAfterTheHandoverResumesTheNewTrackFromItsStart()
    {
        await using var rig = await Rig.CreateAsync(album: false);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        rig.PlayTo(Length - 6_000);
        rig.Crossfade(Length - 6_000, 6_000);
        // Only the writes already started finish: no checkpoint is forced.
        await rig.Coordinator.WaitForPendingWritesAsync();

        var (saved, next, player) = await rig.RestartAsync();
        Assert.Multiple(() =>
        {
            Assert.That(saved.Queue.Current!.EntryId, Is.EqualTo(rig.Entry(1)), "the handover is saved at once");
            Assert.That(next.State.Queue.Current!.TrackId, Is.EqualTo(rig.Tracks[1]), "the track that faded in");
            Assert.That(player.PositionMs, Is.Zero);
            Assert.That(player.IsPlaying, Is.True);
        });
    }

    [Test]
    public async Task AProcessKilledDuringTheOverlapResumesTheNewTrackAtItsSavedPosition()
    {
        await using var rig = await Rig.CreateAsync(album: false);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        rig.PlayTo(Length - 6_000);
        rig.Crossfade(Length - 6_000, 6_000);
        rig.PlayTo(3_000);
        await rig.Coordinator.WaitForPendingWritesAsync();

        var (saved, next, player) = await rig.RestartAsync();
        Assert.Multiple(() =>
        {
            Assert.That(saved.Queue.Current!.EntryId, Is.EqualTo(rig.Entry(1)), "never the track that faded out");
            Assert.That(saved.PositionMs, Is.InRange(0, 3_000));
            Assert.That(next.State.Queue.Current!.TrackId, Is.EqualTo(rig.Tracks[1]));
            Assert.That(player.PositionMs, Is.EqualTo(saved.PositionMs), "from the last position written");
            Assert.That(player.IsPlaying, Is.True);
        });
    }

    [Test]
    public async Task AMissingNextTrackIsSkippedWithoutACrossfadeIntoTheOneAfter()
    {
        await using var rig = await Rig.CreateAsync(album: false);
        var messages = new List<PlaybackMessage>();
        rig.Coordinator.Message += (_, message) => messages.Add(message);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        var (b, c) = (rig.Entry(1), rig.Entry(2));
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Crossfade));

        rig.Coordinator.OnLibraryChange(new([rig.Tracks[1]], LibraryChangeKind.Missing));
        Assert.Multiple(() =>
        {
            Assert.That(rig.Player.Items.Select(item => item.Entry.EntryId), Does.Not.Contain(b), "the window leaves the missing track out");
            Assert.That(rig.Player.Items[rig.Player.CurrentIndex + 1].Entry.EntryId, Is.EqualTo(c));
            Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Gapless), "no crossfade over a track that is skipped");
        });

        rig.PlayTo(Length);
        rig.Player.NextNatively();
        rig.Coordinator.OnMediaTransition(null, MediaTransitionReason.Auto, Length);
        await rig.Journal.FlushAsync();
        var events = await rig.Events.GetAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Current!.EntryId, Is.EqualTo(c));
            Assert.That(events[0].TrackId, Is.EqualTo(rig.Tracks[0]));
            Assert.That(events[0].EndReason, Is.EqualTo(PlayEndReason.Completed));
            Assert.That(events.Select(e => e.TrackId), Does.Not.Contain(rig.Tracks[1]));
            Assert.That(messages.Where(m => m.Kind == PlaybackMessageKind.FileMissing).Select(m => m.TrackId),
                Is.EqualTo(new long?[] { rig.Tracks[1] }), "the listener hears why it was skipped");
        });
    }

    [Test]
    public async Task TheFileThatFadesOutStaysLeasedUntilTheOverlapEnds()
    {
        await using var rig = await Rig.CreateAsync(album: false);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        var outgoing = rig.Player.Items[0].Track.Path!;
        rig.PlayTo(Length - 6_000);
        rig.Crossfade(Length - 6_000, 6_000);
        rig.PlayTo(1_000);
        rig.Coordinator.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(rig.Leases.IsHeld(outgoing), Is.True, "it still plays");
            Assert.That(rig.Leases.TryRunUnleased(outgoing, () => { }), Is.False, "a replacement waits");
        });

        rig.Player.IsCrossfading = false;
        rig.Coordinator.OnCrossfadeFinished();
        Assert.That(rig.Leases.IsHeld(outgoing), Is.False, "released with the old player");
        Assert.That(rig.Leases.IsHeld(rig.Player.Items[rig.Player.CurrentIndex].Track.Path!), Is.True);
    }

    [Test]
    public async Task AnAlbumReorderedByHandCrossfades()
    {
        await using var rig = await Rig.CreateAsync(album: true);
        rig.Coordinator.SetCrossfade(6);
        rig.Start(0);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Gapless));

        // The third track goes up and the second one back in front of it: the order of the album, but put together by hand.
        var second = rig.Entry(1);
        rig.Coordinator.Move(rig.Entry(2), 0);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Crossfade));
        rig.Coordinator.Move(second, 0);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Coordinator.State.Queue.Entries.Select(entry => entry.TrackId), Is.EqualTo(rig.Tracks));
            Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Crossfade));
        });

        // Playing the album again starts from its own order.
        rig.Start(0);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Gapless));
    }

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(TempLibrary library, long[] tracks, long release, LibraryPlaybackCatalogue catalogue, MemoryStore store,
            PlayEventRepository events, ListeningJournal journal)
        {
            Library = library;
            Tracks = tracks;
            Release = release;
            Catalogue = catalogue;
            Store = store;
            Events = events;
            Journal = journal;
            Coordinator = new(Player, catalogue, null, store, library.Time, NullLogger<PlaybackCoordinator>.Instance, journal: journal,
                fileLeases: Leases);
        }

        internal TempLibrary Library { get; }
        internal long[] Tracks { get; }
        internal long Release { get; }
        internal LibraryPlaybackCatalogue Catalogue { get; }
        internal MemoryStore Store { get; }
        internal PlayEventRepository Events { get; }
        internal ListeningJournal Journal { get; }
        internal CrossfadePlayerFake Player { get; } = new();
        internal PlaybackFileLeases Leases { get; } = new();
        internal PlaybackCoordinator Coordinator { get; }

        internal static async Task<Rig> CreateAsync(bool album)
        {
            var library = await TempLibrary.CreateAsync();
            var tracks = new List<long>();
            for (var number = 1; number <= 5; number++)
            {
                var path = library.Lib(album ? "Album" : $"Single {number}", $"{number:00}.mp3");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, [1, 2, 3, (byte)number]);
                var tags = new TagSnapshot
                {
                    Title = $"Трек {number}",
                    Artists = [album ? "Кино" : $"Исполнитель {number}"],
                    Album = album ? "Альбом" : $"Сингл {number}",
                    TrackNumber = album ? number : 1,
                    DurationMs = Length,
                };
                tracks.Add((await library.IndexAsync(path, tags)).TrackId!.Value);
            }

            var release = (await library.Queries.GetReleasesAsync()).First().Id;
            var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
            var store = new MemoryStore();
            var events = new PlayEventRepository(library.Writer);
            var journal = new ListeningJournal(events, library.Time, NullLogger<ListeningJournal>.Instance);
            await journal.RecoverAsync();
            return new(library, [.. tracks], release, catalogue, store, events, journal);
        }

        internal long Entry(int index) => Coordinator.State.Queue.Entries[index].EntryId;

        internal void Start(int index) => Coordinator.PlayContext(new(
            new QueueSource(PlaybackSurfaces.Album, Release.ToString(CultureInfo.InvariantCulture)), Tracks, index));

        // Plays the current track up to a position, a second at a time.
        internal void PlayTo(long positionMs)
        {
            while (Player.PositionMs < positionMs)
            {
                var step = Math.Min(1_000, positionMs - Player.PositionMs);
                Library.Time.Advance(TimeSpan.FromMilliseconds(step));
                Player.PositionMs += step;
                Coordinator.Tick();
            }
        }

        // The deck makes the next item the lead at the start of the overlap and tells the queue.
        internal void Crossfade(long startMs, long durationMs)
        {
            var from = Coordinator.State.Queue.Current!.EntryId;
            Player.StartCrossfade();
            Coordinator.OnCrossfadeStarted(new(from, Player.Items[Player.CurrentIndex].Entry.EntryId, startMs, durationMs));
        }

        // The process is gone; a new one reads the saved state and the headset button resumes.
        internal async Task<(PlaybackSnapshot Saved, PlaybackCoordinator Next, CrossfadePlayerFake Player)> RestartAsync()
        {
            var saved = await Store.ReadAsync();
            var player = new CrossfadePlayerFake();
            var next = new PlaybackCoordinator(player, Catalogue, null, Store, Library.Time, NullLogger<PlaybackCoordinator>.Instance);
            next.Restore(saved);
            next.Play();
            return (saved, next, player);
        }

        public async ValueTask DisposeAsync()
        {
            await Journal.FlushAsync();
            await Coordinator.WaitForPendingWritesAsync();
            await Library.DisposeAsync();
        }
    }

    // The saved state as the database keeps it: the last snapshot written.
    private sealed class MemoryStore : IPlaybackSnapshotStore
    {
        private PlaybackSnapshot _last = PlaybackSnapshot.Empty;

        public Task<PlaybackSnapshot> ReadAsync() => Task.FromResult(_last);

        public Task SaveAsync(PlaybackSnapshot snapshot, bool writeQueue)
        {
            _last = snapshot;
            return Task.CompletedTask;
        }
    }

    private sealed class CrossfadePlayerFake : IPlaybackPlayer
    {
        public List<WindowItem> Items { get; private set; } = [];
        public List<TransitionPlan> Plans { get; } = [];
        public int Resets { get; private set; }
        public int CurrentIndex { get; private set; } = -1;
        public long PositionMs { get; set; }
        public long? DurationMs => Length;
        public bool IsPlaying { get; private set; }
        public bool WantsPlayback { get; private set; }
        public bool LoudnessAvailable => true;
        public bool IsCrossfading { get; set; }

        public void StartCrossfade()
        {
            CurrentIndex++;
            PositionMs = 0;
            IsCrossfading = true;
        }

        public void NextNatively()
        {
            CurrentIndex++;
            PositionMs = 0;
        }

        public void SetTransition(TransitionPlan plan) => Plans.Add(plan);

        public void SetWindow(PlaybackWindow window, long positionMs)
        {
            Resets++;
            IsCrossfading = false;
            Items = [.. window.Items];
            CurrentIndex = window.CurrentIndex;
            PositionMs = positionMs;
        }

        public void AddItems(int index, IReadOnlyList<WindowItem> items)
        {
            Items.InsertRange(index, items);
            if (index <= CurrentIndex)
                CurrentIndex += items.Count;
        }

        public void RemoveItems(int start, int end)
        {
            Items.RemoveRange(start, end - start);
            if (start < CurrentIndex)
                CurrentIndex -= end - start;
        }

        public void Seek(int index, long positionMs)
        {
            CurrentIndex = index;
            PositionMs = positionMs;
        }

        public void Pause() => IsPlaying = WantsPlayback = false;
        public void Play() => IsPlaying = WantsPlayback = Items.Count > 0;
        public void SetRepeatOne(bool enabled) { }
        public void SetPauseAtEnd(bool enabled) { }
        public void SetVolume(float volume) { }
        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains) { }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SmoothUsesFreshMeasurementsWithoutRestartingThePlayingTrack(bool album)
    {
        await using var rig = await Rig.CreateAsync(album);
        rig.Start(0);
        var resets = rig.Player.Resets;
        rig.Coordinator.SetCrossfade(0, smooth: true);
        Assert.That(rig.Coordinator.Transition.DurationMs, Is.EqualTo(album ? 0 : 4000));
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO track_transition SELECT id,0,'major',1,2000,235000,215000,3 FROM file;
            """));
        await rig.Coordinator.OnMeasurementsChangedAsync(rig.Tracks);
        var withoutModel = rig.Coordinator.Transition;
        Assert.That(withoutModel.DurationMs, Is.EqualTo(album ? 0 : 6000));
        Assert.That(withoutModel.StartMs, Is.EqualTo(album ? (long?)null : 215000));
        Assert.That(withoutModel.IncomingStartMs, Is.EqualTo(album ? 0 : 2000));

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO track_vec(recording_id,model,state,bpm) SELECT id,'model','done',120 FROM recording;
            """));
        await rig.Coordinator.OnMeasurementsChangedAsync(rig.Tracks);
        var plan = rig.Coordinator.Transition;
        Assert.That(plan.DurationMs, Is.EqualTo(album ? 0 : 12000));
        Assert.That(plan.StartMs, Is.EqualTo(album ? (long?)null : 215000));
        Assert.That(plan.IncomingStartMs, Is.EqualTo(album ? 0 : 2000));
        Assert.That(rig.Player.Resets, Is.EqualTo(resets));
        rig.Coordinator.SetCrossfade(0, smooth: false);
        Assert.That(rig.Coordinator.Transition.Style, Is.EqualTo(TransitionStyle.Gapless));
    }
}
