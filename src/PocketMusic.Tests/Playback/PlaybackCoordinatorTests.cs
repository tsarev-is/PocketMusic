using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using PocketMusic.Core.Library;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;

namespace PocketMusic.Tests.Playback;

[Category("Smoke")]
public sealed class PlaybackCoordinatorTests
{
    // The planner adds it to every stored gain: they lead to -18 LUFS, the music is leveled to -14.
    private const double Shift = LoudnessPlanner.TargetShiftDb;

    [Test]
    public void LongSourceUsesBoundedWindowAndTransitionKeepsBufferedItems()
    {
        var setup = new Setup(20_000);
        setup.Start(10_000);
        var player = setup.Player;
        Assert.That(player.Items, Has.Count.EqualTo(71));
        Assert.That(player.CurrentIndex, Is.EqualTo(20));
        Assert.That(setup.Catalogue.TrackReads, Is.LessThan(80));
        Assert.That(player.Items.Select(item => item.Entry.TrackId), Is.EqualTo(Enumerable.Range(9_981, 71).Select(i => (long)i)));
        var bufferedNext = player.Items[22];

        player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(player.Resets, Is.EqualTo(1));
        Assert.That(player.Items, Has.Count.EqualTo(71));
        Assert.That(player.Items[player.CurrentIndex + 1], Is.SameAs(bufferedNext));
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(10_002));
    }

    [Test]
    public void InsertAtNativeBoundaryUsesNewCurrentBeforeDeferredTransition()
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Player.MoveNative();
        setup.Player.PositionMs = 321;

        setup.Engine.Insert([4], next: true);
        setup.Engine.OnMediaTransition();

        Assert.That(setup.Player.Resets, Is.EqualTo(1));
        Assert.That(setup.Player.PositionMs, Is.EqualTo(321));
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2));
        Assert.That(setup.Engine.State.Queue.Upcoming.Select(entry => entry.TrackId), Is.EqualTo(new long[] { 4, 3, 4 }));
        Assert.That(setup.Store.Last.Queue.Current!.TrackId, Is.EqualTo(2));
    }

    [Test]
    public void SingleEntryRepeatAllUsesNativeRepeatAndCheckpointsEachLoop()
    {
        var setup = new Setup(1);
        setup.Start();
        setup.Engine.SetRepeat(RepeatMode.All);

        Assert.That(setup.Player.RepeatOne, Is.True);
        Assert.That(setup.Player.Items, Has.Count.EqualTo(1));
        var entry = setup.Engine.State.Queue.Current!.EntryId;

        setup.Player.PositionMs = 115_000;
        setup.Clock.Advance(PlaybackTuning.PositionCheckpoint);
        setup.Engine.Tick();
        Assert.That(setup.Store.Last.PositionMs, Is.EqualTo(115_000));

        setup.Player.PositionMs = 0;
        setup.Engine.OnMediaTransition(entry);

        Assert.That(setup.Player.Resets, Is.EqualTo(1));
        Assert.That(setup.Store.Last.PositionMs, Is.Zero);
        Assert.That(setup.Engine.State.Queue.Repeat, Is.EqualTo(RepeatMode.All));
        setup.Engine.Insert([2], next: true);
        Assert.That(setup.Player.RepeatOne, Is.False);
    }

    [Test]
    public void RepeatAllPreloadsStartAndPreservesOrderAcrossEnd()
    {
        var setup = new Setup(3);
        setup.Start(1);
        setup.Engine.Insert([3], next: true);
        setup.Engine.SetRepeat(RepeatMode.All);
        var player = setup.Player;

        player.MoveNative();
        setup.Engine.OnMediaTransition();
        player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(player.Items[player.CurrentIndex + 1].Entry.TrackId, Is.EqualTo(1));
        var wrap = player.Items[player.CurrentIndex + 1];
        player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(1));
        Assert.That(player.Items[player.CurrentIndex], Is.SameAs(wrap));
        Assert.That(player.Resets, Is.EqualTo(1));
        Assert.That(player.Items.Skip(player.CurrentIndex).Take(4).Select(item => item.Entry.TrackId), Is.EqualTo(new long[] { 1, 2, 3, 3 }));
    }

    [Test]
    public void RepeatOneUsesNativeRepeatButManualNextAndPreviousStillNavigate()
    {
        var setup = new Setup(4);
        setup.Start(1);
        setup.Engine.SetRepeat(RepeatMode.One);
        Assert.That(setup.Player.RepeatOne, Is.True);
        Assert.That(setup.Player.Items[setup.Player.CurrentIndex + 1].Entry.TrackId, Is.EqualTo(3));

        setup.Engine.Next();
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(3));
        Assert.That(setup.Player.RepeatOne, Is.True);
        setup.Player.PositionMs = 8_000;
        setup.Engine.Previous();
        Assert.That(setup.Player.PositionMs, Is.Zero);
        Assert.That(setup.Engine.State.Queue.Current.TrackId, Is.EqualTo(3));
        setup.Player.PositionMs = 2_000;
        setup.Engine.Previous();
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2));
        setup.Engine.JumpTo(setup.Engine.State.Queue.Entries[0].EntryId);
        setup.Player.PositionMs = 2_000;
        setup.Engine.Previous();
        Assert.That(setup.Player.PositionMs, Is.Zero);
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(1));
    }

    [Test]
    public void LastTrackAtRepeatOffStaysSelectedAndPlayRestartsIt()
    {
        var setup = new Setup(3);
        setup.Start(2);
        setup.Player.PositionMs = 120_000;
        setup.Engine.OnEnded();
        Assert.That(setup.Engine.State.IsPlaying, Is.False);
        Assert.That(setup.Engine.State.Queue.Entries, Has.Length.EqualTo(3));
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(3));
        setup.Engine.Play();
        Assert.That(setup.Player.PositionMs, Is.Zero);
        Assert.That(setup.Engine.State.IsPlaying, Is.True);
    }

    [Test]
    public void ContextAndLibraryChangesFilterHiddenAndTrashedOnlyFromUpcoming()
    {
        var setup = new Setup(5);
        setup.Catalogue.Excluded.Add(2);
        setup.Catalogue.Missing.Add(4);
        setup.Start();
        Assert.That(setup.Engine.State.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new long[] { 1, 3, 4, 5 }));
        Assert.That(setup.Engine.State.Unavailable, Has.Count.EqualTo(1));
        setup.Catalogue.Excluded.UnionWith([1, 3]);
        setup.Engine.OnLibraryChange(new([1, 3], LibraryChangeKind.Trashed));
        Assert.That(setup.Engine.State.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new long[] { 1, 4, 5 }));
        Assert.That(setup.Player.IsPlaying, Is.True);
    }

    private static void Hide(Setup setup, params long[] tracks)
    {
        setup.Catalogue.Excluded.UnionWith(tracks);
        setup.Engine.OnLibraryChange(new(tracks, LibraryChangeKind.Hidden));
    }

    private static long[] QueueOf(Setup setup) => setup.Engine.State.Queue.Entries.Select(entry => entry.TrackId).ToArray();

    [TestCase(true)]
    [TestCase(false)]
    public void HidingTheTrackThatPlaysStartsTheNextOneAndAPausedQueueStaysPaused(bool playing)
    {
        var setup = new Setup(5);
        setup.Start(2);
        setup.Player.PositionMs = 50_000;
        if (!playing)
            setup.Engine.Pause();

        Hide(setup, 3);

        Assert.That(QueueOf(setup), Is.EqualTo(new long[] { 1, 2, 4, 5 }));
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(4));
        Assert.That((setup.Engine.State.IsPlaying, setup.Engine.PositionMs), Is.EqualTo((playing, 0L)));
        Assert.That(setup.Player.Items[setup.Player.CurrentIndex].Track.TrackId, Is.EqualTo(4));
        Assert.That(setup.Store.Last.Queue.Entries.Select(entry => entry.TrackId), Is.EqualTo(new long[] { 1, 2, 4, 5 }));

        // Back goes past the hidden track, and its return to the library does not bring it back into the queue.
        setup.Engine.Previous();
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2));
        setup.Catalogue.Excluded.Clear();
        setup.Engine.OnLibraryChange(new([3], LibraryChangeKind.Unhidden));
        Assert.That(QueueOf(setup), Is.EqualTo(new long[] { 1, 2, 4, 5 }));
    }

    [Test]
    public void AHiddenTrackLeavesTheHistoryAndTheRepeat()
    {
        var setup = new Setup(3);
        setup.Start(2);
        setup.Engine.SetRepeat(RepeatMode.All);
        Hide(setup, 1);
        Assert.That(QueueOf(setup), Is.EqualTo(new long[] { 2, 3 }));
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(3));
        Assert.That(setup.Player.Resets, Is.EqualTo(1), "the track that plays is not interrupted");

        Hide(setup, 3);
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2), "a queue that repeats goes on from its beginning");
        Assert.That(setup.Engine.State.IsPlaying, Is.True);
    }

    [Test]
    public void HidingTheLastTrackOfTheQueueStopsAndHidingAllEmptiesIt()
    {
        var setup = new Setup(2);
        setup.Start(1);
        Hide(setup, 2);
        Assert.That((setup.Engine.State.Queue.Current!.TrackId, setup.Engine.State.IsPlaying), Is.EqualTo((1L, false)));
        setup.Engine.Play();
        Assert.That(setup.Engine.State.IsPlaying, Is.True);

        Hide(setup, 1);
        Assert.That(QueueOf(setup), Is.Empty);
        Assert.That(setup.Engine.State.Queue.Current, Is.Null);
        Assert.That((setup.Player.IsPlaying, setup.Player.Items.Count), Is.EqualTo((false, 0)));
    }

    [Test]
    public void AHiddenTrackComesBackNeitherAfterARestartNorByAnUndoOfTheQueue()
    {
        var setup = new Setup(4);
        setup.Start(1);
        setup.Player.PositionMs = 40_000;
        setup.Engine.PlayContext(new(new("album"), [4L], 0), replace: true);
        var replaced = setup.Messages[^1].UndoToken!.Value;
        Hide(setup, 2);
        setup.Engine.Undo(replaced);
        Assert.That(QueueOf(setup), Is.EqualTo(new long[] { 1, 3, 4 }));
        Assert.That((setup.Engine.State.Queue.Current!.TrackId, setup.Engine.PositionMs), Is.EqualTo((3L, 0L)));

        // Hidden while the app was closed, or while something else than the queue played.
        var saved = setup.Store.Last with { PositionMs = 30_000 };
        var next = new Setup(4);
        next.Catalogue.Excluded.UnionWith([2, 3]);
        next.Engine.Restore(saved);
        Assert.That(QueueOf(next), Is.EqualTo(new long[] { 1, 4 }));
        Assert.That((next.Engine.State.Queue.Current!.TrackId, next.Engine.PositionMs, next.Player.IsPlaying), Is.EqualTo((4L, 0L, false)));
    }

    [Test]
    public async Task PlaylistContainsCurrentThenManualThenSourceAndIsHiddenForEmptyQueue()
    {
        var setup = new Setup(12);
        await setup.Engine.SaveQueueAsPlaylist("Empty");
        Assert.That(setup.Playlists.Saved, Is.Null);
        Assert.That(setup.Engine.State.Queue.CanSave, Is.False);
        setup.Start(4);
        setup.Engine.Insert([2, 6], next: false);
        await setup.Engine.SaveQueueAsPlaylist(" Evening ");
        Assert.That(setup.Playlists.Saved, Is.EqualTo(("Evening", new long[] { 5, 2, 6, 6, 7, 8, 9, 10, 11, 12 })));
    }

    [Test]
    public void UndoRemainsAvailableAfterMissingFileNoticeAndRestoresReplacementPosition()
    {
        var setup = new Setup(6);
        setup.Start();
        setup.Player.PositionMs = 20_000;
        setup.Engine.PlayContext(new(new("playlist"), [5, 6]), replace: true);
        var token = setup.Engine.State.UndoToken!.Value;
        setup.Catalogue.Missing.Add(5);
        setup.Engine.OnPlayerError(PlaybackIssue.FileMissing);
        Assert.That(setup.Messages[^1].Kind, Is.EqualTo(PlaybackMessageKind.FileMissing));
        Assert.That(setup.Engine.State.UndoToken, Is.EqualTo(token));
        setup.Engine.Undo(token);
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(1));
        Assert.That(setup.Player.PositionMs, Is.EqualTo(20_000));
        Assert.That(setup.Engine.State.IsPlaying, Is.True);
    }

    [Test]
    public void RemovalStaysUndoableAfterALaterInsert_ButNotAfterANewContext()
    {
        var setup = new Setup(6);
        setup.Start();
        var third = setup.Engine.State.Queue.Upcoming.Single(entry => entry.TrackId == 3);
        setup.Engine.Remove(third.EntryId);
        var removal = setup.Messages[^1].UndoToken!.Value;

        setup.Engine.Insert([9], next: false);
        Assert.That(setup.Engine.State.UndoToken, Is.Not.EqualTo(removal));
        setup.Engine.Undo(removal);

        Assert.That(setup.Engine.State.Queue.Upcoming.Select(entry => entry.TrackId), Is.EqualTo(new long[] { 9, 2, 3, 4, 5, 6 }));

        setup.Engine.Remove(setup.Engine.State.Queue.Upcoming.Single(entry => entry.TrackId == 4).EntryId);
        var stale = setup.Messages[^1].UndoToken!.Value;
        setup.Engine.PlayContext(new(new("playlist"), [5, 6]));
        var fresh = setup.Engine.State.Queue.Entries.Select(entry => entry.TrackId).ToList();
        setup.Engine.Undo(stale);

        // A token of the queue before the new context is inert.
        Assert.That(setup.Engine.State.Queue.Entries.Select(entry => entry.TrackId), Is.EqualTo(fresh));
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(5));
    }

    [Test]
    public void TwoMissingFilesAreSkippedAndDiagnosedWhenTheGaplessWindowAdvances()
    {
        var setup = new Setup(4);
        setup.Catalogue.Missing.UnionWith([2, 3]);
        setup.Start();
        Assert.That(setup.Messages, Is.Empty);
        Assert.That(setup.Player.Items.Select(item => item.Entry.TrackId), Is.EqualTo(new long[] { 1, 4 }));
        setup.Player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(4));
        Assert.That(setup.Engine.State.Unavailable.Values, Is.All.EqualTo(PlaybackIssue.FileMissing));
        Assert.That(setup.Messages.Select(message => message.TrackId), Is.EqualTo(new long?[] { 2, 3 }));
    }

    [TestCase(PlaybackIssue.FileMissing, PlaybackMessageKind.FileMissing)]
    [TestCase(PlaybackIssue.DecodeFailed, PlaybackMessageKind.DecodeFailed)]
    public void PlayerErrorsSkipCurrentAndKeepOtherItems(PlaybackIssue issue, PlaybackMessageKind message)
    {
        var setup = new Setup(3);
        setup.Start();
        setup.Engine.OnPlayerError(issue);
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2));
        Assert.That(setup.Engine.State.Queue.Entries, Has.Length.EqualTo(3));
        Assert.That(setup.Messages.Single().Kind, Is.EqualTo(message));
    }

    [Test]
    public async Task DamagedDownloadHoldsTheRestoredQueueUntilTheReplacementCommits()
    {
        var earlier = new Setup(3);
        earlier.Start(1);
        var saved = new PlaybackSnapshot(earlier.Engine.State.Queue, 50_000, false);
        var setup = new Setup(3);
        setup.Catalogue.DownloadedWebm.Add(2);
        setup.Engine.Restore(saved);
        setup.Player.PositionMs = 0; // A decoder may reset its position while preparing the saved item.

        setup.Engine.OnPlayerError(PlaybackIssue.DecodeFailed, play: false);
        await setup.Engine.OnMeasurementsChangedAsync([2]);
        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated));
        setup.Engine.RecheckFiles();
        setup.Engine.Play();

        Assert.That(setup.Engine.PrepareResumption().Items, Is.Empty);
        Assert.That(setup.Engine.State.Queue, Is.EqualTo(saved.Queue));
        Assert.That(setup.Engine.State.PositionMs, Is.EqualTo(saved.PositionMs));
        Assert.That(setup.Engine.State.QueueFilesMissing, Is.False);
        Assert.That(setup.Engine.State.Unavailable.Values, Is.EquivalentTo(new[] { PlaybackIssue.DecodeFailed }));
        Assert.That(setup.Store.Last.PositionMs, Is.EqualTo(saved.PositionMs));
        Assert.That(setup.Messages.Select(message => message.Kind), Is.EqualTo(
            new[] { PlaybackMessageKind.DecodeFailed, PlaybackMessageKind.DecodeFailed }));

        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { ReplacedPath = "2" });
        Assert.That(setup.Engine.State.Queue, Is.EqualTo(saved.Queue));
        Assert.That(setup.Engine.State.Unavailable, Is.Empty);
        Assert.That(setup.Player.PositionMs, Is.EqualTo(saved.PositionMs));
        Assert.That(setup.Engine.State.IsPlaying, Is.False);

        setup.Engine.Play();
        Assert.That(setup.Engine.State.IsPlaying, Is.True);
    }

    [Test]
    public async Task RepeatAllStopsAfterOneFailedPassAndRescanReopensCurrent()
    {
        var setup = new Setup(4);
        setup.Catalogue.Missing.UnionWith([1, 2, 3, 4]);
        setup.Engine.SetRepeat(RepeatMode.All);
        setup.Start();
        Assert.That(setup.Engine.State.QueueFilesMissing, Is.True);
        Assert.That(setup.Messages.Count(message => message.Kind == PlaybackMessageKind.FileMissing), Is.EqualTo(4));
        Assert.That(setup.Messages.Count(message => message.Kind == PlaybackMessageKind.QueueFilesMissing), Is.EqualTo(1));
        Assert.That(setup.Engine.State.IsPlaying, Is.False);
        await setup.Engine.ScanLibraryAsync();
        setup.Catalogue.Missing.Clear();
        setup.Engine.RecheckFiles();
        Assert.That(setup.Catalogue.Scans, Is.EqualTo(1));
        Assert.That(setup.Engine.State.IsPlaying, Is.False);
        setup.Engine.Play();
        Assert.That(setup.Engine.State.IsPlaying, Is.True);
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(1));
    }

    [Test]
    public void RevokingAccessKeepsCurrentAndQueueAndGrantAllowsRetryFromPosition()
    {
        var setup = new Setup(3);
        setup.Start();
        setup.Player.PositionMs = 32_000;
        var queue = setup.Engine.State.Queue;
        setup.Catalogue.CanReadFiles = false;
        setup.Engine.Tick();
        Assert.That(setup.Player.IsPlaying, Is.True);
        setup.Engine.OnPlayerError(PlaybackIssue.FileMissing);
        Assert.That(setup.Engine.State.IsPlaying, Is.False);
        Assert.That(setup.Engine.State.Queue, Is.SameAs(queue));
        Assert.That(setup.Engine.State.Unavailable, Is.Empty);
        Assert.That(setup.Messages, Is.Empty);
        setup.Catalogue.CanReadFiles = true;
        setup.Engine.RecheckFiles();
        setup.Engine.Play();
        Assert.That(setup.Player.PositionMs, Is.EqualTo(32_000));
    }

    [Test]
    public void CheckpointsTrackChangesPauseAndQueueEditsWithoutProjectingPosition()
    {
        var setup = new Setup(3);
        setup.Start();
        setup.Player.PositionMs = 223_000;
        setup.Clock.Advance(TimeSpan.FromSeconds(5));
        setup.Engine.Tick();
        setup.Player.PositionMs = 227_000;
        setup.Clock.Advance(TimeSpan.FromSeconds(4));
        setup.Engine.Tick();
        Assert.That(setup.Store.Last.PositionMs, Is.InRange(217_000L, setup.Player.PositionMs));
        setup.Engine.Pause();
        Assert.That(setup.Store.Last.PositionMs, Is.EqualTo(227_000));
        setup.Engine.Insert([3], next: true);
        Assert.That(setup.Store.Last.Queue.Upcoming.First().TrackId, Is.EqualTo(3));
        Assert.That(setup.Store.WroteQueue, Is.True);
        setup.Engine.Next();
        Assert.That(setup.Store.Last.Queue.Current!.TrackId, Is.EqualTo(3));
        Assert.That(setup.Store.Last.PositionMs, Is.Zero);
    }

    [TestCase(true, 3)]
    [TestCase(false, 1)]
    public async Task PausedSkipWaitsForTheSavedSelectionBeforeReleasingTheController(bool next, long expectedTrack)
    {
        var original = new Setup(3);
        original.Start(1);
        original.Engine.Pause();
        var restarted = new Setup(3);
        restarted.Engine.Restore(original.Store.Last);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        restarted.Store.DelayCheckpoint = saved.Task;
        if (next)
            restarted.Engine.Next();
        else
            restarted.Engine.Previous();

        var pending = restarted.Engine.WaitForPendingWritesAsync();
        Assert.That(pending.IsCompleted, Is.False);
        saved.SetResult();
        await pending;
        Assert.That(restarted.Store.Last.Queue.Current?.TrackId, Is.EqualTo(expectedTrack));
        if (next)
            Assert.That(restarted.Store.WroteQueue, Is.False, "a forward skip saves the index without rewriting the queue");
        Assert.That(restarted.Player.WantsPlayback, Is.False);
    }

    [Test]
    public void RestoreAfterProcessDeathStartsPausedAndHeadsetPlayUsesSavedPosition()
    {
        var setup = new Setup(4);
        setup.Start(2);
        setup.Engine.SetShuffle(true);
        setup.Engine.SetRepeat(RepeatMode.All);
        setup.Engine.SetTimer(SleepChoice.Minutes30);
        setup.Player.PositionMs = 130_000;
        setup.Engine.Pause();
        var restarted = new Setup(4);
        restarted.Engine.Restore(setup.Store.Last);
        Assert.That(restarted.Engine.State.IsPlaying, Is.False);
        Assert.That(restarted.Engine.State.Queue, Is.EqualTo(setup.Store.Last.Queue));
        Assert.That(restarted.Engine.State.PositionMs, Is.EqualTo(130_000));
        Assert.That(restarted.Engine.State.Sleep, Is.EqualTo(SleepState.Off));
        restarted.Engine.Play();
        Assert.That(restarted.Player.IsPlaying, Is.True);
        Assert.That(restarted.Player.PositionMs, Is.EqualTo(130_000));

        var fresh = new Setup(4);
        fresh.Engine.Restore(PlaybackSnapshot.Empty);
        fresh.Engine.Play();
        Assert.That(fresh.Player.IsPlaying, Is.False);
        Assert.That(fresh.Messages, Is.Empty);
    }

    [Test]
    public void RestoringAQueueWhoseFilesAreAllGone_KeepsItAndOffersTheRescan()
    {
        var setup = new Setup(3);
        setup.Start(1);
        setup.Engine.Pause();
        var restarted = new Setup(3);
        restarted.Catalogue.Missing.UnionWith([1, 2, 3]);

        restarted.Engine.Restore(setup.Store.Last);

        Assert.That(restarted.Engine.State.QueueFilesMissing, Is.True);
        Assert.That(restarted.Engine.State.Queue.Entries, Is.EqualTo(setup.Store.Last.Queue.Entries), "the entries stay");
        Assert.That(restarted.Messages.Select(m => m.Kind), Is.EqualTo(new[] { PlaybackMessageKind.QueueFilesMissing }));

        // Without access nothing is missing: the files cannot be looked at.
        var locked = new Setup(3);
        locked.Catalogue.Missing.UnionWith([1, 2, 3]);
        locked.Catalogue.CanReadFiles = false;
        locked.Engine.Restore(setup.Store.Last);
        Assert.That(locked.Engine.State.QueueFilesMissing, Is.False);
        Assert.That(locked.Messages, Is.Empty);

        // One file left is enough.
        var partly = new Setup(3);
        partly.Catalogue.Missing.UnionWith([1, 2]);
        partly.Engine.Restore(setup.Store.Last);
        Assert.That(partly.Engine.State.QueueFilesMissing, Is.False);
    }

    [Test]
    public void AudioFocusTimeoutAndHeadphonePauseDoNotAllowUnexpectedResume()
    {
        var setup = new Setup(3);
        setup.Start();
        setup.Player.IsPlaying = false;
        setup.Engine.ObservePlayer(transientFocusLoss: true);
        setup.Clock.Advance(TimeSpan.FromMinutes(2));
        setup.Engine.Tick();
        Assert.That(setup.Player.WantsPlayback, Is.True);

        setup.Clock.Advance(TimeSpan.FromMinutes(5));
        setup.Engine.Tick();
        Assert.That(setup.Player.WantsPlayback, Is.False);
        setup.Engine.ObservePlayer(transientFocusLoss: false);

        setup.Engine.Play();
        setup.Player.PositionMs = 100_000;
        setup.Player.Pause();
        setup.Engine.ObservePlayer(transientFocusLoss: false);
        setup.Clock.Advance(TimeSpan.FromMinutes(15));
        setup.Engine.Play();
        Assert.That(setup.Player.IsPlaying, Is.True);
        Assert.That(setup.Player.PositionMs, Is.EqualTo(100_000));
    }

    [Test]
    public void EndOfTrackTimerPausesAndNextPlayStartsSuccessorAtFullVolume()
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Engine.SetTimer(SleepChoice.EndOfTrack);
        Assert.That(setup.Player.PauseAtEnd, Is.True);
        setup.Engine.Next();
        setup.Player.PositionMs = 115_000;
        setup.Engine.Tick();
        Assert.That(setup.Player.Volume, Is.InRange(.03f, .04f));
        setup.Engine.OnPauseAtEnd();
        Assert.That(setup.Player.IsPlaying, Is.False);
        Assert.That(setup.Player.PauseAtEnd, Is.False);
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(2));
        setup.Engine.Play();
        Assert.That(setup.Player.Volume, Is.EqualTo(1));
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(3));
    }

    [Test]
    public void AnEndedTimer_DoesNotSkipTheFirstTrackOfAQueueFromAnotherDevice()
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Engine.SetTimer(SleepChoice.EndOfTrack);
        setup.Engine.OnPauseAtEnd();

        Assert.That(setup.Engine.GoOn(new(new() { Entries = [new(1, 3, QueuePart.Source), new(2, 4, QueuePart.Source)], CurrentIndex = 0, LastEntryId = 2 }, 5_000), play: true), Is.True);

        Assert.That((setup.Engine.State.Queue.Current!.TrackId, setup.Player.IsPlaying, setup.Player.PositionMs), Is.EqualTo((3L, true, 5_000L)));
    }

    [Test]
    public void AQueueThatCannotBePlayedHere_IsRefused_AndLeavesEverythingAsItWas()
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Engine.Pause();
        setup.Catalogue.Missing.Add(3);
        var coming = new PlaybackSnapshot(new() { Entries = [new(1, 3, QueuePart.Source)], CurrentIndex = 0, LastEntryId = 1 }, 5_000);

        Assert.That(setup.Engine.GoOn(coming, play: true), Is.False);
        Assert.That(setup.Engine.State.Queue.Entries, Has.Length.EqualTo(4));
        Assert.That(setup.Engine.GoOn(coming, play: false), Is.True, "a paused one may wait for its file");
    }

    [Test]
    public void WallTimeTimerFadesAndClearsAfterHeadphonesAreUnplugged()
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Engine.SetTimer(SleepChoice.Minutes15);
        setup.Clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(4));
        setup.Engine.Tick();
        Assert.That(setup.Player.Volume, Is.LessThan(1));
        setup.Player.Pause();
        setup.Engine.ObservePlayer(transientFocusLoss: false);
        setup.Clock.Advance(TimeSpan.FromSeconds(4));
        setup.Engine.Tick();
        Assert.That(setup.Player.IsPlaying, Is.False);
        Assert.That(setup.Engine.State.Sleep, Is.EqualTo(SleepState.Off));
        Assert.That(setup.Player.Volume, Is.EqualTo(1));
    }

    [Test]
    public void LoudnessUsesNeighborReleaseAndModeChangeUpdatesPlayingEntryWithoutReset()
    {
        var setup = new Setup(4);
        setup.Start();
        var id = setup.Engine.State.Queue.Current!.EntryId;
        Assert.That(setup.Engine.State.Loudness, Is.EqualTo(new LoudnessInfo(LoudnessBasis.Album, -7.2 + Shift, .8)));
        Assert.That(setup.Player.Gains[id].GainDb, Is.EqualTo(-7.2 + Shift));
        setup.Engine.SetLoudness(LoudnessMode.Off, 4);
        Assert.That(setup.Player.Gains[id].GainDb, Is.Zero);
        Assert.That(setup.Player.Resets, Is.EqualTo(1));
    }

    [Test]
    public async Task CompletingAnalysisKeepsThePlayingGainUntilTheTrackStartsAgain()
    {
        var setup = new Setup(1);
        setup.Catalogue.Gain = new(null, null, null, null);
        setup.Start();
        var entry = setup.Engine.State.Queue.Current!.EntryId;
        var before = setup.Player.Gains[entry];
        setup.Catalogue.Gain = new(-10, .8, null, null);
        await setup.Engine.OnMeasurementsChangedAsync([1]);
        Assert.That(setup.Player.Gains[entry], Is.EqualTo(before));
        setup.Start();
        Assert.That(setup.Engine.State.Loudness, Is.EqualTo(new LoudnessInfo(LoudnessBasis.Track, -10 + Shift, .8)));
    }

    [AvaloniaTest]
    public async Task AnalysisRefreshReadsOffThePlayerThreadAndUpdatesUpcomingGainWithoutReopeningMedia()
    {
        var setup = new Setup(3);
        setup.Start();
        var playing = setup.Player.Items[0];
        var upcoming = setup.Player.Items[1];
        var oldGain = setup.Player.Gains[playing.Entry.EntryId];
        var probes = setup.Catalogue.FileReads;
        bool? queryOnUi = null;
        setup.Catalogue.OnGetTracks = () => queryOnUi = Dispatcher.UIThread.CheckAccess();
        setup.Catalogue.Gain = new(-9, .7, -10, .6);

        await setup.Engine.OnMeasurementsChangedAsync([1, 2]);

        Assert.That(queryOnUi, Is.False);
        Assert.That(setup.Catalogue.FileReads, Is.EqualTo(probes));
        Assert.That(setup.Player.Items[1], Is.SameAs(upcoming));
        Assert.That(setup.Player.Gains[playing.Entry.EntryId], Is.EqualTo(oldGain));
        Assert.That(setup.Player.Gains[upcoming.Entry.EntryId].GainDb, Is.EqualTo(-10 + Shift));

        setup.Start(2);
        setup.Catalogue.Gain = new(-6, .6, -8, .5);
        await setup.Engine.OnMeasurementsChangedAsync([1]);
        Assert.That(setup.Engine.State.Queue.Current!.TrackId, Is.EqualTo(3));
    }

    [Test]
    public void InsertingAnotherAlbumFreezesCurrentGainUntilSettingsChange()
    {
        var setup = new Setup(3);
        setup.Catalogue.Releases[4] = 2;
        setup.Start();
        var current = setup.Engine.State.Queue.Current!.EntryId;

        setup.Engine.Insert([4], next: true);

        Assert.That(setup.Engine.State.Loudness.Basis, Is.EqualTo(LoudnessBasis.Album));
        Assert.That(setup.Player.Gains[current].GainDb, Is.EqualTo(-7.2 + Shift));
        setup.Engine.SetLoudness(LoudnessMode.Auto, preampDb: 1);
        Assert.That(setup.Player.Gains[current], Is.EqualTo(new LoudnessInfo(LoudnessBasis.Track, -3 + Shift + 1, .5)));
        Assert.That(setup.Player.Resets, Is.EqualTo(1));
    }

    [Test]
    public void RemovingAnAlbumNeighborKeepsTheBufferedSuccessorsGainThroughItsTransition()
    {
        var setup = new Setup(3);
        setup.Catalogue.Releases[1] = 2;
        setup.Start();
        var buffered = setup.Player.Items[1];

        setup.Engine.Remove(setup.Player.Items[2].Entry.EntryId);

        Assert.That(setup.Player.Items[1], Is.SameAs(buffered));
        Assert.That(setup.Player.Gains[buffered.Entry.EntryId].Basis, Is.EqualTo(LoudnessBasis.Album));
        setup.Player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(setup.Engine.State.Loudness.GainDb, Is.EqualTo(-7.2 + Shift));
    }

    [Test]
    public void AWindowAsksTheStorageAboutAFewEntriesHoweverManyHaveNoFile()
    {
        var setup = new Setup(2000);
        setup.Catalogue.Missing.UnionWith(Enumerable.Range(1, 999).Concat(Enumerable.Range(1001, 599)).Select(i => (long)i));

        setup.Start(999);
        Assert.That(setup.Catalogue.FileReads, Is.EqualTo(1 + 2 * PlaybackTuning.WindowGap));
        Assert.That(setup.Player.Items.Select(i => i.Entry.TrackId), Is.EqualTo(new long[] { 1000 }));

        var most = 0;
        for (var second = 0; second < 60; second++)
        {
            var before = setup.Catalogue.FileReads;
            setup.Clock.Advance(TimeSpan.FromSeconds(1));
            setup.Engine.Tick();
            most = Math.Max(most, setup.Catalogue.FileReads - before);
        }

        Assert.That(most, Is.LessThanOrEqualTo(PlaybackTuning.WindowAhead + 2 * PlaybackTuning.WindowGap));
        Assert.That(setup.Player.Items.Select(i => i.Entry.TrackId).Skip(setup.Player.CurrentIndex), Is.EqualTo(Enumerable.Range(1600, 50).Prepend(1000)));
        Assert.That(setup.Player.Resets, Is.EqualTo(1), "the track that plays is not touched");
        var found = setup.Catalogue.FileReads;
        setup.Clock.Advance(TimeSpan.FromSeconds(1));
        setup.Engine.Tick();
        Assert.That(setup.Catalogue.FileReads, Is.EqualTo(found), "the search is over");
    }

    [Test]
    public void AfterTheTimerOfTheTrackAnEntryWithoutAFileIsNotTheNextOne()
    {
        var setup = new Setup(2);
        setup.Catalogue.Missing.Add(2);
        setup.Start();
        setup.Engine.SetTimer(SleepChoice.EndOfTrack);
        setup.Player.PositionMs = 120_000;
        setup.Player.Pause();
        setup.Engine.OnPauseAtEnd();
        setup.Engine.Play();
        Assert.That((setup.Engine.State.Queue.Current!.TrackId, setup.Player.PositionMs, setup.Player.IsPlaying), Is.EqualTo((1L, 0L, true)));
        Assert.That(setup.Messages, Is.Empty);
    }

    [Test]
    public void QueueEditsReuseFileAndVisibilityReadsUntilTheLibraryChanges()
    {
        var setup = new Setup(4);
        setup.Start();
        Assert.That(setup.Catalogue.FileReads, Is.EqualTo(4));

        setup.Engine.Insert([3, 5], next: true);
        setup.Player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(setup.Catalogue.FileReads, Is.EqualTo(5));
        Assert.That(setup.Catalogue.ExclusionReads, Is.EqualTo(1));

        setup.Catalogue.Missing.Add(4);
        setup.Engine.OnLibraryChange(new([4], LibraryChangeKind.Updated));
        Assert.That(setup.Catalogue.FileReads, Is.EqualTo(6));
        Assert.That(setup.Engine.State.Unavailable, Has.Count.EqualTo(1));

        setup.Catalogue.Excluded.Add(2);
        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Hidden));
        setup.Engine.Insert([2], next: true);
        Assert.That(setup.Catalogue.ExclusionReads, Is.EqualTo(2));
        Assert.That(setup.Engine.State.Queue.Upcoming.Select(entry => entry.TrackId), Does.Not.Contain(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ReplacingTheCurrentFileReopensItAtTheSamePosition(bool playing)
    {
        var setup = new Setup(4);
        setup.Start(1);
        if (!playing) setup.Engine.Pause();
        setup.Player.PositionMs = 3210;
        var resets = setup.Player.Resets;
        var queue = setup.Engine.State.Queue;

        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { ReplacedPath = "2" });

        Assert.That(setup.Player.Resets, Is.EqualTo(resets + 1));
        Assert.That(setup.Player.PositionMs, Is.EqualTo(3210));
        Assert.That(setup.Player.WantsPlayback, Is.EqualTo(playing));
        Assert.That(setup.Engine.State.Queue, Is.SameAs(queue));
    }

    [Test]
    public void ReplacingTheBufferedSuccessorKeepsTheCurrentStream()
    {
        var setup = new Setup(4);
        setup.Start();
        var resets = setup.Player.Resets;
        var current = setup.Player.Items[0];
        var successor = setup.Player.Items[1];

        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { ReplacedPath = "2" });

        Assert.That(setup.Player.Resets, Is.EqualTo(resets));
        Assert.That(setup.Player.Items[0], Is.SameAs(current));
        Assert.That(setup.Player.Items[1], Is.Not.SameAs(successor));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void LogicalReplacementLeasesTheCurrentStreamUntilStop(bool playing)
    {
        var setup = new Setup(4);
        setup.Start();
        if (!playing) setup.Engine.Pause();
        setup.Player.PositionMs = 3210;
        var current = setup.Player.Items[0];
        var queue = setup.Engine.State.Queue;
        setup.Catalogue.Paths[1] = "101";
        setup.Engine.OnLibraryChange(new([1], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });

        Assert.That(setup.Player.Items[0], Is.SameAs(current));
        Assert.That(setup.Leases.TryRunUnleased("1", () => { }), Is.False);
        Assert.That(setup.Player.PositionMs, Is.EqualTo(3210));
        Assert.That(setup.Player.IsPlaying, Is.EqualTo(playing));
        Assert.That(setup.Engine.State.Queue, Is.SameAs(queue));

        setup.Engine.Stop();
        Assert.That(setup.Leases.TryRunUnleased("1", () => { }), Is.True);
        setup.Engine.Play();
        Assert.That(setup.Player.Items[0].Track.Path, Is.EqualTo("101"));
        Assert.That(setup.Player.PositionMs, Is.EqualTo(3210));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ACopyTheOwnerPutInPlaceOfThePlayingFileIsHeardAtOnceFromTheSamePosition(bool playing)
    {
        var setup = new Setup(4);
        setup.Start();
        if (!playing) setup.Engine.Pause();
        setup.Player.PositionMs = 3210;
        var queue = setup.Engine.State.Queue;
        setup.Catalogue.Paths[1] = "101";
        setup.Catalogue.Paths[2] = "102";

        setup.Engine.OnLibraryChange(new([1, 2], LibraryChangeKind.Updated) { PrimaryFilesChanged = true, CopiesReplaced = true, ByOwner = true });

        Assert.Multiple(() =>
        {
            Assert.That(setup.Player.Items.Take(2).Select(item => item.Track.Path), Is.EqualTo(new[] { "101", "102" }));
            Assert.That(setup.Player.PositionMs, Is.EqualTo(3210));
            Assert.That((setup.Player.WantsPlayback, setup.Player.IsPlaying), Is.EqualTo((playing, playing)));
            Assert.That(setup.Engine.State.Queue, Is.SameAs(queue));
            Assert.That(setup.Leases.TryRunUnleased("1", () => { }), Is.True, "the previous file can go to the trash");
            Assert.That(setup.Leases.TryRunUnleased("101", () => { }), Is.False);
        });
        var resets = setup.Player.Resets;
        setup.Engine.OnLibraryChange(new([1], LibraryChangeKind.Updated));
        Assert.That(setup.Player.Resets, Is.EqualTo(resets), "the end of the replacement does not open the file again");
    }

    [Test]
    public void ACopyOfTheNextTrackTheOwnerReplacedLeavesTheMusicAlone()
    {
        var setup = new Setup(4);
        setup.Start();
        var (resets, current) = (setup.Player.Resets, setup.Player.Items[0]);
        setup.Catalogue.Paths[2] = "102";

        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { PrimaryFilesChanged = true, CopiesReplaced = true, ByOwner = true });

        Assert.That(setup.Player.Resets, Is.EqualTo(resets));
        Assert.That(setup.Player.Items[0], Is.SameAs(current));
        Assert.That(setup.Player.Items[1].Track.Path, Is.EqualTo("102"));
    }

    [TestCase(true, "1")]
    [TestCase(false, "101")]
    public void ACopyNobodyPressedForDoesNotBreakIntoTheMusic(bool playing, string expected)
    {
        var setup = new Setup(4);
        setup.Start();
        if (!playing) setup.Engine.Pause();
        setup.Player.PositionMs = 3210;
        setup.Catalogue.Paths[1] = "101";

        setup.Engine.OnLibraryChange(new([1], LibraryChangeKind.Updated) { PrimaryFilesChanged = true, CopiesReplaced = true });

        Assert.That(setup.Player.Items[0].Track.Path, Is.EqualTo(expected));
        Assert.That(setup.Player.PositionMs, Is.EqualTo(3210));
        Assert.That(setup.Player.WantsPlayback, Is.EqualTo(playing));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ACopyThatCannotBeOpenedOrEndsEarlierLeavesThePlayingOne(bool missing)
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Player.PositionMs = 190_000;
        var current = setup.Player.Items[0];
        setup.Catalogue.Paths[1] = "101";
        if (missing)
            setup.Catalogue.Missing.Add(101);
        else
            setup.Catalogue.Durations[1] = 180_000;

        setup.Engine.OnLibraryChange(new([1], LibraryChangeKind.Updated) { PrimaryFilesChanged = true, CopiesReplaced = true, ByOwner = true });

        Assert.That(setup.Player.Items[0], Is.SameAs(current));
        Assert.That((setup.Player.IsPlaying, setup.Player.PositionMs), Is.EqualTo((true, 190_000)));
    }

    [Test]
    public void AnotherCopyOfADamagedDownloadLetsItPlay()
    {
        var earlier = new Setup(3);
        earlier.Start(1);
        var setup = new Setup(3);
        setup.Catalogue.DownloadedWebm.Add(2);
        setup.Engine.Restore(new(earlier.Engine.State.Queue, 50_000, false));
        setup.Engine.OnPlayerError(PlaybackIssue.DecodeFailed, play: false);
        Assert.That(setup.Engine.State.Unavailable, Is.Not.Empty);
        setup.Catalogue.Paths[2] = "102";

        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { PrimaryFilesChanged = true, CopiesReplaced = true, ByOwner = true });
        setup.Engine.Play();

        Assert.That(setup.Engine.State.Unavailable, Is.Empty);
        Assert.That(setup.Player.Items[setup.Player.CurrentIndex].Track.Path, Is.EqualTo("102"));
        Assert.That((setup.Player.IsPlaying, setup.Player.PositionMs), Is.EqualTo((true, 50_000)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ReturningToTheStartOfAReplacedTrackPlaysTheNewFile(bool playing)
    {
        var setup = new Setup(4);
        setup.Start();
        if (!playing) setup.Engine.Pause();
        setup.Player.PositionMs = 30_000;
        var queue = setup.Engine.State.Queue.Entries;
        setup.Catalogue.Paths[1] = "101";
        setup.Engine.OnLibraryChange(new([1], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });

        setup.Engine.SeekTo(20_000);
        Assert.That(setup.Player.Items[0].Track.Path, Is.EqualTo("1"), "a seek inside the track goes on with the copy that plays");

        setup.Engine.Previous();
        Assert.That(setup.Player.Items[0].Track.Path, Is.EqualTo("101"));
        Assert.That(setup.Player.PositionMs, Is.Zero);
        Assert.That(setup.Player.WantsPlayback, Is.EqualTo(playing));
        Assert.That(setup.Engine.State.Queue.Entries, Is.EqualTo(queue));
        Assert.That(setup.Leases.TryRunUnleased("1", () => { }), Is.True);

        var resets = setup.Player.Resets;
        setup.Player.PositionMs = 30_000;
        setup.Engine.Previous();
        Assert.That(setup.Player.Resets, Is.EqualTo(resets), "the new file is open already: the player only seeks");
        Assert.That(setup.Player.PositionMs, Is.Zero);
    }

    [Test]
    public void ARepeatOfAReplacedTrackPlaysTheNewFile()
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Engine.SetRepeat(RepeatMode.One);
        setup.Catalogue.Paths[1] = "101";
        setup.Engine.OnLibraryChange(new([1], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });
        Assert.That(setup.Player.Items[0].Track.Path, Is.EqualTo("1"));

        setup.Engine.OnMediaTransition(setup.Engine.State.Queue.Current!.EntryId, MediaTransitionReason.Repeat, 120_000);

        Assert.That(setup.Player.Items[0].Track.Path, Is.EqualTo("101"));
        Assert.That(setup.Player.PositionMs, Is.Zero);
        Assert.That(setup.Player.WantsPlayback, Is.True);
        Assert.That(setup.Player.RepeatOne, Is.True);
        Assert.That(setup.Leases.TryRunUnleased("1", () => { }), Is.True);

        var resets = setup.Player.Resets;
        setup.Engine.OnMediaTransition(setup.Engine.State.Queue.Current!.EntryId, MediaTransitionReason.Repeat, 120_000);
        Assert.That(setup.Player.Resets, Is.EqualTo(resets));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ADeferredEndOrErrorCannotResumeAfterPause(bool ended)
    {
        var setup = new Setup(3);
        setup.Start();
        setup.Engine.Pause();
        if (ended)
            setup.Engine.OnEnded();
        else
            setup.Engine.OnPlayerError(PlaybackIssue.DecodeFailed, play: true);

        Assert.That(setup.Player.WantsPlayback, Is.False);
        Assert.That(setup.Engine.State.IsPlaying, Is.False);
        setup.Engine.Play();
        Assert.That(setup.Player.IsPlaying, Is.True);
    }

    [Test]
    public void TheEndedEventOfTheTimelineEmptiedByStopDoesNotAdvance()
    {
        var setup = new Setup(4);
        setup.Start();
        setup.Player.PositionMs = 3210;

        setup.Engine.Stop();
        setup.Engine.OnEnded();

        Assert.That(setup.Engine.State.Queue.CurrentIndex, Is.Zero);
        Assert.That(setup.Player.IsPlaying, Is.False);
        Assert.That(setup.Player.Items, Is.Empty);
        setup.Engine.Play();
        Assert.That(setup.Player.Items[0].Track.Path, Is.EqualTo("1"));
        Assert.That(setup.Player.PositionMs, Is.EqualTo(3210));
    }

    [Test]
    public void LogicalReplacementKeepsTheBufferedSuccessorUntilAnEditRemovesItsNativeItem()
    {
        var setup = new Setup(4);
        setup.Start();
        var next = setup.Player.Items[1];
        setup.Catalogue.Paths[2] = "102";
        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });

        Assert.That(setup.Player.Items[1], Is.SameAs(next));
        Assert.That(setup.Leases.TryRunUnleased("2", () => { }), Is.False);
        setup.Engine.Insert([4], next: true);
        Assert.That(setup.Player.Items.Single(item => item.Entry.TrackId == 2).Track.Path, Is.EqualTo("102"));
        Assert.That(setup.Leases.TryRunUnleased("2", () => { }), Is.True);
    }

    [Test]
    public void AnUnrelatedLibraryUpdateAfterASwapKeepsTheBufferedSuccessorAndItsLease()
    {
        var setup = new Setup(4);
        setup.Start();
        var next = setup.Player.Items[1];
        setup.Catalogue.Paths[2] = "102";
        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });

        setup.Engine.OnLibraryChange(new([3], LibraryChangeKind.Updated));
        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated));

        Assert.That(setup.Player.Items[1], Is.SameAs(next));
        Assert.That(setup.Leases.TryRunUnleased("2", () => { }), Is.False);
        setup.Player.MoveNative();
        setup.Engine.OnMediaTransition();
        setup.Player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(setup.Leases.TryRunUnleased("2", () => { }), Is.True);
    }

    [Test]
    public void ABufferedPreviousCopyCanBecomeCurrentAndIsReleasedOnTheFollowingTransition()
    {
        var setup = new Setup(4);
        setup.Start();
        var next = setup.Player.Items[1];
        setup.Catalogue.Paths[2] = "102";
        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });
        setup.Player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(setup.Player.Items[setup.Player.CurrentIndex], Is.SameAs(next));
        Assert.That(setup.Leases.TryRunUnleased("2", () => { }), Is.False);
        setup.Player.MoveNative();
        setup.Engine.OnMediaTransition();
        Assert.That(setup.Leases.TryRunUnleased("2", () => { }), Is.True);
    }

    [Test]
    public void PausedFailedQueueWriteKeepsTickActiveUntilRetried()
    {
        var store = new SnapshotStore();
        var setup = new Setup(4, store);
        Assert.That(setup.Engine.NeedsTick, Is.False);
        setup.Start();
        setup.Engine.Pause();
        Assert.That(setup.Engine.NeedsTick, Is.False);

        store.FailNextQueueWrite = true;
        setup.Engine.Insert([2], next: true);
        Assert.That(setup.Engine.NeedsTick, Is.True);
        var writesBeforeRetry = store.QueueWrites;
        setup.Clock.Advance(PlaybackTuning.PositionCheckpoint);
        setup.Engine.Tick();
        Assert.That(store.QueueWrites, Is.EqualTo(writesBeforeRetry + 1));
        Assert.That(store.Last.Queue.Upcoming.First().TrackId, Is.EqualTo(2));
        Assert.That(setup.Engine.NeedsTick, Is.False);

        setup.Engine.SetTimer(SleepChoice.Minutes15);
        Assert.That(setup.Engine.NeedsTick, Is.True);
        setup.Engine.SetTimer(SleepChoice.Off);
        Assert.That(setup.Engine.NeedsTick, Is.False);
    }

    [Test]
    public void ACheckpointThatFailsForGoodIsTriedLessAndLessOften()
    {
        var store = new SnapshotStore();
        var setup = new Setup(4, store);
        setup.Start();
        setup.Engine.Pause();
        List<int> TriesOf(int seconds)
        {
            var tries = new List<int>();
            for (var second = 1; second <= seconds; second++)
            {
                var before = store.Saves;
                setup.Clock.Advance(TimeSpan.FromSeconds(1));
                setup.Engine.Tick();
                if (store.Saves > before)
                    tries.Add(second);
            }

            return tries;
        }

        store.Fails = true;
        setup.Engine.Insert([2], next: true);
        Assert.That(TriesOf(200), Is.EqualTo(new[] { 5, 15, 35, 75, 135, 195 }));

        store.Fails = false;
        Assert.That(TriesOf(120), Is.EqualTo(new[] { 55 }), "once a minute at least, and no more after it is saved");
        Assert.That(store.Last.Queue.Upcoming.First().TrackId, Is.EqualTo(2));

        store.Fails = true;
        setup.Engine.Insert([3], next: true);
        Assert.That(TriesOf(20), Is.EqualTo(new[] { 5, 15 }), "another failure begins anew");
    }

    [Test]
    public void ACoverTheAlbumGetsWhilePlaying_ReachesTheLockScreenWithoutReplacingTheStream()
    {
        var setup = new Setup(3);
        setup.Start(1);
        setup.Player.PositionMs = 30_000;
        var resets = setup.Player.Resets;
        var entry = setup.Player.Items[setup.Player.CurrentIndex].Entry;
        Assert.That(setup.Player.Items[setup.Player.CurrentIndex].Track.ArtworkHash, Is.Null, "built with the placeholder");

        // Identification gave the album a cover.
        setup.Catalogue.Artwork[2] = "new-cover";
        setup.Engine.OnLibraryChange(new([2], LibraryChangeKind.Updated));

        var update = setup.Player.Updates.Single();
        Assert.That(update.Index, Is.EqualTo(setup.Player.CurrentIndex));
        Assert.That(update.Item.Entry, Is.EqualTo(entry));
        Assert.That(update.Item.Track.ArtworkHash, Is.EqualTo("new-cover"));
        Assert.That(setup.Player.Resets, Is.EqualTo(resets), "the stream was not replaced");
        Assert.That(setup.Player.PositionMs, Is.EqualTo(30_000));

        // Its thumbnail was still rendering: once it is written, the items that use it show it.
        setup.Player.Updates.Clear();
        setup.Engine.OnArtworkReady("other-cover");
        Assert.That(setup.Player.Updates, Is.Empty);
        setup.Engine.OnArtworkReady("new-cover");
        Assert.That(setup.Player.Updates.Select(u => u.Item.Track.TrackId), Is.EqualTo(new long[] { 2 }));

        // The placeholder pictures got ready: every item is shown again.
        setup.Player.Updates.Clear();
        setup.Engine.OnArtworkReady();
        Assert.That(setup.Player.Updates.Select(u => u.Index), Is.EqualTo(Enumerable.Range(0, setup.Player.Items.Count)));
    }

    [Test]
    public void WhenTheMainFileIsOutOfReach_AnotherCopyOfTheTrackPlays()
    {
        var setup = new Setup(2);
        setup.Catalogue.Missing.Add(1);
        setup.Catalogue.Copies[1] = "101";

        setup.Start();

        Assert.Multiple(() =>
        {
            Assert.That(setup.Player.Items[setup.Player.CurrentIndex].Track.Path, Is.EqualTo("101"));
            Assert.That(setup.Player.Items[setup.Player.CurrentIndex].Track.TrackId, Is.EqualTo(1));
            Assert.That(setup.Messages, Is.Empty);
        });
    }

    private sealed class Setup
    {
        private readonly long[] _tracks;
        public FakeTimeProvider Clock { get; } = new();
        public PlayerPort Player { get; } = new();
        public Catalogue Catalogue { get; } = new();
        public SnapshotStore Store { get; }
        public PlaylistStore Playlists { get; } = new();
        public PlaybackCoordinator Engine { get; }
        public PlaybackFileLeases Leases { get; } = new();
        public List<PlaybackMessage> Messages { get; } = [];

        public Setup(int count, SnapshotStore? store = null)
        {
            Store = store ?? new();
            _tracks = Enumerable.Range(1, count).Select(i => (long)i).ToArray();
            Engine = new(Player, Catalogue, Playlists, Store, Clock, NullLogger<PlaybackCoordinator>.Instance, fileLeases: Leases);
            Engine.Message += (_, message) => Messages.Add(message);
        }

        public void Start(int index = 0) => Engine.PlayContext(new(new("album"), _tracks, index));
    }

    private sealed class Catalogue : IPlaybackCatalogue
    {
        public HashSet<long> Excluded { get; } = [];
        public HashSet<long> Disliked { get; } = [];
        public HashSet<long> Missing { get; } = [];
        public HashSet<long> DownloadedWebm { get; } = [];
        public bool CanReadFiles { get; set; } = true;
        public ReplayGainTags Gain { get; set; } = new(-3, .5, -7.2, .8);
        public Dictionary<long, long> Releases { get; } = [];
        public Dictionary<long, string> Artwork { get; } = [];

        public Dictionary<long, string> Paths { get; } = [];
        public Dictionary<long, string> Copies { get; } = [];
        public Dictionary<long, long> Durations { get; } = [];
        public int TrackReads { get; private set; }
        public Action? OnGetTracks { get; set; }
        public int FileReads { get; private set; }
        public int ExclusionReads { get; private set; }
        public int Scans { get; private set; }

        public IReadOnlySet<long> ExcludedTracks()
        {
            ExclusionReads++;
            return Excluded.ToHashSet();
        }

        public IReadOnlySet<long> DislikedTracks() => Disliked.ToHashSet();

        public IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds)
        {
            OnGetTracks?.Invoke();
            TrackReads += trackIds.Count;
            return trackIds.ToDictionary(id => id, id => new PlaybackTrack(id, $"Track {id}", Paths.GetValueOrDefault(id, id.ToString()),
                ReleaseId: Releases.GetValueOrDefault(id, 1), ArtworkHash: Artwork.GetValueOrDefault(id),
                DurationMs: Durations.TryGetValue(id, out var length) ? length : null, Gain: Gain)
                { IsDownloadedWebm = DownloadedWebm.Contains(id) });
        }
        public PlaybackTrack? FindOtherCopy(long trackId) => Copies.TryGetValue(trackId, out var path) ? new(trackId, $"Track {trackId}", path) : null;
        public bool FileExists(string path)
        {
            FileReads++;
            return !Missing.Contains(long.Parse(path));
        }
        public Task RescanAsync()
        {
            Scans++;
            return Task.CompletedTask;
        }
    }

    private sealed class PlayerPort : IPlaybackPlayer
    {
        public List<WindowItem> Items { get; private set; } = [];
        public int CurrentIndex { get; private set; } = -1;
        public long PositionMs { get; set; }
        public long? DurationMs => 120_000;
        public bool IsPlaying { get; set; }
        public bool WantsPlayback { get; private set; }
        public bool LoudnessAvailable => true;
        public int Resets { get; private set; }
        public bool RepeatOne { get; private set; }
        public bool PauseAtEnd { get; private set; }
        public float Volume { get; private set; } = 1;
        public IReadOnlyDictionary<long, LoudnessInfo> Gains { get; private set; } = new Dictionary<long, LoudnessInfo>();

        public void SetWindow(PlaybackWindow window, long positionMs)
        {
            Resets++;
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
            Assert.That(CurrentIndex, Is.Not.InRange(start, end - 1));
            Items.RemoveRange(start, end - start);
            if (start < CurrentIndex)
                CurrentIndex -= end - start;
        }

        public void Seek(int index, long positionMs)
        {
            CurrentIndex = index;
            PositionMs = positionMs;
        }

        public void MoveNative() => Seek(CurrentIndex + 1, 0);
        public void Pause() => IsPlaying = WantsPlayback = false;
        public void Play() => IsPlaying = WantsPlayback = Items.Count > 0;
        public void SetRepeatOne(bool enabled) => RepeatOne = enabled;
        public void SetPauseAtEnd(bool enabled) => PauseAtEnd = enabled;
        public void SetVolume(float volume) => Volume = volume;
        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains) => Gains = gains;

        public List<(int Index, WindowItem Item)> Updates { get; } = [];

        public void UpdateMetadata(int index, WindowItem item)
        {
            Assert.That(Items[index].Entry.EntryId, Is.EqualTo(item.Entry.EntryId), "the same entry");
            Assert.That(Items[index].Track.Path, Is.EqualTo(item.Track.Path), "the same stream");
            Updates.Add((index, item));
            Items[index] = item;
        }
    }

    private sealed class SnapshotStore : IPlaybackSnapshotStore
    {
        public PlaybackSnapshot Last { get; private set; } = PlaybackSnapshot.Empty;
        public bool WroteQueue { get; private set; }
        public int QueueWrites { get; private set; }
        public bool FailNextQueueWrite { get; set; }
        public Task DelayCheckpoint { get; set; } = Task.CompletedTask;
        public Task<PlaybackSnapshot> ReadAsync() => Task.FromResult(Last);
        public int Saves { get; private set; }
        public bool Fails { get; set; }
        public Task SaveAsync(PlaybackSnapshot snapshot, bool writeQueue)
        {
            Saves++;
            if (Fails)
                return Task.FromException(new IOException("The disk is full."));
            if (writeQueue)
            {
                QueueWrites++;
                if (FailNextQueueWrite)
                {
                    FailNextQueueWrite = false;
                    return Task.FromException(new IOException("Failed to write queue in test."));
                }
            }

            Last = snapshot;
            WroteQueue = writeQueue;
            return DelayCheckpoint;
        }
    }

    private sealed class PlaylistStore : IPlaylistRepository
    {
        public (string Name, long[] Tracks)? Saved { get; private set; }
        public Task CreateAsync(string name, IReadOnlyList<long> trackIds)
        {
            Saved = (name, trackIds.ToArray());
            return Task.CompletedTask;
        }
    }
}
