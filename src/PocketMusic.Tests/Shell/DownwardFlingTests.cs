using PocketMusic.Core.Presentation;

namespace PocketMusic.Tests.Shell;

public sealed class DownwardFlingTests
{
    [TestCase(40)]
    [TestCase(80)]
    public void ShortFlingIsRecognizedEvenWithFewDeliveredMoves(int durationMs)
    {
        var gesture = new DownwardFling();
        gesture.Start(10_000, 0);
        gesture.Add(10_000 + (ulong)durationMs / 2, 32);
        gesture.Add(10_000 + (ulong)durationMs, 64);
        Assert.That(gesture.IsFling, Is.True);
    }

    [Test]
    public void SlowDragWithTwoCloselySpacedFinalMovesIsNotAFling()
    {
        var gesture = new DownwardFling();
        gesture.Start(10_000, 0);
        gesture.Add(10_900, 69);
        gesture.Add(10_998, 76);
        gesture.Add(11_000, 80);
        Assert.That(gesture.IsFling, Is.False);
    }

    [Test]
    public void WaitingAtTheEndOfAFastMoveDiscardsItsVelocity()
    {
        var gesture = new DownwardFling();
        gesture.Start(10_000, 0);
        gesture.Add(10_040, 64);
        gesture.Add(10_160, 64);
        Assert.That(gesture.IsFling, Is.False);
    }
}
