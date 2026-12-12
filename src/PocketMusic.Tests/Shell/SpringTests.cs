using PocketMusic.DesignSystem.Motion;

namespace PocketMusic.Tests.Shell;

public sealed class SpringTests
{
    [TestCase(0, 1, 0, 400)]
    [TestCase(.25, 1, 1.5, 400)]
    [TestCase(.8, 1, 0, 400)]
    [TestCase(.25, 0, 0, 300)]
    [TestCase(1, 0, -2, 300)]
    public void SettlesWithoutOvershootAtTheDeadline(double from, double target, double speed, int milliseconds)
    {
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var spring = new SpringEasing(from, target, speed, duration);
        var previous = from;
        for (int ms = 0; ms < milliseconds; ms += 5)
        {
            var current = spring.At(TimeSpan.FromMilliseconds(ms));
            Assert.That(current, Is.InRange(Math.Min(previous, target), Math.Max(previous, target)));
            previous = current;
        }
        Assert.That(previous, Is.EqualTo(target).Within(.025));
        Assert.That(spring.At(duration), Is.EqualTo(target));
        Assert.That(spring.At(duration * 2), Is.EqualTo(target));
    }

    [Test]
    public void ACancelledOpeningReturnsFromItsCurrentPosition()
    {
        var opening = new SpringEasing(0, 1, 0, TimeSpan.FromMilliseconds(400));
        var interrupted = opening.At(TimeSpan.FromMilliseconds(75));
        var returning = new SpringEasing(interrupted, 0, 0, TimeSpan.FromMilliseconds(300));
        Assert.That(returning.At(TimeSpan.Zero), Is.EqualTo(interrupted));
        Assert.That(returning.At(TimeSpan.FromMilliseconds(300)), Is.Zero);
    }
}
