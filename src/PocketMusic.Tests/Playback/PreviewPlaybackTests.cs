using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The preview in the main player: the queue from before it comes back, and nothing about it reaches the journal.
/// </summary>
public sealed class PreviewPlaybackTests
{
    private static readonly PreviewItem Stream = new("YouTubeMusic:vid00000001", "https://stream.example/a", new Dictionary<string, string>(), "Creep", "Radiohead", 239_000);

    private sealed class Rig
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

        public PreviewPlayer Player { get; } = new();

        public Marker Marker { get; } = new();

        public Snapshots Store { get; } = new();

        public Catalogue Catalogue { get; } = new();

        public PlaybackCoordinator Engine { get; }

        public List<PlaybackMessage> Messages { get; } = [];

        public Rig(int tracks = 3)
        {
            Engine = new PlaybackCoordinator(Player, Catalogue, null, Store, Clock, NullLogger<PlaybackCoordinator>.Instance, previewMarker: Marker);
            Engine.Message += (_, message) => Messages.Add(message);
            Tracks = Enumerable.Range(1, tracks).Select(i => (long)i).ToArray();
        }

        public long[] Tracks { get; }

        public void StartAlbum(int index = 0) => Engine.PlayContext(new(new("album"), Tracks, index));
    }

    [Test]
    public void AnAddressThatTheStreamPolicyRefusesNeverReachesThePlayer()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Engine.PreviewAddressPolicy = PreviewStreamPolicy.IsAllowed;

        rig.Engine.StartPreview(Stream);

        Assert.That(rig.Player.Preview, Is.Null);
        Assert.That(rig.Engine.IsPreviewing, Is.False);
        Assert.That(rig.Messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.PreviewFailed));
    }

    [Test]
    public void ATrackHiddenDuringAPreviewIsNotGivenBack()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Player.PositionMs = 40_000;
        rig.Engine.StartPreview(Stream);

        rig.Engine.OnLibraryChange(new([1], Core.Library.LibraryChangeKind.Hidden));
        Assert.That(rig.Engine.IsPreviewing, Is.True, "the fragment goes on");
        rig.Engine.EndPreview();

        Assert.That(rig.Engine.State.Queue.Entries.Select(entry => entry.TrackId), Is.EqualTo(new[] { 2L, 3L }));
        Assert.That((rig.Engine.State.Queue.Current!.TrackId, rig.Engine.PositionMs, rig.Engine.State.IsPlaying), Is.EqualTo((2L, 0L, true)));
    }

    [Test]
    public void HidingTheLastTrackDuringAPreviewLeavesTheShorterQueueStopped()
    {
        var rig = new Rig();
        rig.StartAlbum(2);
        rig.Engine.StartPreview(Stream);

        rig.Engine.OnLibraryChange(new([3], LibraryChangeKind.Hidden));
        Assert.That(rig.Player.IsPlaying, Is.True);
        rig.Engine.OnEnded();

        Assert.That(rig.Player.WantsPlayback, Is.False);
        Assert.That(rig.Store.Last.Ended, Is.True);
        Assert.That(rig.Store.SavedQueue.Entries.Select(entry => entry.TrackId), Is.EqualTo(new[] { 1L, 2L }));
        Assert.That(rig.Engine.State.Queue, Is.EqualTo(rig.Store.SavedQueue));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TheTimerOfTheEndOfTheTrackEndsWithThePreview_AndTheQueueWaitsAtItsPlace(bool pausedByThePlayer)
    {
        var rig = new Rig();
        rig.StartAlbum(1);
        rig.Player.PositionMs = 72_000;
        rig.Engine.StartPreview(Stream);
        rig.Engine.SetTimer(SleepChoice.EndOfTrack);

        if (pausedByThePlayer)
        {
            rig.Player.Pause();
            rig.Engine.OnPauseAtEnd();
        }
        else
        {
            rig.Engine.OnEnded();
        }

        Assert.That((rig.Engine.State.Preview, rig.Engine.State.Sleep.Choice), Is.EqualTo(((PreviewInfo?)null, SleepChoice.Off)));
        Assert.That((rig.Player.WantsPlayback, rig.Engine.State.Queue.Current!.TrackId, rig.Engine.PositionMs), Is.EqualTo((false, 2L, 72_000L)));
        rig.Engine.Play();
        Assert.That((rig.Player.WantsPlayback, rig.Engine.State.Queue.Current!.TrackId, rig.Engine.PositionMs), Is.EqualTo((true, 2L, 72_000L)),
            "the track under the preview has not played to its end");
    }

    [Test]
    public void AQueueThatEndedUnderAPreviewStaysEndedWhenThePreviewIsLeftWithoutIt()
    {
        var rig = new Rig();
        rig.StartAlbum(2);
        rig.Engine.StartPreview(Stream);
        rig.Engine.OnLibraryChange(new([3], LibraryChangeKind.Hidden));

        rig.Engine.EndPreview(restore: false);
        rig.Engine.SetShuffle(true);

        Assert.That((rig.Store.Last.Ended, rig.Player.WantsPlayback), Is.EqualTo((true, false)));
    }

    [Test]
    public void RepeatOne_DoesNotLoopTheFragmentAndComesBackWithTheQueue()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Engine.SetRepeat(RepeatMode.One);
        Assert.That(rig.Player.RepeatOne, Is.True);

        rig.Engine.StartPreview(Stream);
        Assert.That(rig.Player.RepeatOne, Is.False, "the fragment plays once");

        rig.Engine.EndPreview();
        Assert.That(rig.Player.RepeatOne, Is.True, "the queue repeats the track again");
    }

    [Test]
    public void Closing_GivesBackTheTrackAtTheSameSecondAndPlaysBecauseItPlayed()
    {
        var rig = new Rig();
        rig.StartAlbum(1);
        rig.Player.PositionMs = 72_000;

        rig.Engine.StartPreview(Stream);

        Assert.That(rig.Engine.State.Preview, Is.Not.Null);
        Assert.That(rig.Player.Preview, Is.EqualTo(Stream));
        Assert.That(rig.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2), "the logical queue is untouched");

        rig.Engine.EndPreview();

        Assert.That(rig.Engine.State.Preview, Is.Null);
        Assert.That(rig.Player.Items[rig.Player.CurrentIndex].Entry.TrackId, Is.EqualTo(2));
        Assert.That(rig.Player.PositionMs, Is.EqualTo(72_000));
        Assert.That(rig.Player.WantsPlayback, Is.True);
        Assert.That(rig.Engine.State.Queue.Entries, Has.Length.EqualTo(3));
    }

    [Test]
    public void Closing_ASnapshotThatWasPausedStaysPaused()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Player.PositionMs = 12_000;
        rig.Engine.Pause();

        rig.Engine.StartPreview(Stream);
        rig.Engine.EndPreview();

        Assert.That(rig.Player.WantsPlayback, Is.False);
        Assert.That(rig.Player.PositionMs, Is.EqualTo(12_000));
    }

    [Test]
    public void PauseDuringStreamRefreshAlsoKeepsTheRestoredAlbumPaused()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Player.PositionMs = 12_000;
        rig.Engine.StartPreview(Stream);
        rig.Engine.OnPlayerError(PlaybackIssue.StreamExpired);
        rig.Engine.Pause();
        rig.Engine.ReplacePreviewStream(Stream with { StreamUrl = "https://stream.example/b" });
        Assert.That(rig.Player.WantsPlayback, Is.False);

        rig.Engine.EndPreview();
        Assert.That(rig.Player.WantsPlayback, Is.False);
        Assert.That(rig.Player.PositionMs, Is.EqualTo(12_000));
    }

    [Test]
    public void ThePreviewItselfStartsAtTheBeginning()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Player.PositionMs = 50_000;

        rig.Engine.StartPreview(Stream);

        Assert.That(rig.Player.PreviewPosition, Is.Zero);
    }

    [Test]
    public void TheNativeWindowIsEmptyAndTheSavedQueueIsNotRewrittenWhilePreviewing()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Engine.StartPreview(Stream);
        var writes = rig.Store.Writes;

        rig.Clock.Advance(PlaybackTuning.PositionCheckpoint);
        rig.Player.PositionMs = 30_000;
        rig.Engine.Tick();

        Assert.That(rig.Store.Writes, Is.EqualTo(writes), "the checkpoint does not write the position of the preview");
        Assert.That(rig.Store.Last.PositionMs, Is.Not.EqualTo(30_000));
    }

    [Test]
    public void RescanLeavesThePausedPreviewInThePlayerUntilItIsClosed()
    {
        var rig = new Rig();
        rig.StartAlbum(1);
        rig.Player.PositionMs = 12_000;
        rig.Engine.StartPreview(Stream);
        rig.Player.PositionMs = 3_000;
        rig.Engine.Pause();

        rig.Engine.RecheckFiles();

        Assert.That(rig.Player.Items, Is.Empty);
        Assert.That(rig.Engine.State.Preview, Is.Not.Null);
        Assert.That(rig.Player.PositionMs, Is.EqualTo(3_000));
        rig.Engine.EndPreview();
        Assert.That(rig.Player.Items[rig.Player.CurrentIndex].Entry.TrackId, Is.EqualTo(2));
        Assert.That(rig.Player.PositionMs, Is.EqualTo(12_000));
    }

    [Test]
    public void RestoredAccessDuringAPreviewDoesNotPauseTheAlbumOnTheNextScan()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Catalogue.CanReadFiles = false;
        rig.Engine.OnPlayerError(PlaybackIssue.FileMissing);
        rig.Engine.StartPreview(Stream);
        rig.Catalogue.CanReadFiles = true;
        rig.Engine.RecheckFiles();
        Assert.That(rig.Player.Items, Is.Empty);

        rig.Engine.EndPreview();
        rig.Engine.Play();
        rig.Engine.RecheckFiles();
        Assert.That(rig.Player.IsPlaying, Is.True);
    }

    [Test]
    public void ASecondPreviewKeepsTheFirstSnapshot()
    {
        var rig = new Rig();
        rig.StartAlbum(2);
        rig.Player.PositionMs = 5_000;

        rig.Engine.StartPreview(Stream);
        rig.Player.PositionMs = 20_000;
        rig.Engine.StartPreview(Stream with { Ref = "YouTubeMusic:vid00000002" });
        rig.Engine.EndPreview();

        Assert.That(rig.Player.PositionMs, Is.EqualTo(5_000), "the owner's track, not the first preview, is restored");
        Assert.That(rig.Engine.State.Queue.Current!.TrackId, Is.EqualTo(3));
    }

    [Test]
    public void AnAlbumStartedByTheOwnerDropsTheSnapshotInsteadOfRestoringIt()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Engine.StartPreview(Stream);

        rig.Engine.PlayContext(new(new("album"), [7, 8], 1));

        Assert.That(rig.Engine.IsPreviewing, Is.False);
        Assert.That(rig.Engine.State.Queue.Current!.TrackId, Is.EqualTo(8), "what the owner started wins");
        Assert.That(rig.Marker.Cleared, Is.True);
    }

    [Test]
    public void TheEndOfThePreviewStreamRestoresTheQueue()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Player.PositionMs = 9_000;
        rig.Engine.StartPreview(Stream);

        rig.Engine.OnEnded();

        Assert.That(rig.Engine.IsPreviewing, Is.False);
        Assert.That(rig.Player.PositionMs, Is.EqualTo(9_000));
        Assert.That(rig.Engine.State.Queue.Current!.TrackId, Is.EqualTo(1));
    }

    [Test]
    public void ABrokenStreamRestoresTheQueueAndSaysSo()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Engine.StartPreview(Stream);

        rig.Engine.OnPlayerError(PlaybackIssue.DecodeFailed);

        Assert.That(rig.Engine.IsPreviewing, Is.False);
        Assert.That(rig.Messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.PreviewFailed));
    }

    [Test]
    public void AnExpiredAddressAsksForANewOneAndKeepsPreviewing()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Engine.StartPreview(Stream);
        rig.Player.PositionMs = 4_000;

        rig.Engine.OnPlayerError(PlaybackIssue.StreamExpired);
        rig.Engine.ReplacePreviewStream(Stream with { StreamUrl = "https://stream.example/b" });

        Assert.That(rig.Messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.PreviewStreamExpired));
        Assert.That(rig.Engine.IsPreviewing, Is.True);
        Assert.That(rig.Player.Preview!.StreamUrl, Is.EqualTo("https://stream.example/b"));
        Assert.That(rig.Player.PreviewPosition, Is.EqualTo(4_000), "the position is kept");
    }

    [Test]
    public void TheMarkerIsWrittenWhenThePreviewStartsAndDeletedWhenItEnds()
    {
        var rig = new Rig();
        rig.StartAlbum();
        rig.Player.PositionMs = 3_000;

        rig.Engine.StartPreview(Stream);
        Assert.That(rig.Marker.Value, Is.EqualTo((3_000L, true)));

        rig.Engine.EndPreview();
        Assert.That(rig.Marker.Value, Is.Null);
    }

    [Test]
    public void APlayerThatCannotPlayStreamsFailsTheStartWithoutTouchingTheQueue()
    {
        var player = new PlainPlayer();
        var engine = new PlaybackCoordinator(player, new Catalogue(), null, new Snapshots(), new FakeTimeProvider(), NullLogger<PlaybackCoordinator>.Instance);
        var messages = new List<PlaybackMessage>();
        engine.Message += (_, message) => messages.Add(message);
        engine.PlayContext(new(new("album"), [1, 2], 0));

        engine.StartPreview(Stream);

        Assert.That(engine.IsPreviewing, Is.False);
        Assert.That(messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.PreviewFailed));
    }

    [Test]
    public async Task APreviewPlayedToTheEnd_LeavesNoRowInTheListeningJournal()
    {
        await using var library = await TempLibrary.CreateAsync();
        var ids = new List<long>();
        for (var n = 1; n <= 2; n++)
        {
            var path = library.Lib("A", $"0{n}.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            ids.Add((await library.IndexAsync(path, new TagSnapshot { Title = "T" + n, Artists = ["Кино"], Album = "Альбом", TrackNumber = n, DurationMs = 60_000 })).TrackId!.Value);
        }

        var events = new PlayEventRepository(library.Writer);
        var journal = new ListeningJournal(events, library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        var player = new PreviewPlayer();
        var marker = new PreviewMarkerStore(library.Writer, library.Time);
        var engine = new PlaybackCoordinator(player, new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem()), null,
            new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance), library.Time,
            NullLogger<PlaybackCoordinator>.Instance, journal: journal, previewMarker: marker);
        engine.PlayContext(new(new("album"), ids, 0));
        for (var s = 1; s <= 10; s++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            player.PositionMs = s * 1_000L;
            engine.Tick();
        }

        await journal.FlushAsync();
        var before = (await events.GetAllAsync()).Count;
        engine.StartPreview(Stream);
        for (var s = 1; s <= 30; s++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            player.PositionMs = s * 1_000L;
            engine.Tick();
        }

        var duringPreview = 0L;
        for (var attempt = 0; attempt < 100 && duringPreview == 0; attempt++)
        {
            duringPreview = library.Count("SELECT count(*) FROM preview_snapshot");
            if (duringPreview == 0)
                await Task.Delay(20);
        }

        engine.OnEnded();
        for (var attempt = 0; attempt < 100 && library.Count("SELECT count(*) FROM preview_snapshot") != 0; attempt++)
            await Task.Delay(20);
        await journal.FlushAsync();
        var after = await events.GetAllAsync();

        Assert.That(duringPreview, Is.EqualTo(1), "the marker row exists while the preview plays");
        Assert.That(library.Count("SELECT count(*) FROM preview_snapshot"), Is.Zero, "and is gone after it");
        Assert.That(after.Count, Is.LessThanOrEqualTo(before + 1), "only the owner's own track may have an event");
        Assert.That(after.All(e => ids.Contains(e.TrackId)), Is.True, "no event is about the preview");
        Assert.That(after.Sum(e => e.PlayedMs), Is.LessThanOrEqualTo(11_000), "the 30 seconds of the preview are not counted");
    }

    [Test]
    public async Task TheMarkerRowSurvivesARestartAndIsReadBack()
    {
        await using var library = await TempLibrary.CreateAsync();
        var marker = new PreviewMarkerStore(library.Writer, library.Time);

        await marker.SetAsync(72_000, true);
        await marker.SetAsync(73_000, false);

        Assert.That(await marker.ReadAsync(), Is.EqualTo((73_000L, false)));
        await marker.ClearAsync();
        Assert.That(await marker.ReadAsync(), Is.Null);
    }

    [Test]
    public async Task ARestartDuringAPreviewRestoresTheQueueFromBeforeItPaused()
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var rig = new Rig();
        rig.StartAlbum(1);
        rig.Player.PositionMs = 33_000;
        rig.Engine.StartPreview(Stream);
        var saved = rig.Store.Last;
        await store.SaveAsync(saved, writeQueue: true);

        // The process dies here: the saved state is that of the queue before the preview.
        var restored = await store.ReadAsync();
        var second = new Rig();
        second.Engine.Restore(restored);

        Assert.That(second.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2));
        Assert.That(second.Engine.State.Preview, Is.Null);
        Assert.That(second.Player.WantsPlayback, Is.False, "restored paused");
        Assert.That(restored.PositionMs, Is.EqualTo(33_000));
    }

    private sealed class PreviewPlayer : PlainPlayer, IPreviewPlayer
    {
        public PreviewItem? Preview { get; private set; }

        public long PreviewPosition { get; private set; }

        public void PlayPreview(PreviewItem item, long positionMs, bool play)
        {
            Preview = item;
            PreviewPosition = positionMs;
            Items = [];
            CurrentIndex = -1;
            PositionMs = positionMs;
            IsPlaying = WantsPlayback = play;
        }
    }

    private class PlainPlayer : IPlaybackPlayer
    {
        public List<WindowItem> Items { get; protected set; } = [];

        public int CurrentIndex { get; protected set; } = -1;

        public long PositionMs { get; set; }

        public long? DurationMs => 240_000;

        public bool IsPlaying { get; protected set; }

        public bool WantsPlayback { get; protected set; }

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

        public void Play() => IsPlaying = WantsPlayback = true;

        public bool RepeatOne { get; private set; }

        public void SetRepeatOne(bool enabled) => RepeatOne = enabled;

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

    private sealed class Catalogue : IPlaybackCatalogue
    {
        public bool CanReadFiles { get; set; } = true;

        public IReadOnlySet<long> ExcludedTracks() => new HashSet<long>();
        public IReadOnlySet<long> DislikedTracks() => new HashSet<long>();

        public IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds) =>
            trackIds.Distinct().ToDictionary(id => id, id => new PlaybackTrack(id, $"Track {id}", id.ToString(), ReleaseId: 1));

        public bool FileExists(string path) => true;

        public Task RescanAsync() => Task.CompletedTask;
    }

    private sealed class Snapshots : IPlaybackSnapshotStore
    {
        public PlaybackSnapshot Last { get; private set; } = PlaybackSnapshot.Empty;

        public PlaybackQueue SavedQueue { get; private set; } = PlaybackQueue.Empty;

        public int Writes { get; private set; }

        public Task<PlaybackSnapshot> ReadAsync() => Task.FromResult(Last);

        public Task SaveAsync(PlaybackSnapshot snapshot, bool writeQueue)
        {
            Writes++;
            Last = snapshot;
            if (writeQueue)
                SavedQueue = snapshot.Queue;
            return Task.CompletedTask;
        }
    }

    private sealed class Marker : IPreviewMarker
    {
        public (long PositionMs, bool WasPlaying)? Value { get; private set; }

        public bool Cleared { get; private set; }

        public Task SetAsync(long positionMs, bool wasPlaying)
        {
            Value = (positionMs, wasPlaying);
            Cleared = false;
            return Task.CompletedTask;
        }

        public Task ClearAsync()
        {
            Value = null;
            Cleared = true;
            return Task.CompletedTask;
        }

        public Task<(long PositionMs, bool WasPlaying)?> ReadAsync() => Task.FromResult(Value);
    }
}
