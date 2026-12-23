using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;

namespace PocketMusic.Tests;

public sealed class DesignBehaviorTests
{
    internal sealed class Feedback : IHaptics
    {
        public List<Haptic> Events { get; } = [];
        public void Perform(Haptic feedback) => Events.Add(feedback);
    }

    internal sealed class Timeout(double seconds = 0) : IAccessibilityTimeouts
    {
        public TimeSpan Recommended(TimeSpan normal) => TimeSpan.FromSeconds(seconds);
    }

    internal sealed record UndoAction(Action Action) : IUndoableOperation { public void Undo() => Action(); }
    private sealed class Edge : IGestureExclusion { public bool Contains(double x, double y) => x < 24; }

    [Test]
    public void SnackbarDeadlineReplacementUndoAndDismissAreBoundToMessageIdentity()
    {
        var clock = new FakeTimeProvider();
        using var queue = new SnackbarQueue(clock, new Timeout());
        int hidden = 1, removed = 1;
        var hide = new SnackbarMessage("Скрыто", new UndoAction(() => hidden--));
        var remove = new SnackbarMessage("Перемещено в корзину", new UndoAction(() => removed--));
        var info = new SnackbarMessage("Сканирование завершено");
        queue.Show(hide); queue.Show(info);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(queue.Current, Is.SameAs(hide));
        queue.Show(remove);
        queue.Activate(hide);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(queue.Current, Is.SameAs(remove));
        queue.Activate(remove); queue.Activate(remove);
        Assert.That((hidden, removed), Is.EqualTo((1, 0)));
        Assert.That(queue.Current, Is.SameAs(info));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(queue.Current, Is.Null);
        queue.Show(hide);
        queue.Dismiss(hide);
        Assert.That(hidden, Is.EqualTo(1));
    }

    [Test]
    public void AnUndoableMessageWithAnOfferStaysLongerAndRunsOneOfTheTwo()
    {
        var clock = new FakeTimeProvider();
        using var queue = new SnackbarQueue(clock, new Timeout());
        int undone = 0, offered = 0;
        var message = new SnackbarMessage("Учтём", new UndoAction(() => undone++), "Исключить", () => offered++);
        queue.Show(message);
        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.That(queue.Current, Is.SameAs(message));
        queue.ActivateOffer(message);
        queue.ActivateOffer(message);
        Assert.That((undone, offered, queue.Current), Is.EqualTo((0, 1, (SnackbarMessage?)null)));

        queue.Show(message);
        queue.Activate(message);
        Assert.That((undone, offered), Is.EqualTo((1, 1)));
    }

    [Test]
    public void TheSameWordsAgainDoNotStandInLineBehindThemselves()
    {
        var clock = new FakeTimeProvider();
        using var queue = new SnackbarQueue(clock, new Timeout());
        for (var i = 0; i < 10; i++)
            queue.Show(new SnackbarMessage("Не получилось"));
        var other = new SnackbarMessage("Готово");
        queue.Show(other);
        queue.Show(new SnackbarMessage("Готово"));
        var action = new SnackbarMessage("Готово", ActionLabel: "Открыть", Action: () => { });
        queue.Show(action);

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(queue.Current, Is.SameAs(other));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(queue.Current, Is.SameAs(action), "a message with a button is never dropped");
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(queue.Current, Is.Null);
    }

    [Test]
    public void InterruptedInformationResumesBeforeWaitingMessages()
    {
        var clock = new FakeTimeProvider();
        using var queue = new SnackbarQueue(clock, new Timeout());
        var first = new SnackbarMessage("Сохранено");
        var second = new SnackbarMessage("Готово");
        var undo = new SnackbarMessage("Скрыто", new UndoAction(() => { }));
        queue.Show(first);
        clock.Advance(TimeSpan.FromSeconds(1));
        queue.Show(second);
        queue.Show(undo);
        Assert.That(queue.Current, Is.SameAs(undo));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(queue.Current, Is.SameAs(first));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(queue.Current, Is.SameAs(second));
    }

    [TestCase(0, 5)]
    [TestCase(60, 60)]
    public void AccessibleTimeoutProtectsUndoUntilDeadline(int timeout, int expected)
    {
        var clock = new FakeTimeProvider();
        using var queue = new SnackbarQueue(clock, new Timeout(timeout));
        var undo = new SnackbarMessage("Скрыто", new UndoAction(() => { }));
        var after = new SnackbarMessage("Готово");
        queue.Show(undo); queue.Show(after);
        clock.Advance(TimeSpan.FromSeconds(expected) - TimeSpan.FromMilliseconds(1));
        Assert.That(queue.Current, Is.SameAs(undo));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(queue.Current, Is.SameAs(after));
    }

    [Test]
    public void LongPressRequiresStationaryPointerAndOnlyFiresOnce()
    {
        var hold = new LongPressTracker(TimeSpan.FromMilliseconds(400));
        hold.Start(0, 0, TimeSpan.Zero); hold.Move(9, 0);
        Assert.That(hold.Poll(TimeSpan.FromMilliseconds(401)), Is.False);
        hold.Start(0, 0, TimeSpan.Zero); hold.Move(8, 0);
        Assert.That(hold.Poll(TimeSpan.FromMilliseconds(399)), Is.False);
        Assert.That(hold.Poll(TimeSpan.FromMilliseconds(400)), Is.True);
        Assert.That(hold.Poll(TimeSpan.FromSeconds(1)), Is.False);
    }

    [Test]
    public void SwipeLocksDirectionHonorsExclusionAndConfirmsOnlyOnce()
    {
        var swipe = new HorizontalSwipeTracker();
        swipe.Start(0, 0, 100, new Edge()); swipe.Move(50, 0);
        Assert.That(swipe.Release(), Is.False);
        swipe.Start(0, 0, 100); swipe.Move(10, 9); swipe.Move(50, 10);
        Assert.That(swipe.Release(), Is.False);
        swipe.Start(0, 0, 100); swipe.Move(-40, 0);
        Assert.That(swipe.Release(), Is.False);
        swipe.Start(0, 0, 100); swipe.Move(25, 10);
        Assert.That(swipe.Offset, Is.EqualTo(25));
        Assert.That(swipe.Move(35, 10), Is.True);
        Assert.That(swipe.Move(50, 10), Is.False);
        swipe.Cancel();
        Assert.That(swipe.Release(), Is.False);
        swipe.Start(0, 0, 100); swipe.Move(50, 0); swipe.Move(20, 0);
        Assert.That(swipe.Release(), Is.False);
    }

    [Test]
    public void ASwipeGoesOnlyToTheSidesTheRowHasAnActionFor()
    {
        var swipe = new HorizontalSwipeTracker();
        swipe.Start(200, 0, 100, toRight: false, toLeft: true); swipe.Move(240, 0);
        Assert.That(swipe.Release(), Is.False);
        swipe.Start(200, 0, 100, toLeft: true); swipe.Move(180, 0);
        Assert.That((swipe.Horizontal, swipe.Offset), Is.EqualTo((true, -20)));
        Assert.That(swipe.Move(165, 5), Is.True);
        swipe.Move(250, 0);
        Assert.That(swipe.Offset, Is.Zero, "the side does not change under the finger");
        Assert.That(swipe.Move(160, 0), Is.False, "one vibration a gesture");
        Assert.That(swipe.Release(), Is.True);
        swipe.Start(200, 0, 100, toLeft: true); swipe.Move(250, 0);
        Assert.That((swipe.Offset, swipe.Release()), Is.EqualTo((50, true)));
        swipe.Start(200, 0, 100, toLeft: true); swipe.Move(180, 0);
        Assert.That(swipe.Release(fling: true), Is.True, "a quick short swipe");
        swipe.Start(200, 0, 100, toLeft: true); swipe.Move(190, 0);
        Assert.That(swipe.Release(fling: true), Is.False, "a twitch");
        swipe.Start(0, 0, 100, new Edge(), toLeft: true); swipe.Move(-50, 0);
        Assert.That(swipe.Release(), Is.False);
    }

    [Test]
    public void SeekFineModeIsRelativeClampedAndCancelable()
    {
        var seek = new SeekGesture();
        seek.Start(50, 100, 100, 240);
        Assert.That(seek.Preview, Is.EqualTo(120));
        seek.Move(70, 52);
        Assert.That(seek.Preview, Is.EqualTo(132));
        Assert.That(seek.Move(-20, 100), Is.True);
        Assert.That(seek.Move(-30, 100), Is.False);
        seek.Cancel();
        Assert.That(seek.Release(), Is.Null);
        seek.Start(10, 0, 100, 240);
        Assert.That(seek.Release(), Is.EqualTo(24));
    }

    [Test]
    public void MotionTimingAndSpringConvergence()
    {
        Assert.That(new[] { Motion.Press, Motion.Short, Motion.Medium, Motion.Long, Motion.Extra }.Select(t => t.TotalMilliseconds),
            Is.EqualTo(new[] { 100, 180, 280, 400, 520 }));
        Assert.That(Motion.Exit / Motion.Medium, Is.EqualTo(.7).Within(.02));
        var spring = new Spring(160, 0);
        for (int i = 0; i < 36; i++) spring = spring.Step(0, 1d / 60);
        Assert.That(Math.Abs(spring.Position), Is.LessThan(.1));
        Assert.That(Spring.Complete(.3, 1500), Is.True);
        Assert.That(Spring.Complete(.6, -1500), Is.False);
        Assert.That(Spring.Complete(.49, 0), Is.False);
    }

    [TestCase(80, false)]
    [TestCase(600, true)]
    public async Task DelayedLoadingOnlyShowsWhileSlowResultIsPending(int latency, bool slow)
    {
        var clock = new FakeTimeProvider();
        var completion = new TaskCompletionSource<int>();
        List<bool> visibility = [];
        var loader = new DelayedLoading(clock);
        var task = loader.RunAsync(completion.Task, visibility.Add);
        clock.Advance(TimeSpan.FromMilliseconds(Math.Min(149, latency)));
        Assert.That(visibility, Is.Empty);
        if (slow)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(visibility, Is.EqualTo(new[] { true }));
            clock.Advance(TimeSpan.FromMilliseconds(latency - 150));
        }
        completion.SetResult(1);
        Assert.That(await task, Is.EqualTo(1));
        Assert.That(visibility, Is.EqualTo(slow ? new[] { true, false } : Array.Empty<bool>()));
    }

    [Test]
    public void MenuDropsEmptyGroupsAndPlacesDestructiveCommandsLast()
    {
        MenuAction Item(string name, bool applicable, bool destructive) => new(name, Icons.Info, () => null, applicable, destructive);
        var groups = ActionMenuSpec.Build([[Item("Удалить",true,true),Item("Играть",true,false)],
            [Item("Текст",false,false)],[Item("Сохранить",true,false)]]);
        Assert.That(groups.Select(g => g.Single().Label), Is.EqualTo(new[] { "Играть", "Сохранить", "Удалить" }));
    }
}
