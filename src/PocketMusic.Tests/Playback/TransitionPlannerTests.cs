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
    public void AStreamFadesInOnlyWhenEnoughOfItIsHere()
    {
        TransitionPlan With(long? buffered) => TransitionPlanner.Plan(new(Item(1, 0, release: 1), Item(2, 1, release: null)) { NextBufferedMs = buffered }, 6);

        Assert.Multiple(() =>
        {
            Assert.That(With(2_000), Is.EqualTo(new TransitionPlan(TransitionStyle.Gapless, 0, 1, 2)), "two seconds of a slow network: the current track plays out");
            Assert.That(With(6_000 + TransitionPlanner.StreamReserveMs - 1).Style, Is.EqualTo(TransitionStyle.Gapless));
            Assert.That(With(6_000 + TransitionPlanner.StreamReserveMs), Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, 6_000, 1, 2)));
            Assert.That(With(long.MaxValue).Style, Is.EqualTo(TransitionStyle.Crossfade), "a whole track in the cache");
            Assert.That(With(null).Style, Is.EqualTo(TransitionStyle.Crossfade), "a file");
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

    private static WindowItem Measured(long id, double? bpm, int key, bool minor = false, double confidence = 1, long outro = 235_000)
    {
        var item = Item(id, (int)id, release: null);
        return item with { Track = item.Track with { Bpm = bpm, Transition = new(key, minor, confidence, 2_000, 235_000, outro) } };
    }

    [TestCase(120, 122, 0, false, 7, false, 12)]
    [TestCase(90, 140, 0, false, 6, false, 3)]
    [TestCase(120, 60, 9, true, 0, false, 12)]
    [TestCase(60, 120, 0, false, 9, true, 12)]
    [TestCase(120, 127.2, 0, false, 5, false, 12)]
    [TestCase(100, 106, 0, false, 5, false, 12)]
    [TestCase(100, 106.1, 0, false, 0, false, 6)]
    [TestCase(100, 100, 4, true, 11, true, 12)]
    [TestCase(100, 100, 4, true, 4, false, 6)]
    [TestCase(100, 100, 0, false, 6, false, 6)]
    public void CompatibilitySetsTheOverlapBetweenAudibleParts(double a, double b, int first, bool minor, int second, bool nextMinor, int seconds)
    {
        var plan = TransitionPlanner.Plan(new(Measured(1, a, first, minor), Measured(2, b, second, nextMinor, 0.5)), 0, smooth: true);
        Assert.That(plan, Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, seconds * 1000, 1, 2)
        {
            StartMs = 235_000 - seconds * 1000,
            AudibleEndMs = 235_000,
            IncomingStartMs = 2_000,
        }));
    }

    [Test]
    public void LongFadeStartsEarlyAndShortTracksLimitTheOverlap()
    {
        var current = Measured(1, 120, 0, outro: 215_000);
        var next = Measured(2, 120, 0);
        var early = TransitionPlanner.Plan(new(current, next), 1, smooth: true);
        Assert.That((early.StartMs, early.DurationMs), Is.EqualTo((215_000, 12_000)));
        var shortTrack = next with { Track = next.Track with { DurationMs = 15_000 } };
        Assert.That(TransitionPlanner.Plan(new(current, shortTrack), 1, smooth: true).DurationMs, Is.EqualTo(5_000));
        Assert.That(TransitionPlanner.Plan(new(current, next), 1), Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, 1000, 1, 2)));
    }

    [TestCase(0, 4000)]
    [TestCase(8, 8000)]
    public void MissingAnalysisUsesOrdinaryCrossfadeWithoutTrimming(int seconds, long expected)
    {
        var known = Measured(1, 120, 0);
        var missing = Item(2, 1);
        Assert.That(TransitionPlanner.Plan(new(known, missing), seconds, true), Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, expected, 1, 2)));
        Assert.That(TransitionPlanner.Plan(new(missing, known), seconds, true), Is.EqualTo(new TransitionPlan(TransitionStyle.Crossfade, expected, 2, 1)));
    }

    [TestCase(null, 0, 1)]
    [TestCase(null, 6, 1)]
    [TestCase(120, 0, 0.499)]
    [TestCase(90, 6, 0.499)]
    [TestCase(null, 0, 0)]
    public void UnknownTempoOrKeyKeepsTheMeasuredBoundaries(double? bpm, int key, double confidence)
    {
        var known = Measured(1, 120, 0);
        var unknown = Measured(2, bpm, key, confidence: confidence, outro: 215_000);
        var plan = new TransitionPlan(TransitionStyle.Crossfade, 6000, 1, 2)
        {
            StartMs = 229_000, AudibleEndMs = 235_000, IncomingStartMs = 2000,
        };
        Assert.That(TransitionPlanner.Plan(new(known, unknown), 0, true), Is.EqualTo(plan));
        Assert.That(TransitionPlanner.Plan(new(unknown, known), 8, true),
            Is.EqualTo(plan with { FromEntryId = 2, ToEntryId = 1, StartMs = 215_000 }));
    }

    [Test]
    public void SmoothNeverTrimsAnAlbumRepeatPreviewOrStop()
    {
        var current = Measured(1, 120, 0);
        var next = Measured(2, 120, 0);
        var pair = new TransitionPair(current, next);
        var album = new TransitionPair(current with { Track = current.Track with { ReleaseId = 7 } }, next with { Track = next.Track with { ReleaseId = 7 } });
        foreach (var keep in new[] { album, pair with { RepeatOne = true }, pair with { Preview = true }, pair with { NextUnavailable = true } })
            Assert.That(TransitionPlanner.Plan(keep, 0, true), Is.EqualTo(new TransitionPlan(TransitionStyle.Gapless, 0, 1, 2)));
        Assert.That(TransitionPlanner.Plan(pair with { StopAtEnd = true }, 12, true), Is.EqualTo(new TransitionPlan(TransitionStyle.End, 0, 1)));
    }
}
