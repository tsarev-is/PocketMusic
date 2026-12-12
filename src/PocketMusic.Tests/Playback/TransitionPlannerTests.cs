using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The choice between a gapless transition, a crossfade and the end of playback.
/// </summary>
public sealed class TransitionPlannerTests
{
    private const long Minutes4 = 240_000;

    private static WindowItem Item(long entry, int sourceIndex, long? release = 7, int? number = null, int? disc = null,
        long duration = Minutes4, QueuePart part = QueuePart.Source) =>
        new(new QueueEntry(entry, entry * 10, part, sourceIndex),
            new PlaybackTrack(entry * 10, $"Track {entry}", $"/music/{entry}.mp3", release, DurationMs: duration)
            {
                TrackNumber = number,
                DiscNumber = disc,
            });

    private static TransitionPlan Plan(WindowItem current, WindowItem? next, int seconds = 6, bool shuffled = false,
        bool repeatOne = false, bool preview = false, bool stopAtEnd = false, bool unavailable = false) =>
        TransitionPlanner.Plan(new(current, next)
        {
            Shuffled = shuffled,
            RepeatOne = repeatOne,
            Preview = preview,
            StopAtEnd = stopAtEnd,
            NextUnavailable = unavailable,
        }, seconds);

    [Test]
    public void AlbumInOrderPlaysGaplessAndAMixCrossfades()
    {
        Assert.Multiple(() =>
        {
            // The third track of an album into the fourth: gapless, no overlap.
            Assert.That(Plan(Item(3, 2, number: 3), Item(4, 3, number: 4)),
                Is.EqualTo(new TransitionPlan(TransitionStyle.Gapless, 0, 3, 4)));
            // The last track of the first disc into the first of the second.
            Assert.That(Plan(Item(1, 9, number: 12, disc: 1), Item(2, 10, number: 1, disc: 2)).Style, Is.EqualTo(TransitionStyle.Gapless));
            // An album without track numbers keeps its order from the source.
            Assert.That(Plan(Item(1, 0), Item(2, 1)).Style, Is.EqualTo(TransitionStyle.Gapless));
            // A mix: tracks of different releases overlap for the whole setting.
            Assert.That(Plan(Item(1, 0, release: 1), Item(2, 1, release: 2)),
                Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, 6_000, 1, 2)));
            // Tracks without a release are never «the same album».
            Assert.That(Plan(Item(1, 0, release: null), Item(2, 1, release: null)).Style, Is.EqualTo(TransitionStyle.Crossfade));
        });
    }

    [Test]
    public void ShuffledAlbumAndManualOrderCrossfade()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Plan(Item(3, 2, number: 3), Item(4, 3, number: 4), shuffled: true).Style, Is.EqualTo(TransitionStyle.Crossfade),
                "a shuffled album crossfades even where two neighbours meet by chance");
            Assert.That(Plan(Item(3, 2, number: 3), Item(5, 3, number: 5)).Style, Is.EqualTo(TransitionStyle.Crossfade),
                "a track moved up by hand does not follow by number");
            Assert.That(Plan(Item(3, 2, number: 3), Item(4, -1, number: 4, part: QueuePart.Manual)).Style, Is.EqualTo(TransitionStyle.Crossfade),
                "the next track put there with «Играть следующим» is an entry of the owner, not the order of the album");
            Assert.That(Plan(Item(3, 2, number: 3), Item(4, 5, number: 4)).Style, Is.EqualTo(TransitionStyle.Crossfade),
                "the two are not neighbours in the source");
            Assert.That(Plan(Item(10, 9, number: 10), Item(1, 0, number: 1)).Style, Is.EqualTo(TransitionStyle.Crossfade),
                "«Повтор всего» from the last track to the first");
        });
    }

    [Test]
    public void GaplessWhereTheOverlapDoesNotBelong()
    {
        var current = Item(1, 0, release: 1);
        var next = Item(2, 1, release: 2);
        Assert.Multiple(() =>
        {
            Assert.That(Plan(current, next, seconds: 0).Style, Is.EqualTo(TransitionStyle.Gapless), "the crossfade is off by default");
            Assert.That(Plan(current, next, repeatOne: true).Style, Is.EqualTo(TransitionStyle.Gapless), "«Повтор одного»");
            Assert.That(Plan(current, next, preview: true).Style, Is.EqualTo(TransitionStyle.Gapless), "a preview");
            Assert.That(Plan(current, next, unavailable: true).Style, Is.EqualTo(TransitionStyle.Gapless), "the next file could not be prepared");
            Assert.That(Plan(current, null), Is.EqualTo(new TransitionPlan(TransitionStyle.End, 0, 1, null)), "the end of the queue");
            Assert.That(Plan(current, next, stopAtEnd: true).Style, Is.EqualTo(TransitionStyle.End), "the sleep timer «до конца трека»");
        });
    }

    [TestCase(12, 20_000, Minutes4, 6_666)]
    [TestCase(12, Minutes4, 21_000, 7_000)]
    [TestCase(6, Minutes4, Minutes4, 6_000)]
    [TestCase(1, Minutes4, Minutes4, 1_000)]
    [TestCase(30, Minutes4, Minutes4, 12_000)]
    public void TheOverlapIsAtMostAThirdOfTheShorterTrack(int seconds, long current, long next, long expected)
    {
        var plan = Plan(Item(1, 0, release: 1, duration: current), Item(2, 1, release: 2, duration: next), seconds);
        Assert.That(plan, Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, expected, 1, 2)));
    }

    [Test]
    public void AnOverlapShorterThanASecondPlaysGapless()
    {
        var plan = Plan(Item(1, 0, release: 1, duration: 2_900), Item(2, 1, release: 2), 12);
        Assert.That(plan.Style, Is.EqualTo(TransitionStyle.Gapless));
    }

    [Test]
    public void TheMeasuredLengthOfTheCurrentTrackWins()
    {
        var plan = TransitionPlanner.Plan(new(Item(1, 0, release: 1, duration: Minutes4), Item(2, 1, release: 2)) { CurrentDurationMs = 15_000 }, 12);
        Assert.That(plan.DurationMs, Is.EqualTo(5_000));
    }
}
