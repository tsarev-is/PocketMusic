using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Playback;

[Category("Smoke")]
public sealed class PlaybackQueueTests
{
    private static PlaybackQueue Album(int start = 4) =>
        PlaybackQueue.Empty.Start(new(new("album", "10", "Album"), Enumerable.Range(1, 12).Select(i => (long)i).ToArray(), start), new HashSet<long>(), false, 3);

    private static long[] Tracks(IEnumerable<QueueEntry> entries) => entries.Select(entry => entry.TrackId).ToArray();

    [Test]
    public void ContextKeepsOnlyManualUpcomingAndBuildsNewHistory()
    {
        var queue = Album().Insert([101], next: false, out _);
        Assert.That(Tracks(queue.History), Is.EqualTo(new long[] { 1, 2, 3, 4 }));
        Assert.That(queue.Current!.TrackId, Is.EqualTo(5));
        Assert.That(Tracks(queue.Upcoming), Is.EqualTo(new long[] { 101, 6, 7, 8, 9, 10, 11, 12 }));

        queue = queue.Jump(6);
        Assert.That(Tracks(queue.History), Is.EqualTo(new long[] { 1, 2, 3, 4, 5, 101 }));
        queue = queue.Insert([102, 103], next: true, out _)
            .Start(new(new("playlist"), [20, 21, 22, 23], 2), new HashSet<long>(), false, 3);
        Assert.Multiple(() =>
        {
            Assert.That(Tracks(queue.History), Is.EqualTo(new long[] { 20, 21 }));
            Assert.That(queue.Current!.TrackId, Is.EqualTo(22));
            Assert.That(Tracks(queue.Upcoming), Is.EqualTo(new long[] { 102, 103, 23 }));
        });
    }

    [Test]
    public void EnqueueBlocksKeepOrderAndRepeatedTracksHaveDistinctIds()
    {
        var queue = Album().Insert([101], next: false, out _)
            .Insert([102, 102], next: false, out var duplicateIds)
            .Insert([103, 104, 105], next: true, out _)
            .Insert([106], next: true, out var last);

        Assert.That(Tracks(queue.Upcoming.Take(7)), Is.EqualTo(new long[] { 106, 103, 104, 105, 101, 102, 102 }));
        Assert.That(duplicateIds.Distinct().Count(), Is.EqualTo(2));
        Assert.That(Tracks(UndoRecord.Insert(last, false).Apply(queue).Queue.Upcoming.Take(3)), Is.EqualTo(new long[] { 103, 104, 105 }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void EnqueueIntoEmptyStartsAtFirstTrackAndUndoClearsIt(bool next)
    {
        var queue = PlaybackQueue.Empty.Insert([4, 5], next, out var added);
        Assert.That(queue.Current!.TrackId, Is.EqualTo(4));
        Assert.That(UndoRecord.Insert(added, false).Apply(queue).Queue.Current, Is.Null);
    }

    [Test]
    public void RemoveUndoReturnsToNeighborsAfterPlaybackAdvances()
    {
        var queue = Album();
        var undo = UndoRecord.Remove(queue, 7);
        queue = queue.RemoveAt(7).Jump(8);
        var restored = undo.Apply(queue).Queue;
        Assert.That(restored.Current!.TrackId, Is.EqualTo(10));
        Assert.That(Tracks(restored.History.Skip(5)), Is.EqualTo(new long[] { 6, 7, 8, 9 }));
    }

    [Test]
    public void RemoveUndoUsesRightNeighborOrClampedIndexWhenOtherNeighborsDisappear()
    {
        var queue = Album();
        var undo = UndoRecord.Remove(queue, 7);
        queue = queue.RemoveAt(7).RemoveAt(6);
        Assert.That(Tracks(undo.Apply(queue).Queue.Upcoming.Take(3)), Is.EqualTo(new long[] { 6, 8, 9 }));
        queue = queue.RemoveAt(6).RemoveAt(6).RemoveAt(6).RemoveAt(6);
        Assert.That(undo.Apply(queue).Queue.Entries[^1].TrackId, Is.EqualTo(8));
    }

    [Test]
    public void MoveChangesSectionAndIsUndoable()
    {
        var queue = Album().Insert([101, 102], next: true, out _);
        Assert.That(queue.CanMoveUp(5), Is.False);
        Assert.That(queue.CanMoveDown(queue.Entries.Length - 1), Is.False);

        var movedDown = queue.Move(6, 7);
        Assert.That(Tracks(movedDown.Upcoming.Take(4)), Is.EqualTo(new long[] { 101, 6, 102, 7 }));
        Assert.That(movedDown.Entries[7].Part, Is.EqualTo(QueuePart.Source));
        var undo = UndoRecord.Move(queue, 7);
        var movedUp = queue.Move(7, 6);
        Assert.That(movedUp.Entries[6].Part, Is.EqualTo(QueuePart.Manual));
        Assert.That(undo.Apply(movedUp).Queue.Entries, Is.EqualTo(queue.Entries));

        var newContext = movedUp.Start(new(new("playlist"), [20, 21, 22], 1), new HashSet<long>(), false, 3);
        Assert.That(Tracks(newContext.Upcoming), Is.EqualTo(new long[] { 101, 6, 102, 22 }));
    }

    [Test]
    public void ClearAndReplaceHaveDifferentUndoBehavior()
    {
        var queue = Album().Insert([101, 102, 103], next: true, out _) with { Repeat = RepeatMode.All };
        var cleared = queue.Clear();
        var undoClear = UndoRecord.Remove(queue, 5, queue.Entries.Length - 5, clear: true);
        Assert.That(cleared.Upcoming, Is.Empty);
        Assert.That(cleared.History, Is.EqualTo(queue.History));
        Assert.That(cleared.NextIndices(automatic: true), Is.Empty);
        Assert.That(undoClear.Apply(cleared).Queue.Entries, Is.EqualTo(queue.Entries));

        var replacement = queue.Start(new(new("album"), [20, 21, 22]), new HashSet<long>(), true, 3);
        var (restored, position) = UndoRecord.Replace(queue, 130_000).Apply(replacement);
        Assert.That(Tracks(replacement.Entries), Is.EqualTo(new long[] { 20, 21, 22 }));
        Assert.That(restored.Entries, Is.EqualTo(queue.Entries));
        Assert.That(restored.Current, Is.EqualTo(queue.Current));
        Assert.That(restored.Insert([99], next: true, out var ids).Current, Is.EqualTo(queue.Current));
        Assert.That(ids.Single(), Is.GreaterThan(replacement.Entries.Max(entry => entry.EntryId)));
        Assert.That(position, Is.EqualTo(130_000));
    }

    [Test]
    public void JumpBackRestoresSectionsAndJumpAheadMovesInterveningEntriesToHistory()
    {
        var queue = Album().Insert([101, 102], next: true, out _).Jump(8);
        queue = queue.Jump(4);
        Assert.That(Tracks(queue.Upcoming.Take(4)), Is.EqualTo(new long[] { 101, 102, 6, 7 }));
        queue = queue.Jump(9);
        Assert.That(Tracks(queue.History.TakeLast(5)), Is.EqualTo(new long[] { 5, 101, 102, 6, 7 }));
        Assert.That(queue.Current!.TrackId, Is.EqualTo(8));
        Assert.That(Tracks(queue.Upcoming), Is.EqualTo(new long[] { 9, 10, 11, 12 }));
    }

    [Test]
    public void ShufflePreservesManualHistoryAndCurrentThenOffRestoresSourceAroundCurrent()
    {
        var queue = Album().Insert([101, 102], true, out _);
        var shuffled = queue.SetShuffle(true, 74);
        Assert.That(shuffled.History, Is.EqualTo(queue.History));
        Assert.That(shuffled.Current, Is.EqualTo(queue.Current));
        Assert.That(Tracks(shuffled.Upcoming.Take(2)), Is.EqualTo(new long[] { 101, 102 }));
        Assert.That(Tracks(shuffled.Upcoming.Skip(2)), Is.EquivalentTo(Enumerable.Range(6, 7).Select(i => (long)i)));
        Assert.That(shuffled.Entries, Is.EqualTo(queue.SetShuffle(true, 74).Entries));

        var playingNine = shuffled.Jump(shuffled.Entries.Select(e => e.TrackId).ToList().IndexOf(9));
        var ordered = playingNine.SetShuffle(false, 99);
        Assert.That(Tracks(ordered.History.Where(e => e.Part == QueuePart.Source)), Is.EqualTo(Enumerable.Range(1, 8).Select(i => (long)i)));
        Assert.That(Tracks(ordered.Upcoming), Is.EqualTo(new long[] { 10, 11, 12 }));
    }

    [Test]
    public void ShuffleLaunchPlaysEveryOccurrenceInOnePass()
    {
        var ids = Enumerable.Range(1, 40).Select(i => (long)i).ToArray();
        var queue = PlaybackQueue.Empty.Start(new(new("playlist"), ids, Shuffle: true), new HashSet<long>(), false, 99);
        Assert.That(queue.History, Is.Empty);
        Assert.That(Tracks(queue.Entries), Is.EquivalentTo(ids));
        Assert.That(Tracks(queue.Entries), Is.Not.EqualTo(ids));
    }

    [Test]
    public void TenThousandRandomReorderingSequencesPreserveEntryMultiset()
    {
        var random = new Random(91712);
        for (var trial = 0; trial < 10_000; trial++)
        {
            var queue = Album(random.Next(12)).Insert([2, 3, 3], next: true, out _);
            var expected = queue.Entries.Select(e => (e.EntryId, e.TrackId)).Order().ToArray();
            for (var command = 0; command < 12; command++)
            {
                var index = random.Next(queue.Entries.Length);
                queue = random.Next(3) switch
                {
                    0 => queue.SetShuffle(!queue.Shuffle, random.Next()),
                    1 => queue.Jump(index),
                    _ => queue.Move(index, random.Next(queue.Entries.Length))
                };

                if (!queue.Entries.Select(e => (e.EntryId, e.TrackId)).Order().SequenceEqual(expected))
                    Assert.Fail($"Entry membership changed in trial {trial}, operation {command}");
            }
        }
    }

    [Test]
    public void RepeatCycleAndAutomaticVersusManualNavigation()
    {
        var queue = Album(11);
        Assert.That(queue.NextIndices(automatic: true), Is.Empty);
        queue = queue with { Repeat = queue.NextRepeat() };
        Assert.That(queue.Repeat, Is.EqualTo(RepeatMode.All));
        Assert.That(queue.NextIndices(automatic: true).First(), Is.Zero);
        queue = queue.Jump(4) with { Repeat = queue.NextRepeat() };
        Assert.That(queue.Repeat, Is.EqualTo(RepeatMode.One));
        Assert.That(queue.NextIndices(automatic: true), Is.EqualTo(new[] { 4 }));
        Assert.That(queue.NextIndices(automatic: false).First(), Is.EqualTo(5));
        Assert.That(queue.NextRepeat(), Is.EqualTo(RepeatMode.Off));
    }
}
