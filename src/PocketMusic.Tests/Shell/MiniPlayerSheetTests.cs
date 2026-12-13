using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using SkiaSharp;

namespace PocketMusic.Tests.Shell;

public sealed class MiniPlayerSheetTests
{
    [AvaloniaTest]
    [TestCase(200, 0, false)]
    [TestCase(200, 1200, true)]
    [TestCase(160, 1500, true)]
    [TestCase(160, 1000, true)]
    [TestCase(240, 0, true)]
    [TestCase(400, -2000, false)]
    [TestCase(400, -1000, false)]
    [TestCase(400, -900, true)]
    public async Task UpwardReleaseUsesDistanceOrSpeed(int travel, int speed, bool opens)
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        ulong time = 0;
        mini.ExpandSwipe.Timestamp = _ => time;
        var start = shell.BoundsInWindow(mini.OpenButton).Center;
        var end = start - new Vector(0, travel);
        using var finger = shell.Window.TouchBegin(start);
        // A 100 ms velocity window, including a stationary hold when the speed is zero.
        time = 400;
        shell.Window.TouchMove(finger, end + new Vector(0, speed / 10));
        time = 500;
        shell.Window.TouchMove(finger, end);
        var sheet = shell.View.PlayerSheet!;
        Assert.That(sheet.SheetProgress, Is.EqualTo(travel / shell.BoundsInWindow(mini).Top).Within(.001));
        shell.Window.TouchEnd(finger, end);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.EqualTo(opens));
        Assert.That(sheet.Duration.TotalMilliseconds, Is.EqualTo(opens ? 400 : 300));
        shell.View.FinishTransitions();
        Assert.That(sheet.SheetProgress, Is.EqualTo(opens ? 1 : 0));
        Assert.That(shell.Playback.Calls, Is.Empty);
        Assert.That(shell.Find<Artwork>("SharedCover"), Is.Null);
    }

    [AvaloniaTest]
    [TestCase(-8, -1, -110, -350, true, false)]
    [TestCase(-8, -8, -110, -350, false, false)]
    [TestCase(-4, -8, -110, -350, false, true)]
    public async Task FirstAxisWins(int dx, int dy, int x, int y, bool skips, bool opens)
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        var start = shell.BoundsInWindow(mini.OpenButton).Center;
        using var finger = shell.Window.TouchBegin(start);
        shell.Window.TouchMove(finger, start + new Vector(dx, dy));
        Assert.That(shell.View.PlayerSheet!.Active, Is.EqualTo(opens));
        var end = start + new Vector(x, y);
        shell.Window.TouchMove(finger, end);
        shell.Window.TouchEnd(finger, end);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.EqualTo(opens));
        Assert.That(shell.Playback.Calls.Contains("Next"), Is.EqualTo(skips));
    }

    [AvaloniaTest]
    [TestCase(0, -400)]
    [TestCase(100, 0)]
    public async Task EdgeBelongsToTheSystem(int x, int y)
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.View.GestureInsets = new EdgeInsets();
        var start = new Point(10, shell.BoundsInWindow(shell.Get<Control>("MiniPlayer")).Center.Y);
        using var finger = shell.Window.TouchBegin(start);
        var end = start + new Vector(x, y);
        shell.Window.TouchMove(finger, end);
        Assert.That(shell.View.PlayerSheet!.Active, Is.False);
        shell.Window.TouchEnd(finger, end);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
    }

    private sealed class EdgeInsets : ISystemGestureInsets
    {
        public GestureInsets Current => new(24, 0, 24, 0);
        public event EventHandler? Changed { add { } remove { } }
    }

    [AvaloniaTest]
    public async Task CoverFollowsAnArcAndCancellationRestoresBothEndpoints()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        var player = shell.Get<NowPlayingView>("NowPlaying");
        var sheet = shell.View.PlayerSheet!;
        var start = shell.BoundsInWindow(mini.OpenButton).Center;
        var travel = shell.BoundsInWindow(mini).Top;
        var first = shell.BoundsInWindow(mini.Cover);
        var layer = shell.Get<Control>("NowPlayingLayer");
        var tabs = shell.Get<Control>("TabBar");
        var queue = shell.Session.Queue;
        var tab = shell.Shell.SelectedTab;
        using (var finger = shell.Window.TouchBegin(start))
        {
            shell.Window.TouchMove(finger, start - new Vector(0, 10));
            shell.Window.TouchMove(finger, start);
            shell.Pump();
            var shared = shell.Get<Artwork>("SharedCover");
            Rect Frame() => new(shared.TranslatePoint(default, shell.Window)!.Value,
                shared.TranslatePoint(new Point(shared.Bounds.Width, shared.Bounds.Height), shell.Window)!.Value);
            Assert.That(Frame(), Is.EqualTo(first));
            Assert.That(shared.CornerRadius.TopLeft * first.Width / shared.Bounds.Width, Is.EqualTo(6).Within(.01));
            Assert.That(sheet.SheetProgress, Is.Zero);
            Assert.That(mini.Cover.Opacity, Is.Zero);
            Assert.That(player.CoverHost.Opacity, Is.Zero);
            Assert.That(shell.Get<Canvas>("CoverLayer").Children, Has.Count.EqualTo(1));
            shell.Window.TouchMove(finger, start - new Vector(0, travel / 2));
            var half = Frame();
            Assert.That(sheet.SheetProgress, Is.EqualTo(.5));
            Assert.That(half.Width, Is.EqualTo(178).Within(.01));
            Assert.That(shared.CornerRadius.TopLeft * half.Width / shared.Bounds.Width, Is.EqualTo(11).Within(.01));
            Assert.That(layer.Opacity, Is.EqualTo(.5));
            Assert.That(((TranslateTransform)layer.RenderTransform!).Y, Is.EqualTo(travel / 2));
            Assert.That(((TranslateTransform)tabs.RenderTransform!).Y, Is.EqualTo(tabs.Bounds.Height / 2));
            var rows = player.CascadeRows.Select(p => ((TranslateTransform)p.Row.RenderTransform!).Y);
            Assert.That(rows, Is.Ordered.Ascending);
            shell.Window.TouchMove(finger, start - new Vector(0, travel));
            Assert.That(sheet.SheetProgress, Is.EqualTo(1));
            var last = shell.BoundsInWindow(player.Cover);
            Assert.That(Frame(), Is.EqualTo(last));
            Assert.That(shared.CornerRadius.TopLeft, Is.EqualTo(16));
            Assert.That(half.Y, Is.LessThan((first.Y + last.Y) / 2));
        }
        ShellHarness.RunUntil(() => !sheet.Active);
        Assert.That(sheet.SheetProgress, Is.Zero);
        Assert.That(shell.Find<Artwork>("SharedCover"), Is.Null);
        Assert.That(mini.Cover.Opacity, Is.EqualTo(1));
        Assert.That(player.CoverHost.Opacity, Is.EqualTo(1));
        Assert.That(layer.IsVisible, Is.False);
        Assert.That(shell.Session.Queue, Is.SameAs(queue));
        Assert.That(shell.Shell.SelectedTab, Is.SameAs(tab));
        Assert.That(shell.Playback.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task SecondDragRendersThePlayerAtHalfTravelAfterACompletedClose()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.OpenNowPlaying();
        var layer = shell.Get<Grid>("NowPlayingLayer");
        var marker = new Border { Background = Brushes.Lime, IsHitTestVisible = false };
        layer.Children.Add(marker);
        shell.Pump();
        shell.Shell.CloseNowPlaying();
        ShellHarness.RunUntil(() => !shell.View.PlayerSheet!.Active);
        shell.Pump();
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        var start = shell.BoundsInWindow(mini.OpenButton).Center;
        var half = shell.BoundsInWindow(mini).Top / 2;
        using var finger = shell.Window.TouchBegin(start);
        shell.Window.TouchMove(finger, start - new Vector(0, half));
        shell.Pump();
        // Change just the marker to measure the layer's contribution over the player content.
        using var green = SKBitmap.Decode(DesignTestApp.Frame(shell.Window));
        marker.Background = Brushes.Red;
        shell.Pump();
        using var red = SKBitmap.Decode(DesignTestApp.Frame(shell.Window));
        // Sample away from the flying cover, just above and below the moving edge.
        const int x = 320;
        var y = (int)half;
        Assert.That(red.GetPixel(x, y - 4), Is.EqualTo(green.GetPixel(x, y - 4)));
        var first = green.GetPixel(x, y + 4);
        var second = red.GetPixel(x, y + 4);
        Assert.That(second.Red - first.Red, Is.EqualTo(127.5).Within(2), $"{first} to {second}");
        Assert.That(first.Green - second.Green, Is.EqualTo(127.5).Within(2));
    }

    [AvaloniaTest]
    public async Task AutomaticTrackChangeKeepsTheOriginalImageUntilLanding()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Catalogue.WithArtwork = true;
        shell.StartAlbum();
        var mini = shell.Get<MiniPlayerView>("MiniPlayer");
        var start = shell.BoundsInWindow(mini.OpenButton).Center;
        var end = start - new Vector(0, 400);
        var original = shell.Session.Cover!;
        using var finger = shell.Window.TouchBegin(start);
        shell.Window.TouchMove(finger, end);
        shell.Playback.Engine.Next();
        ShellHarness.RunUntil(() => shell.Session.Cover != original);
        ShellHarness.Wait(PlaybackSession.CoverReleaseDelay + TimeSpan.FromMilliseconds(100));
        Assert.That(shell.Get<Artwork>("SharedCover").Source, Is.SameAs(original));
        Assert.That(original.IsReleased, Is.False);
        shell.Window.TouchEnd(finger, end);
        shell.View.FinishTransitions();
        Assert.That(original.IsReleased, Is.True);
        Assert.That(mini.Cover.Source, Is.SameAs(shell.Session.Cover));
        Assert.That(shell.Get<Artwork>("NowPlayingCover").Source, Is.SameAs(shell.Session.Cover));
    }

    [AvaloniaTest]
    public async Task ReducedMotionWaitsForReleaseAndFadesWithoutMoving()
    {
        await using var shell = ShellHarness.Create();
        var app = (App)Application.Current!;
        app.Motion.Reduce(true);
        try
        {
            shell.StartAlbum();
            var mini = shell.Get<MiniPlayerView>("MiniPlayer");
            var start = shell.BoundsInWindow(mini.OpenButton).Center;
            var sheet = shell.View.PlayerSheet!;
            using var finger = shell.Window.TouchBegin(start);
            var end = start - new Vector(0, 400);
            shell.Window.TouchMove(finger, end);
            Assert.That(sheet.SheetProgress, Is.Zero);
            Assert.That(shell.Get<Control>("NowPlayingLayer").IsVisible, Is.False);
            shell.Window.TouchEnd(finger, end);
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
            Assert.That(sheet.Duration.TotalMilliseconds, Is.EqualTo(120));
            Assert.That(shell.Find<Artwork>("SharedCover"), Is.Null);
            Assert.That(shell.Get<Control>("RoundButtons").RenderTransform, Is.Null);
        }
        finally { app.Motion.Reduce(false); }
    }

    [AvaloniaTest]
    public async Task ScreenReaderCanInvokeBothActions()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var open = ControlAutomationPeer.CreatePeerForElement(shell.Get<MiniPlayerView>("MiniPlayer").OpenButton);
        Assert.That(ActionMarker.LabelOf(open.GetAutomationId()), Is.EqualTo("Развернуть"));
        ((IInvokeProvider)open).Invoke();
        shell.Pump();
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
        shell.View.FinishTransitions();
        var collapse = ControlAutomationPeer.CreatePeerForElement(shell.Get<Button>("CollapseButton"));
        Assert.That(ActionMarker.LabelOf(collapse.GetAutomationId()), Is.EqualTo("Свернуть"));
        ((IInvokeProvider)collapse).Invoke();
        shell.Pump();
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
    }
}
