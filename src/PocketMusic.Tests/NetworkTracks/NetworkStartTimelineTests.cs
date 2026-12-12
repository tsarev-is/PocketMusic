using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The measurement of the start of a track from the network: one line per start with every stage and
/// nothing that names the track, and the p50 and p95 of the debug command.
/// </summary>
public sealed class NetworkStartTimelineTests
{
    private const string Id = "yt:dQw4w9WgXcQ";

    private FakeTimeProvider _clock = null!;
    private TestLog _log = null!;
    private NetworkStartTimeline _timeline = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero));
        _log = new TestLog();
        _timeline = new NetworkStartTimeline(_clock, _log.For<NetworkStartTimeline>());
    }

    [TearDown]
    public void TearDown() => _log.Dispose();

    [Test]
    public void AStartThatSoundsWritesOneLineWithEveryStageAndNoIdAddressOrTitle()
    {
        _timeline.Mark(Id, NetworkStartStage.Press);
        Step(40, NetworkStartStage.Ask);
        Step(10, NetworkStartStage.Turn);
        Step(300, NetworkStartStage.Extract);
        Step(900, NetworkStartStage.Address);
        _timeline.From(Id, "fast");
        Step(250, NetworkStartStage.Bytes);
        Step(500, NetworkStartStage.Sound);

        var line = _log.WithCode(NetworkStartTimeline.Code).Single().Message;

        Assert.Multiple(() =>
        {
            Assert.That(line, Is.EqualTo("PLAY-NET-START source=fast outcome=sound ask=40 queue=10 launch=300 extract=900 bytes=250 sound=500 total=2000"));
            Assert.That(line, Does.Not.Contain("dQw4w9WgXcQ"), "no ID of the track");
            Assert.That(line, Does.Not.Contain("http").And.Not.Contain("googlevideo"), "no address");
            Assert.That(_timeline.Recent.Single().Sounded, Is.True);
        });
    }

    [Test]
    public void AStageThatDidNotComeIsADashAndTheNextOneCountsFromTheOneBefore()
    {
        _timeline.Mark(Id, NetworkStartStage.Press);
        Step(20, NetworkStartStage.Ask);
        Step(30, NetworkStartStage.Address);
        _timeline.From(Id, "known");
        Step(400, NetworkStartStage.Bytes);
        Step(100, NetworkStartStage.Sound);

        Assert.That(_log.WithCode(NetworkStartTimeline.Code).Single().Message,
            Is.EqualTo("PLAY-NET-START source=known outcome=sound ask=20 queue=- launch=- extract=30 bytes=400 sound=100 total=550"));
    }

    [Test]
    public void AStartFromTheCacheNeedsNoAddress()
    {
        _timeline.Mark(Id, NetworkStartStage.Press);
        Step(120, NetworkStartStage.Sound);

        Assert.That(_log.WithCode(NetworkStartTimeline.Code).Single().Message, Does.StartWith("PLAY-NET-START source=cache outcome=sound ask=-"));
    }

    [Test]
    public void AnotherPressEndsTheStartAsLeftAndAFailureAsFailed()
    {
        _timeline.Mark(Id, NetworkStartStage.Press);
        Step(10, NetworkStartStage.Ask);
        _timeline.Mark("yt:other", NetworkStartStage.Press);
        Step(10, NetworkStartStage.Ask, "yt:other");
        _timeline.Fail("yt:other");
        // Stages of a track that is not the one pressed last count for nothing.
        _timeline.Mark(Id, NetworkStartStage.Sound);

        Assert.That(_timeline.Recent.Select(s => s.Outcome), Is.EqualTo(new[] { "left", "failed" }));
        Assert.That(NetworkStartTimeline.Report(_timeline.Recent)[0], Is.EqualTo("PLAY-NET-START report starts=0 failed=1 of=2"));
    }

    [Test]
    public void AStageThatCameJustBeforeThePressBelongsToTheStart()
    {
        // The address prepared by the touch on the row; the press comes a moment later.
        _timeline.Mark(Id, NetworkStartStage.Ask);
        _clock.Advance(TimeSpan.FromMilliseconds(200));
        _timeline.Mark(Id, NetworkStartStage.Press);
        Step(1000, NetworkStartStage.Sound);

        var start = _timeline.Recent.Single();
        Assert.That(start.Offsets[NetworkStartStage.Ask], Is.Zero);
        Assert.That(start.Total, Is.EqualTo(1000));
    }

    [Test]
    public void ACancelledStartEndsAndTheNextPressOfTheSameTrackInheritsNothing()
    {
        _timeline.Press(Id);
        Step(100, NetworkStartStage.Ask);
        Step(100, NetworkStartStage.Address);
        _timeline.Abandon(Id);
        _clock.Advance(TimeSpan.FromSeconds(30));

        _timeline.Press(Id);
        Step(400, NetworkStartStage.Sound);

        Assert.That(_timeline.Recent.Select(s => s.Outcome), Is.EqualTo(new[] { "left", "sound" }));
        Assert.That(_timeline.Recent[1].Offsets.Keys, Is.EqualTo(new[] { NetworkStartStage.Sound }), "no stage of the cancelled start");
        Assert.That(_timeline.Recent[1].Total, Is.EqualTo(400));
    }

    [Test]
    public void APressAgainOfTheSameTrackIsAStartOfItsOwn()
    {
        _timeline.Press(Id);
        Step(100, NetworkStartStage.Ask);
        _clock.Advance(TimeSpan.FromSeconds(5));
        _timeline.Press(Id);
        Step(100, NetworkStartStage.Sound);

        Assert.That(_timeline.Recent.Select(s => (s.Outcome, s.Total)), Is.EqualTo(new[] { ("left", 100L), ("sound", 100L) }));
    }

    [Test]
    public void AStartIsMeasuredFromTheCommandOfTheOwner()
    {
        _clock.Advance(TimeSpan.FromSeconds(2));
        _timeline.Press(Id, TimeSpan.FromMilliseconds(300));
        Step(100, NetworkStartStage.Sound);

        Assert.That(_timeline.Recent.Single().Total, Is.EqualTo(400));
    }

    [Test]
    public void TheFirstBytesOfAPreviewBelongToItsStartAndTheBytesOfAnotherStreamDoNot()
    {
        const string preview = "YouTubeMusic:9RfVp-GhKfs";
        _timeline.Press(preview);
        Step(10, NetworkStartStage.Ask, preview);
        Step(500, NetworkStartStage.Address, preview);
        Step(50, NetworkStartStage.Bytes, "yt:next-of-the-queue");
        Step(150, NetworkStartStage.Bytes, preview);
        Step(100, NetworkStartStage.Sound, preview);

        Assert.That(_timeline.Recent.Single().Duration(NetworkStartStage.Bytes), Is.EqualTo(200));
    }

    [TestCase(50, 5)]
    [TestCase(95, 10)]
    [TestCase(100, 10)]
    [TestCase(10, 1)]
    public void ThePercentileIsTheNearestRank(double percent, long expected) =>
        Assert.That(NetworkStartTimeline.Percentile([7, 3, 10, 1, 9, 2, 8, 4, 6, 5], percent), Is.EqualTo(expected));

    [Test]
    public void APercentileOfOneValueIsThatValue() => Assert.That(NetworkStartTimeline.Percentile([1234], 95), Is.EqualTo(1234));

    [Test]
    public void TheReportGivesP50AndP95OfEachStageOverTheStartsThatSounded()
    {
        for (var i = 1; i <= 10; i++)
        {
            var id = "yt:track" + i;
            _timeline.Mark(id, NetworkStartStage.Press);
            Step(10 * i, NetworkStartStage.Ask, id);
            _timeline.From(id, i % 2 == 0 ? "fast" : "yt-dlp");
            Step(100 * i, NetworkStartStage.Address, id);
            Step(1000, NetworkStartStage.Sound, id);
        }

        _timeline.Mark("yt:failed", NetworkStartStage.Press);
        _timeline.Fail("yt:failed");

        var report = _timeline.Report();

        Assert.That(report, Is.EqualTo(new[]
        {
            "PLAY-NET-START report starts=10 failed=1 of=11 fast=5 yt-dlp=5",
            "PLAY-NET-START ask p50=50 p95=100 n=10",
            "PLAY-NET-START queue n=0",
            "PLAY-NET-START launch n=0",
            "PLAY-NET-START extract p50=500 p95=1000 n=10",
            "PLAY-NET-START bytes n=0",
            "PLAY-NET-START sound p50=1000 p95=1000 n=10",
            "PLAY-NET-START total p50=1660 p95=miss n=11",
        }));
    }

    [Test]
    public void OneTimeoutInTenStartsIsTheP95OfTheTimeToTheSoundAndItsStagesCount()
    {
        for (var i = 0; i < 9; i++)
        {
            var id = "yt:quick" + i;
            _timeline.Press(id);
            Step(10, NetworkStartStage.Ask, id);
            _timeline.From(id, "fast");
            Step(490, NetworkStartStage.Sound, id);
        }

        _timeline.Press("yt:slow");
        Step(10, NetworkStartStage.Ask, "yt:slow");
        Step(20, NetworkStartStage.Turn, "yt:slow");
        _clock.Advance(TimeSpan.FromSeconds(10));
        _timeline.Fail("yt:slow");

        var report = _timeline.Report();

        Assert.Multiple(() =>
        {
            Assert.That(report[0], Is.EqualTo("PLAY-NET-START report starts=9 failed=1 of=10 fast=9"));
            Assert.That(report[1], Is.EqualTo("PLAY-NET-START ask p50=10 p95=10 n=10"), "the stages of the failed start count");
            Assert.That(report[2], Is.EqualTo("PLAY-NET-START queue p50=20 p95=20 n=1"));
            Assert.That(report[^1], Is.EqualTo("PLAY-NET-START total p50=500 p95=miss n=10"), "no passing p95 with a timeout among ten");
        });
    }

    [Test]
    public void TheReportTakesTheLastStartsOnlyAndClearForgetsThem()
    {
        for (var i = 0; i < NetworkStartTimeline.Kept + 5; i++)
        {
            _timeline.Mark("yt:t" + i, NetworkStartStage.Press);
            Step(10, NetworkStartStage.Sound, "yt:t" + i);
        }

        Assert.That(_timeline.Recent, Has.Count.EqualTo(NetworkStartTimeline.Kept));
        _timeline.Clear();
        Assert.That(_timeline.Report()[0], Is.EqualTo("PLAY-NET-START report starts=0 failed=0 of=0"));
    }

    private void Step(int ms, NetworkStartStage stage, string id = Id)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(ms));
        _timeline.Mark(id, stage);
    }
}
