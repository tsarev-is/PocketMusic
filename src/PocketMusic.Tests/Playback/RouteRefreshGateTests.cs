using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The notices of a change of the audio route: one reading, at a fixed delay after the first notice.
/// </summary>
public sealed class RouteRefreshGateTests
{
    // The monitor of the output as the service runs it: a notice schedules a reading unless one is scheduled.
    private sealed class Monitor
    {
        private readonly RouteRefreshGate _gate = new();
        private readonly FakeTimeProvider _clock;
        private readonly DateTimeOffset _start;

        internal Monitor(FakeTimeProvider clock)
        {
            _clock = clock;
            _start = clock.GetUtcNow();
        }

        internal List<TimeSpan> Readings { get; } = [];

        // Moves the clock a millisecond at a time, so a reading records the time it ran at.
        internal void Advance(int milliseconds)
        {
            for (var i = 0; i < milliseconds; i++)
                _clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        internal void Notice()
        {
            if (_gate.Notice())
                _clock.CreateTimer(_ =>
                {
                    _gate.Reading();
                    Readings.Add(_clock.GetUtcNow() - _start);
                }, null, RouteRefreshGate.Delay, Timeout.InfiniteTimeSpan);
        }
    }

    [Test]
    public void ABurstOfNoticesIsReadOnceWithin200MillisecondsOfTheFirst()
    {
        var clock = new FakeTimeProvider();
        var monitor = new Monitor(clock);
        monitor.Notice();
        monitor.Advance(75);
        monitor.Notice();
        monitor.Advance(60);
        monitor.Notice();
        monitor.Advance(65);
        Assert.That(monitor.Readings, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(150) }));
        Assert.That(monitor.Readings[0], Is.LessThan(TimeSpan.FromMilliseconds(200)));
    }

    [Test]
    public void ANoticeAfterTheReadingIsReadAgain()
    {
        var clock = new FakeTimeProvider();
        var monitor = new Monitor(clock);
        monitor.Notice();
        monitor.Advance(160);
        monitor.Notice();
        monitor.Advance(150);
        Assert.That(monitor.Readings, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(310) }));
    }

    [Test]
    public void ACancelledReadingIsScheduledAgainByTheNextNotice()
    {
        var gate = new RouteRefreshGate();
        Assert.That(gate.Notice(), Is.True);
        Assert.That(gate.Notice(), Is.False);
        gate.Cancel();
        Assert.That(gate.Notice(), Is.True);
    }
}
