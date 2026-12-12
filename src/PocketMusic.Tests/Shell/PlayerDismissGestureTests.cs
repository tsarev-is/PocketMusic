using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;

namespace PocketMusic.Tests.Shell;

public sealed class PlayerDismissGestureTests
{
    [AvaloniaTest]
    [TestCase("CoverHost", .40, 350, true)]
    [TestCase("NowPlayingMenuButton", .40, 350, true)]
    [TestCase("CoverHost", .25, 350, false)]
    [TestCase("CoverHost", .10, 350, false)]
    [TestCase("CoverHost", .08, 12, true)]
    [TestCase("CoverHost", .075, 20, true)] // 60 dp in 60 ms
    [TestCase("CoverHost", .08, 26, false)] // 64 dp in 78 ms
    [TestCase("CoverHost", .20, 350, false)]
    public async Task DownwardDragFollowsTheFingerAndSettlesOnRelease(string surface, double share, int milliseconds, bool closes)
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        ulong time = 0;
        view.CollapseSwipe.Timestamp = _ => time;
        var start = shell.BoundsInWindow(shell.Get<Control>(surface)).Center;
        var displacement = view.Bounds.Height * share;
        var tab = shell.Shell.SelectedTab;
        var queue = shell.Session.Queue;

        using var finger = shell.Window.TouchBegin(start);
        time += (ulong)milliseconds;
        shell.Window.TouchMove(finger, start + new Vector(0, 8));
        Assert.That(view.CollapseSwipe.Offset, Is.Zero, "direction is undecided in the first 16 dp");

        time += (ulong)milliseconds;
        var end = start + new Vector(0, displacement);
        shell.Window.TouchMove(finger, end);
        Assert.That(view.CollapseSwipe.Offset, Is.EqualTo(displacement).Within(.1));
        Assert.That(shell.Get<Control>("NowPlayingLayer").IsVisible, Is.True);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);

        time += (ulong)milliseconds;
        shell.Window.TouchEnd(finger, end);
        shell.Pump();

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.EqualTo(!closes));
        Assert.That(shell.Session.IsPlaying, Is.True);
        Assert.That(shell.View.Sheets.IsOpen, Is.False, "dragging the menu button does not activate it");
        if (closes)
        {
            Assert.That(shell.Get<Control>("MiniSlot").IsVisible, Is.True);
            ShellHarness.RunUntil(() => !shell.View.PlayerSheet!.Active);
            Assert.That(shell.Get<Control>("NowPlayingLayer").IsVisible, Is.False);
        }
        else
        {
            ShellHarness.RunUntil(() => !shell.View.PlayerSheet!.Active);
            Assert.That(view.CollapseSwipe.Offset, Is.Zero);
            Assert.That(shell.View.PlayerSheet!.SheetProgress, Is.EqualTo(1));
            Assert.That(shell.Shell.SelectedTab, Is.SameAs(tab));
            Assert.That(shell.Session.Queue, Is.SameAs(queue));
            Assert.That(shell.Playback.Calls, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task NavigationDuringADragReleasesThePointerWithoutAnotherSettle()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        var start = shell.BoundsInWindow(view.CoverHost).Center;
        using var finger = shell.Window.TouchBegin(start);
        shell.Window.TouchMove(finger, start + new Vector(0, 120));
        Assert.That(view.CollapseSwipe.Offset, Is.Positive);
        shell.Shell.CloseNowPlaying();
        Assert.That(view.CollapseSwipe.Offset, Is.Zero);
        var end = start + new Vector(0, 300);
        shell.Window.TouchMove(finger, end);
        Assert.That(view.CollapseSwipe.Offset, Is.Zero);
        Assert.That(shell.Get<Control>("NowPlayingLayer").Opacity, Is.EqualTo(1));
        shell.Window.TouchEnd(finger, end);
        ShellHarness.RunUntil(() => !shell.View.PlayerSheet!.Active);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.View.PlayerSheet!.SheetProgress, Is.Zero);
    }

    [AvaloniaTest]
    public async Task TouchCancellationSpringsBackWithoutClosing()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        var start = shell.BoundsInWindow(view.CoverHost).Center;
        using (var finger = shell.Window.TouchBegin(start))
        {
            shell.Window.TouchMove(finger, start + new Vector(0, view.Bounds.Height * .4));
            Assert.That(view.CollapseSwipe.Offset, Is.Positive);
        }
        ShellHarness.RunUntil(() => !shell.View.PlayerSheet!.Active);
        shell.Pump();
        Assert.That(view.CollapseSwipe.Offset, Is.Zero);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }

    [AvaloniaTest]
    public async Task HorizontalCoverSwipeAndSeekKeepNowPlayingOpen()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var view = shell.Get<NowPlayingView>("NowPlaying");
        var start = shell.BoundsInWindow(view.CoverHost).Center;
        using (var finger = shell.Window.TouchBegin(start))
        {
            var sideways = start - new Vector(35, 2);
            shell.Window.TouchMove(finger, sideways);
            // Once it belongs to the cover, a downward move cannot change the direction.
            var end = start + new Vector(-120, 85);
            shell.Window.TouchMove(finger, end);
            shell.Window.TouchEnd(finger, end);
        }
        Assert.That(shell.Playback.Calls, Does.Contain("Next"));
        Assert.That(view.CollapseSwipe.Offset, Is.Zero);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);

        var seek = shell.BoundsInWindow(shell.Get<Control>("NowPlayingSeek"));
        start = new Point(seek.Center.X, seek.Y + 16);
        using (var finger = shell.Window.TouchBegin(start))
        {
            var end = start + new Vector(45, 80);
            shell.Window.TouchMove(finger, end);
            shell.Window.TouchEnd(finger, end);
        }
        Assert.That(view.CollapseSwipe.Offset, Is.Zero);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
        Assert.That(shell.Playback.Calls.Any(call => call.StartsWith("Seek", StringComparison.Ordinal)), Is.True);
    }

    [AvaloniaTest]
    [TestCase("About", false)]
    [TestCase("QueueButton", true)]
    [TestCase("TimerButton", true)]
    [TestCase("NowPlayingMenuButton", false)]
    public async Task PlayerSheetsDismissFromTheHandleOrBodyAtTheTop(string button, bool handle)
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        if (button == "About")
        {
            ((ITrackDetailsPresenter)shell.NowPlaying).Show(1);
            ShellHarness.PumpUntil(() => shell.View.Sheets.Current is not null);
        }
        else
        {
            shell.Click(button);
        }

        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        shell.Pump();
        var sheet = shell.View.Sheets.Current!;
        sheet.Body.Offset = default;
        var bounds = shell.BoundsInWindow(handle ? sheet : sheet.Body);
        var start = new Point(bounds.Center.X, bounds.Y + (handle ? 9 : 12));
        var end = start + new Vector(0, sheet.Bounds.Height * .4);
        ulong time = 0;
        sheet.Swipe.Timestamp = _ => time;

        using var finger = shell.Window.TouchBegin(start);
        shell.Window.TouchMove(finger, start + new Vector(0, 8));
        time += 350;
        shell.Window.TouchMove(finger, end);
        Assert.That(sheet.Swipe.Offset, Is.EqualTo(end.Y - start.Y).Within(.1));
        Assert.That(shell.View.Sheets.IsOpen, Is.True);
        shell.Window.TouchEnd(finger, end);
        shell.Pump();

        Assert.That(shell.View.Sheets.IsOpen, Is.False);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReducedMotionOnlyFollowsThePointerForQueueSheets(bool queueSheet)
    {
        await using var shell = ShellHarness.Create();
        var app = (App)Application.Current!;
        app.Motion.Reduce(true);
        try
        {
            shell.StartAlbum();
            shell.OpenNowPlaying();
            var view = shell.Get<NowPlayingView>("NowPlaying");
            BottomSheet? sheet = null;
            if (queueSheet)
            {
                shell.Click("QueueButton");
                sheet = shell.View.Sheets.Current!;
                ShellHarness.Wait(TimeSpan.FromMilliseconds(150));
            }

            double Offset() => sheet?.Swipe.Offset ?? view.CollapseSwipe.Offset;
            double? offsetAtClose = null;
            if (sheet is not null)
            {
                shell.View.Sheets.Closed += closed =>
                {
                    if (ReferenceEquals(closed, sheet)) offsetAtClose = Offset();
                };
            }
            else
            {
                shell.Shell.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(shell.Shell.IsNowPlayingOpen) && !shell.Shell.IsNowPlayingOpen)
                        offsetAtClose = Offset();
                };
            }

            var bounds = shell.BoundsInWindow((Control?)sheet ?? view.CoverHost);
            var height = sheet?.Bounds.Height ?? view.Bounds.Height;
            var start = new Point(bounds.Center.X, sheet is null ? bounds.Center.Y : bounds.Y + 9);
            var end = start + new Vector(0, height * .4);
            using var finger = shell.Window.TouchBegin(start);
            shell.Window.TouchMove(finger, end);
            var offset = Offset();
            Assert.That(offset, Is.Positive);
            if (sheet is null)
            {
                Assert.That(shell.View.PlayerSheet!.Active, Is.False);
                Assert.That(shell.Get<Control>("NowPlayingLayer").RenderTransform?.Value ?? Matrix.Identity, Is.EqualTo(Matrix.Identity));
            }

            shell.Window.TouchEnd(finger, end);

            // The headless input helper can pump the fade timer before it returns.
            Assert.That(offsetAtClose, Is.EqualTo(offset));
            Assert.That(shell.View.Sheets.IsOpen, Is.False);
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.EqualTo(queueSheet));
            ShellHarness.Wait(TimeSpan.FromMilliseconds(160));
            Assert.That(Offset(), Is.Zero);
        }
        finally
        {
            app.Motion.Reduce(false);
        }
    }

    [AvaloniaTest]
    public async Task AScrolledQueueScrollsUpWithoutDismissing()
    {
        await using var shell = ShellHarness.Create(tracks: 40);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        shell.Click("QueueButton");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        shell.Pump();
        var sheet = shell.View.Sheets.Current!;
        sheet.Body.Offset = new Vector(0, 300);
        shell.Pump();
        var before = sheet.Body.Offset.Y;
        Assert.That(before, Is.GreaterThan(150));
        var start = shell.BoundsInWindow(sheet.Body).Center;

        using var finger = shell.Window.TouchBegin(start);
        shell.Window.TouchMove(finger, start + new Vector(0, 30));
        shell.Window.TouchMove(finger, start + new Vector(0, 85));
        shell.Window.TouchEnd(finger, start + new Vector(0, 85));
        shell.Pump();

        Assert.That(sheet.Body.Offset.Y, Is.LessThan(before));
        Assert.That(sheet.Swipe.Offset, Is.Zero);
        Assert.That(shell.View.Sheets.Current, Is.SameAs(sheet));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }
}
