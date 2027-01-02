using PocketMusic.Core.Presentation;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using SkiaSharp;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Downloads;

namespace PocketMusic.Tests;

public sealed class DesignHostTests
{
    private static Point Center(Control target, Window window) =>
        target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;

    [AvaloniaTest]
    public void ModalSheetConstrainsHeightFocusAndAccessibilityThenReturnsToInvoker()
    {
        var invoker = Ui.IconButton(Icons.MoreVert, "Ещё", () => { });
        var host = new SheetHost { Page = invoker };
        var body = new StackPanel();
        for (int i = 0; i < 30; i++) body.Children.Add(Ui.Button("Играть", () => { }));
        var heading = Ui.Text("Действия", "Headline");
        var footer = Ui.Button("Создать", () => { }, "primary");
        var sheet = new BottomSheet(heading, body, footer);
        var window = DesignTestApp.Show(host);
        try
        {
            invoker.Focus();
            host.Show(sheet, invoker); window.UpdateLayout();
            Assert.That(sheet.Bounds.Height, Is.EqualTo(720));
            Assert.That(sheet.CornerRadius, Is.EqualTo(new CornerRadius(24, 24, 0, 0)));
            Assert.That(heading.IsFocused, Is.True);
            Assert.That(invoker.IsEffectivelyEnabled, Is.True);
            Assert.That(invoker.Opacity, Is.EqualTo(1));
            Assert.That(ControlAutomationPeer.CreatePeerForElement(host).GetChildren(), Is.EqualTo(new[] { ControlAutomationPeer.CreatePeerForElement(sheet) }));
            host.BottomInset = 140; window.UpdateLayout();
            Assert.That(Center(footer, window).Y, Is.LessThan(660));
            // The surface of the sheet reaches the bottom edge (no band of the shade under it); the inset is its padding.
            Assert.That(sheet.Margin.Bottom, Is.Zero);
            Assert.That(sheet.TranslatePoint(new Point(0, sheet.Bounds.Height), window)!.Value.Y, Is.EqualTo(window.Bounds.Height).Within(0.5));
            sheet.Body.Offset = new Vector(0, 200); window.UpdateLayout();
            var point = Center(sheet.Body, window);
            window.MouseDown(point, MouseButton.Left); window.MouseMove(point + new Vector(0, 80));
            window.MouseUp(point + new Vector(0, 80), MouseButton.Left);
            Assert.That(host.IsOpen, Is.True);
            DesignControlTests.Tap(window, new(10, 10));
            Assert.That((host.IsOpen, invoker.IsFocused), Is.EqualTo((false, true)));
            Assert.That(host.TryCloseTop(), Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void MenuChoiceClosesSheetAndExposesExactlyOneUndoAboveSlots(int corner)
    {
        var clock = new FakeTimeProvider();
        using var messages = new SnackbarQueue(clock, new DesignBehaviorTests.Timeout());
        var snack = new SnackbarHost(messages);
        var host = new SheetHost { Page = new Grid { Children = { snack } } };
        var window = DesignTestApp.Show(host, ThemeVariant.Light);
        try
        {
            int removed = 0;
            var sheet = ActionMenu.Create("Название", "Исполнитель", null, [[new("В корзину",Icons.Delete,() =>
            {
                removed++;
                return new("Перемещено в корзину",new DesignBehaviorTests.UndoAction(() => removed--));
            },IsDestructive:true)]], host, messages);
            host.Show(sheet); window.UpdateLayout();
            var row = sheet.Body.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "В корзину");
            Assert.That(row.Bounds.Height, Is.EqualTo(56));
            Assert.That(((ISolidColorBrush)row.Foreground!).Color, Is.EqualTo(Color.Parse("#B91C1C")));
            DesignControlTests.TapRowCorner(window, row, corner);
            Assert.That((removed, host.IsOpen, snack.IsVisible), Is.EqualTo((1, false, true)));
            snack.SetSlot(56, 64); window.UpdateLayout();
            Assert.That(snack.Bounds.Bottom, Is.EqualTo(800 - 56 - 64 - 8));
            snack.SetSlot(56); window.UpdateLayout();
            Assert.That(snack.Bounds.Bottom, Is.EqualTo(800 - 56 - 8));
            Assert.That(AutomationProperties.GetLiveSetting(snack), Is.EqualTo(AutomationLiveSetting.Polite));
            var undo = snack.GetVisualDescendants().OfType<Button>().Single();
            DesignControlTests.Tap(window, Center(undo, window));
            Assert.That((removed, snack.IsVisible), Is.EqualTo((0, false)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void CandidateSheetChoosesFromEveryCorner(int corner)
    {
        var host = new SheetHost();
        var window = DesignTestApp.Show(host);
        try
        {
            var candidate = new DownloadCandidate("candidate", "Трек", null, null, "YouTube", null);
            DownloadCandidate? chosen = null;
            var sheet = CandidateSheet.Create(host, "Варианты", [candidate], null, item =>
            {
                chosen = item;
                return Task.CompletedTask;
            }, () => throw new AssertionException("Candidate tap rejected the choices"));
            host.Show(sheet);
            window.UpdateLayout();
            var row = sheet.Body.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("row"));
            DesignControlTests.TapRowCorner(window, row, corner);
            Assert.That(chosen, Is.SameAs(candidate));
            Assert.That(host.IsOpen, Is.False);
        }
        finally { window.Close(); }
    }

    private static byte[] Png()
    {
        using var bitmap = new SKBitmap(32, 16);
        bitmap.Erase(SKColors.Red);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Test]
    public async Task BlurProducesDeterministicThumbnailsAndEvictsLeastRecentlyUsed()
    {
        var png = Png();
        int reads = 0;
        Stream Open() { reads++; return new MemoryStream(png, false); }
        using var cache = new BackgroundCache();
        var original = await cache.LoadAsync("first", Open);
        using var decoded = SKBitmap.Decode(original.Png);
        Assert.That((decoded.Width, decoded.Height), Is.EqualTo((96, 96)));
        for (int i = 1; i <= 31; i++) await cache.LoadAsync(i.ToString(), Open);
        Assert.That((await cache.LoadAsync("first", Open)).Png, Is.EqualTo(original.Png));
        await cache.LoadAsync("32", Open);
        Assert.That(reads, Is.EqualTo(33));
        await cache.LoadAsync("1", Open);
        Assert.That(reads, Is.EqualTo(34));
        cache.Clear();
        Assert.That((await cache.LoadAsync("first", Open)).Png, Is.EqualTo(original.Png));
        Assert.That(reads, Is.EqualTo(35));
    }

    [AvaloniaTest]
    public async Task ArtworkAndBackgroundReserveTheirSpace()
    {
        var cover = new Artwork();
        var backdrop = new ArtworkBackground { Height = 120 };
        var window = DesignTestApp.Show(new StackPanel { Children = { cover, backdrop } });
        var png = Png();
        using var cache = new BackgroundCache();
        try
        {
            Assert.That(cover.Placeholder.IsVisible, Is.True);
            Assert.That(cover.CornerRadius, Is.EqualTo(new CornerRadius(6)));
            var first = (cover.Bounds, backdrop.Bounds);
            using var image = new Bitmap(new MemoryStream(png));
            cover.Source = image;
            await backdrop.SetAsync("Kid A", "id", () => new MemoryStream(png), cache);
            Assert.That(cover.Placeholder.IsVisible, Is.False);
            window.UpdateLayout();
            Assert.That((cover.Bounds, backdrop.Bounds), Is.EqualTo(first));
            foreach (Func<Stream> unreadable in new Func<Stream>[]
                     { () => new MemoryStream([1, 2, 3]), () => throw new IOException("Artwork unavailable.") })
            {
                await backdrop.SetAsync("In Rainbows", "broken", unreadable, cache);
                var layer = (Border)backdrop.Children[^1];
                var gradient = (LinearGradientBrush)layer.Background!;
                Assert.That(gradient.GradientStops[0].Color.ToUInt32(), Is.EqualTo(0xff000000 | ArtworkScrim.AlbumColor("In Rainbows").Packed));
                Assert.That(layer.Child, Is.Null);
            }
            await backdrop.SetAsync("Kid A", null, null, cache);
            Assert.That(backdrop.GetVisualDescendants().OfType<Border>().Any(b => b.Background is LinearGradientBrush), Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void CardsAndShelfPeekSnapAndAdaptToItemCount()
    {
        var clock = new FakeTimeProvider();
        var albums = Enumerable.Range(0, 8).Select(i => new AlbumCard("In Rainbows", "Radiohead", clock.GetUtcNow().AddDays(-i * 7), clock)).ToArray();
        var shelf = new Shelf("Альбомы", albums);
        var artist = new ArtistCard("Земфира");
        var tile = new ContinueTile("Очень длинное название альбома");
        var window = DesignTestApp.Show(new StackPanel { Children = { shelf, artist, tile } });
        try
        {
            Assert.That(albums[0].Cover.Bounds.Width, Is.EqualTo(144));
            var left = albums[2].TranslatePoint(default, window)!.Value.X;
            Assert.That(360 - left, Is.InRange(1, 143));
            var artistFace = artist.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
            Assert.That(((ISolidColorBrush)artistFace.Background!).Color.A, Is.Zero);
            Assert.That(artist.Picture.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForArtist("Земфира")));
            Assert.That(artist.GetVisualDescendants().OfType<Border>().Any(b => b.Width == 120), Is.True);
            Assert.That(tile.Bounds.Height, Is.EqualTo(56));
            Assert.That(tile.GetVisualDescendants().OfType<TextBlock>().Any(t => t.MaxLines == 2), Is.True);
            var scroller = shelf.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.That(scroller.Bounds.Width, Is.EqualTo(360));
            Assert.That(scroller.HorizontalSnapPointsType, Is.EqualTo(Avalonia.Controls.Primitives.SnapPointsType.Mandatory));
            scroller.Offset = new Vector(78, 0);
            scroller.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ScrollContentPresenter>().Single()
                .RaiseEvent(new ScrollGestureEndedEventArgs(1));
            Assert.That(scroller.Offset.X % 156, Is.Zero);
            var end = scroller.Extent.Width - scroller.Viewport.Width;
            Assert.That(end % 156, Is.Not.Zero, "the end is not the edge of a card");
            scroller.Offset = new Vector(end, 0);
            scroller.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ScrollContentPresenter>().Single()
                .RaiseEvent(new ScrollGestureEndedEventArgs(2));
            Assert.That(scroller.Offset.X, Is.EqualTo(end), "the last card stays whole");
            shelf.SetItems([albums[0]]); window.UpdateLayout();
            Assert.That(albums[0].Bounds.Width, Is.EqualTo(328));
            var title = albums[0].GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "In Rainbows");
            Assert.That(title.TranslatePoint(default, window)!.Value.X, Is.GreaterThanOrEqualTo(16 + 144 + 12));
            Assert.That(title.Bounds.Width, Is.EqualTo(328 - 144 - 12));
            shelf.SetItems(albums); window.UpdateLayout();
            Assert.That(albums[0].Bounds.Width, Is.EqualTo(144));
            shelf.SetItems([new ContinueTile("Альбом")]); window.UpdateLayout();
            Assert.That(((StackPanel)scroller.Content!).Children[0].Bounds.Width, Is.EqualTo(328));
            shelf.SetItems([]); Assert.That(shelf.IsVisible, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ArtistWithoutPhotoShowsTheArtistPictureInACircle()
    {
        foreach (var list in new[] { false, true })
        {
            var card = new ArtistCard("Земфира", list: list);
            var window = DesignTestApp.Show(card);
            try
            {
                var side = list ? 56 : 120;
                Assert.That(card.Picture.Bounds.Size, Is.EqualTo(new Size(side, side)));
                Assert.That(card.Picture.CornerRadius, Is.EqualTo(new CornerRadius(side / 2.0)));
                Assert.That(card.Picture.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForArtist("Земфира")));
                Shell.ShellHarness.PumpUntil(() => card.Picture.FallbackSource is not null);
                Assert.That(card.Picture.FallbackSource, Is.Not.Null);
                Assert.That(card.Picture.Placeholder.IsVisible, Is.False, "the picture replaces the initial");
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaTest]
    public void HeroArtworkAndSheetAreTheRaisedSurfaces()
    {
        var hero = new Artwork(ArtworkSize.NowPlaying);
        var album = new Artwork(ArtworkSize.AlbumCard);
        var window = DesignTestApp.Show(new StackPanel { Background = Brushes.White, Children = { hero, album } });
        try
        {
            Assert.That(hero.Bounds.Size, Is.EqualTo(new Size(312, 312)));
            Assert.That(hero.BoxShadow.Count, Is.EqualTo(1));
            var sample = hero.TranslatePoint(new Point(-3, hero.Bounds.Height / 2), window)!.Value;
            using var shadow = SKBitmap.Decode(DesignTestApp.Frame(window));
            hero.BoxShadow = default;
            using var flat = SKBitmap.Decode(DesignTestApp.Frame(window));
            var plain = flat.GetPixel((int)sample.X, (int)sample.Y);
            Assert.That(plain, Is.EqualTo(SKColors.White));
            Assert.That(shadow.GetPixel((int)sample.X, (int)sample.Y).Red, Is.LessThan(plain.Red));
            Assert.That(album.BoxShadow.Count, Is.Zero);
            Assert.That(new BottomSheet(Ui.Text("Название"), new Border()).BoxShadow.Count, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task LongPressOpensOnlyMenuAndInterruptedDragDoesNotQueue()
    {
        var feedback = new DesignBehaviorTests.Feedback();
        var row = new TrackRow { Haptics = feedback };
        int menu = 0, queue = 0, plays = 0;
        row.MenuRequested += () => menu++;
        row.PlayRequested += () => plays++;
        row.QueueAtEndRequested += () => queue++;
        var window = DesignTestApp.Show(new StackPanel { Children = { row } });
        try
        {
            window.MouseDown(new(60, 30), MouseButton.Left);
            await Task.Delay(480);
            window.MouseUp(new(60, 30), MouseButton.Left);
            Assert.That((menu, plays), Is.EqualTo((1, 0)));
            Assert.That(feedback.Events, Is.EqualTo(new[] { PocketMusic.Core.Platform.Haptic.LongPress }));
            window.MouseDown(new(60, 30), MouseButton.Left);
            window.MouseMove(new(215, 30));
            // Removing a row during a gesture releases the pointer capture.
            window.Content = null;
            window.MouseUp(new(215, 30), MouseButton.Left);
            Assert.That(queue, Is.Zero);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task PlaybackActionsExposeCurrentStatesAndRespectLiveMotionChanges()
    {
        var app = (App)Application.Current!;
        var shuffle = new ShuffleButton();
        var repeat = new RepeatModeButton();
        var playback = new PlayPauseButton();
        var increment = new QueueIncrement();
        var skeleton = new Skeleton();
        var row = new TrackRow { Model = new("Название", "Исполнитель", "Альбом", TimeSpan.FromMinutes(2),
            State: Core.Presentation.TrackState.Playing) };
        var window = DesignTestApp.Show(new StackPanel { Children = { shuffle, repeat, playback, increment, skeleton, row } });
        try
        {
            void Tap(Control target) => DesignControlTests.Tap(window, Center(target, window));
            Tap(shuffle);
            Assert.That(AutomationProperties.GetName(shuffle), Is.EqualTo("Перемешивание включено"));
            foreach (var state in new[] { "Повтор, все", "Повтор, один трек", "Повтор выключен" })
            {
                Tap(repeat);
                Assert.That(AutomationProperties.GetName(repeat), Is.EqualTo(state));
            }
            playback.Foreground = Brushes.Crimson;
            Tap(playback);
            var polygons = playback.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Polygon>().ToList();
            Assert.That(polygons, Has.Count.EqualTo(2));
            Assert.That(polygons.Select(p => p.Fill), Is.All.EqualTo(Brushes.Crimson));
            playback.Foreground = Brushes.Gold;
            Assert.That(polygons.Select(p => p.Fill), Is.All.EqualTo(Brushes.Gold));
            Assert.That(playback.GetVisualDescendants().OfType<PmIcon>().Single().Foreground, Is.EqualTo(Brushes.Gold));
            Assert.That(AutomationProperties.GetName(playback), Is.EqualTo("Приостановить"));
            Assert.That(skeleton.Shimmering, Is.True);
            app.Motion.Reduce(true);
            Assert.That(skeleton.Shimmering, Is.False);
            Assert.That(row.GetVisualDescendants().OfType<Equalizer>().Single().Running, Is.False);
            Tap(playback);
            Assert.That(playback.GetVisualDescendants().OfType<PmIcon>().Single().Text, Is.EqualTo(Icons.PlayArrow));
            increment.Show();
            Assert.That(increment.IsVisible, Is.True);
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            Assert.That(increment.IsVisible, Is.False);
        }
        finally { app.Motion.Reduce(false); window.Close(); }
    }

    [AvaloniaTest]
    public void ReducedMotionKeepsStateAndProgressAnnouncementsQuietBetweenBoundaries()
    {
        var app = (App)Application.Current!;
        app.Motion.Reduce(true);
        var skeleton = new Skeleton();
        var error = new ErrorState("Не удалось открыть библиотеку", "Предоставьте доступ к файлам.", "EACCES");
        var progress = new ProgressIndicator();
        var ring = new ProgressIndicator(true);
        var favorite = new FavoriteButton();
        var indicator = new QueueIncrement();
        var window = DesignTestApp.Show(new StackPanel { Children = { skeleton, error, progress, ring, favorite, indicator } });
        try
        {
            Assert.That(skeleton.Shimmering, Is.False);
            Assert.That(error.GetVisualDescendants().OfType<Button>().Select(b => b.Content), Does.Not.Contain("Повторить"));
            var details = error.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "EACCES");
            Assert.That(details.IsVisible, Is.False);
            DesignControlTests.Tap(window, Center(error.GetVisualDescendants().OfType<Button>().Single(), window));
            Assert.That(details.IsVisible, Is.True);
            List<string> announcements = [];
            progress.Announced += announcements.Add;
            List<string> immediate = [];
            ring.Announced += immediate.Add;
            ring.Report("Сканирование", 1, 1);
            ring.Report("Сканирование", 1, 1);
            Assert.That(immediate, Is.EqualTo(new[] { "Сканирование, Завершено" }));
            progress.Report("Сканирование", 0, 100);
            progress.Report("Сканирование", 25, 100); ring.Report("Сканирование", 25, 100);
            Assert.That(progress.GetVisualDescendants().OfType<ProgressBar>().Single().Value, Is.EqualTo(.25));
            Assert.That(ring.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Arc>().Single().SweepAngle, Is.EqualTo(90));
            for (int i = 10; i <= 60; i++) progress.Report("Сканирование", i, 100);
            Assert.That(announcements, Has.Count.EqualTo(1));
            progress.Focus(); progress.Report("Сканирование", 100, 100);
            Assert.That(announcements, Has.Count.EqualTo(3));

            // The next operation of the same indicator starts after the last one was taken away.
            announcements.Clear();
            progress.IsVisible = false;
            progress.IsVisible = true;
            progress.ReportFraction("Копия", null);
            progress.ReportFraction("Копия", .404);
            Assert.That(AutomationProperties.GetName(progress), Is.EqualTo("Копия, 40\u00a0%"));
            var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(progress);
            Assert.That((peer.GetName(), peer.IsContentElement(), peer.GetAutomationControlType()),
                Is.EqualTo(("Копия, 40\u00a0%", true, Avalonia.Automation.Peers.AutomationControlType.ProgressBar)));
            progress.ReportFraction("Копия", 1);
            Assert.That(announcements, Is.EqualTo(new[] { "Копия, Начато", "Копия, Завершено" }));
            DesignControlTests.Tap(window, Center(favorite, window));
            Assert.That(favorite.IsFavorite, Is.True);
            Assert.That(AutomationProperties.GetName(favorite), Is.EqualTo("Убрать из любимого, в любимом"));
            indicator.Show(); Assert.That(indicator.IsVisible, Is.True);
        }
        finally { app.Motion.Reduce(false); window.Close(); }
    }
}
