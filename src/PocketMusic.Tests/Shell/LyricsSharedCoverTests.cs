using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using PocketMusic.Core.Lyrics;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using SkiaSharp;

namespace PocketMusic.Tests.Shell;

public sealed class LyricsSharedCoverTests
{
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task BackReturnsToTheFullCover(bool animations)
    {
        await using var shell = ShellHarness.Create();
        var app = (App)Application.Current!;
        app.Motion.Reduce(!animations);
        try
        {
            shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
            shell.StartAlbum();
            shell.OpenNowPlaying();
            ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
            var player = shell.Get<NowPlayingView>("NowPlaying");
            var overlay = shell.Get<Canvas>("CoverLayer");
            var layer = shell.Get<Grid>("LyricsLayer");
            layer.Children.Add(new Border { Background = Brushes.Lime, IsHitTestVisible = false });
            // The fake returns the lyrics synchronously. Inspect the opening frame before pumping the
            // dispatcher, which can run the completion timer too when the renderer is under load.
            shell.Get<Button>("LyricsButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(shell.NowPlaying.IsLyricsOpen, Is.True);
            Assert.That(overlay.Children.Count, Is.EqualTo(animations ? 1 : 0));
            Assert.That(player.CoverHost.Opacity, Is.EqualTo(animations ? 0 : 1));
            var cover = shell.Get<Artwork>("LyricsCover");
            Assert.That(cover.Opacity, Is.EqualTo(animations ? 0 : 1));
            shell.View.FinishTransitions();
            shell.Pump();
            using var frame = SKBitmap.Decode(DesignTestApp.Frame(shell.Window));
            Assert.That(frame.GetPixel(180, 400), Is.EqualTo(SKColors.Lime), "finishing the fade restores full opacity");
            Assert.That(overlay.Children, Is.Empty);
            Assert.That(cover.Bounds.Size, Is.EqualTo(new Size(56, 56)));
            Assert.That(cover.Opacity, Is.EqualTo(1));
            Assert.That(shell.BoundsInWindow(cover).Right, Is.LessThan(shell.BoundsInWindow(shell.Get<Control>("LyricsTitle")).Left));
            Assert.That(player.IsVisible, Is.False);
            Assert.That(shell.View.HandleBack(), Is.True);
            Assert.That(overlay.Children.Count, Is.EqualTo(animations ? 1 : 0));
            Assert.That(player.IsVisible, Is.True);
            Assert.That(player.CoverHost.Opacity, Is.EqualTo(animations ? 0 : 1));
            ShellHarness.RunUntil(() => !shell.Get<Control>("LyricsLayer").IsVisible);
            Assert.That(player.CoverHost.Opacity, Is.EqualTo(1));
            Assert.That(overlay.Children, Is.Empty);
            Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
        }
        finally { app.Motion.Reduce(false); }
    }
}
