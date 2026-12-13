using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The part of the queue «Автопродолжение» fills, and the refills of a radio.
/// </summary>
public sealed class PlaybackQueueAutoplayTests
{
    private static readonly QueueSource Album = new("album", "10", "Альбом");
    private static readonly QueueSource Radio = new(RecommendationSurfaces.Radio, "track:1", "Радио");

    private static PlaybackQueue Queue(bool autoplay = true) =>
        PlaybackQueue.Empty.Start(new(Album, [1, 2, 3]), new HashSet<long>(), false, 3) with { Autoplay = autoplay };

    private static RefillTrack[] Guesses(params long[] tracks) => tracks.Select(t => new RefillTrack(t, new QueueOrigin(RecommendationSurfaces.Autoplay, ExposureId: t * 10))).ToArray();

    private static PlaybackQueue Filled(params long[] tracks) => Refill(Queue(), QueuePart.Autoplay, false, tracks);

    private static PlaybackQueue Refill(PlaybackQueue queue, QueuePart part, bool replace, params long[] tracks) =>
        queue.Refill(new QueueRefill(part, queue.Source, queue.Current!.EntryId, Guesses(tracks), replace), new HashSet<long>());

    private static long[] Upcoming(PlaybackQueue queue) => queue.Upcoming.Select(e => e.TrackId).ToArray();

    [Test]
    public void TheGuessesStandAfterEverythingTheOwnerPutIntoTheQueue()
    {
        var queue = Filled(20, 21).Insert([9], next: false, out _);

        Assert.That(Upcoming(queue), Is.EqualTo(new long[] { 9, 2, 3, 20, 21 }));
        Assert.That(queue.Upcoming.Last().EffectiveOrigin, Is.EqualTo(new QueueOrigin(RecommendationSurfaces.Autoplay, ExposureId: 210)));
        Assert.That(Upcoming(queue.Clear()), Is.EqualTo(new long[] { 20, 21 }), "«Очистить» is about the tracks of the owner");
        Assert.That(Upcoming(queue.SetAutoplay(false)), Is.EqualTo(new long[] { 9, 2, 3 }));
    }

    [Test]
    public void ARefillOfAnotherMomentChangesNothing()
    {
        var queue = Queue();
        var late = new QueueRefill(QueuePart.Autoplay, Album, queue.Entries[1].EntryId, Guesses(20), false);

        Assert.That(queue.Refill(late, new HashSet<long>()), Is.EqualTo(queue), "another track plays");
        Assert.That(queue.Refill(late with { CurrentEntryId = queue.Current!.EntryId, Source = Radio }, new HashSet<long>()), Is.EqualTo(queue), "another queue");
        Assert.That(Upcoming(Refill(Queue(autoplay: false), QueuePart.Autoplay, false, 20)), Is.EqualTo(new long[] { 2, 3 }), "switched off meanwhile");
        Assert.That(Upcoming(queue.Refill(late with { CurrentEntryId = queue.Current!.EntryId }, new HashSet<long> { 20 })), Is.EqualTo(new long[] { 2, 3 }), "a track that is gone");
    }

    [Test]
    public void AnotherSourceLeavesTheTracksAndDoesNotAskWhichOnePlays()
    {
        var queue = PlaybackQueue.Empty.Start(new(Radio, [1, 2, 3]), new HashSet<long>(), false, 3);
        var next = new QueueSource(RecommendationSurfaces.Radio, "track:2", "Другое");
        var change = new QueueRefill(QueuePart.Source, Radio, queue.Entries[2].EntryId, [], false) { NextSource = next };

        Assert.That(queue.Refill(change, new HashSet<long>()), Is.EqualTo(queue with { Source = next }));
        Assert.That(queue.Refill(change with { Source = Album }, new HashSet<long>()), Is.EqualTo(queue), "another queue plays by now");
    }

    [Test]
    public void ARefillChosenForAnotherStateOfTheQueueChangesNothing()
    {
        var queue = Queue();
        var refill = new QueueRefill(QueuePart.Autoplay, Album, queue.Current!.EntryId, Guesses(20), false) { Revision = queue.Revision };
        Assert.That(Upcoming(queue.Refill(refill, new HashSet<long>())), Is.EqualTo(new long[] { 2, 3, 20 }));

        Assert.That(Upcoming((queue with { Repeat = RepeatMode.All }).Refill(refill with { Revision = null }, new HashSet<long>())), Is.EqualTo(new long[] { 2, 3 }), "a queue that repeats has no end");
        Assert.That(Upcoming(queue.Insert([9], next: true, out _).Refill(refill, new HashSet<long>())), Is.EqualTo(new long[] { 9, 2, 3 }), "chosen without the new track");
        Assert.That((queue with { Repeat = RepeatMode.All } with { Repeat = RepeatMode.Off }).Revision, Is.EqualTo(queue.Revision));
    }

    [Test]
    public void ReplacingLeavesTheOtherPartsAlone()
    {
        var queue = Refill(Filled(20, 21).Insert([9], next: true, out _), QueuePart.Autoplay, true, 30);

        Assert.That(Upcoming(queue), Is.EqualTo(new long[] { 9, 2, 3, 30 }));
    }

    [Test]
    public void HigherAndADragKeepAGuessInTheQueueAndTheOwnTracksDoNotFallIntoTheSection()
    {
        var pinned = Filled(20, 21).Pin(4);
        Assert.That(pinned.Upcoming.Select(e => (e.TrackId, e.Part)),
            Is.EqualTo(new[] { (2L, QueuePart.Source), (3L, QueuePart.Source), (21L, QueuePart.Source), (20L, QueuePart.Autoplay) }));
        Assert.That(Upcoming(Refill(pinned, QueuePart.Autoplay, true, 30)), Is.EqualTo(new long[] { 2, 3, 21, 30 }), "a new choice does not take it away");

        var dragged = Filled(20, 21).Move(4, 1);
        Assert.That(Upcoming(dragged), Is.EqualTo(new long[] { 21, 2, 3, 20 }));
        Assert.That(dragged.Entries[1].Part, Is.Not.EqualTo(QueuePart.Autoplay));

        var own = Filled(20, 21).Move(1, 4);
        Assert.That(own.Upcoming.Select(e => e.TrackId).Take(2), Is.EqualTo(new long[] { 3, 2 }), "it stops before the section");
    }

    [Test]
    public void TheCoordinatorStartsANewQueueWithTheDefaultAndSavesOnlyTheTracksOfTheOwner()
    {
        var on = true;
        var playback = new CoordinatorPlayback(3);
        var engine = new PlaybackCoordinator(playback.Player, playback.Catalogue, playback.Playlists, new CoordinatorPlayback.MemorySnapshots(), playback.Clock, NullLogger<PlaybackCoordinator>.Instance,
            autoplay: () => on);
        engine.PlayContext(new QueueContext(Album, [1, 2, 3]));
        Assert.That(engine.State.Queue.Autoplay, Is.True);
        engine.Refill(new QueueRefill(QueuePart.Autoplay, Album, engine.State.Queue.Current!.EntryId, Guesses(20, 21), false));
        Assert.That(Upcoming(engine.State.Queue), Is.EqualTo(new long[] { 2, 3, 20, 21 }));

        _ = engine.SaveQueueAsPlaylist("Вечер");
        Assert.That(playback.Playlists.Saved.Single().Tracks, Is.EqualTo(new long[] { 1, 2, 3 }));

        engine.MoveBy(engine.State.Queue.Upcoming.Last().EntryId, -1);
        Assert.That(engine.State.Queue.Upcoming.Select(e => e.Part), Is.EqualTo(new[] { QueuePart.Source, QueuePart.Source, QueuePart.Source, QueuePart.Autoplay }));

        engine.SetRepeat(RepeatMode.All);
        Assert.That(Upcoming(engine.State.Queue), Is.EqualTo(new long[] { 2, 3, 21 }), "a queue that repeats has no end");

        on = false;
        engine.PlayContext(new QueueContext(Album, [1, 2]));
        Assert.That(engine.State.Queue.Autoplay, Is.False);
    }
}
