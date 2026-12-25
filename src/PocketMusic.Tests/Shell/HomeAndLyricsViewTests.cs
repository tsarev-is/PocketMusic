using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Home;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The root of «Главная» and the page of lyrics.
/// </summary>
public sealed class HomeAndLyricsViewTests
{
    [Test]
    public async Task LibraryHomeSourcePublishesRecentAlbumsWhileContinueIsPending()
    {
        await using var library = await TempLibrary.CreateAsync();
        await UiCollection.Seed(library, tracks: 1, albums: 1);
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=1"));
        var resume = new DelayedContinue();
        using var source = new LibraryHomeSource(new(library.Database), resume, new MemoryFavorites(), new(library.Database), library.Events,
            library.Thumbnails, library.Writer);
        var first = new TaskCompletionSource<HomeSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<HomeSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var load = source.LoadAsync(snapshot =>
        {
            if (!first.TrySetResult(snapshot)) second.SetResult(snapshot);
        });

        try
        {
            var partial = await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(partial.Recent.Select(album => album.Title), Is.EqualTo(new[] { "Album 1" }));
            Assert.That(partial.Continue, Is.Empty);
            Assert.That((partial.ContinuePending, partial.RecentPending), Is.EqualTo((true, false)));
            Assert.That(load.IsCompleted, Is.False);
        }
        finally
        {
            resume.Read.SetResult([new(ResumeObjectType.Album, 1, "Album 1", null, null, 1, 1000, false, 0)]);
        }

        var complete = await load.WaitAsync(TimeSpan.FromSeconds(10));
        var lastPartial = await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That((lastPartial.ContinuePending, lastPartial.RecentPending), Is.EqualTo((false, false)));
        Assert.That(lastPartial.Continue, Is.EqualTo(resume.Items));
        Assert.That(complete.TrackCount, Is.EqualTo(1));
        Assert.That(complete.HasPlayable, Is.False, "a missing file cannot supply the radio");
        Assert.That(complete.Recent, Is.EqualTo(lastPartial.Recent));
    }

    private sealed class DelayedContinue : IContinueProvider
    {
        public readonly TaskCompletionSource<IReadOnlyList<ContinueItem>> Read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<ContinueItem> Items => Read.Task.IsCompletedSuccessfully ? Read.Task.Result : [];
        public event EventHandler<IReadOnlyList<ContinueItem>>? Changed { add { } remove { } }
        public Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default)
            => Read.Task.WaitAsync(cancellationToken);
        public Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);
        public Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    [AvaloniaTest]
    public async Task ColdHomeShowsBothHeadingsAndUntappablePlaceholdersBeforeTheLibraryRead()
    {
        var source = new FakeHomeSource { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var model = new HomeViewModel(source, new ShellNavigator(ShellPages.All()));
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            var resume = ShellHarness.Find<Control>(window, "ContinueSection")!;
            var recent = ShellHarness.Find<Control>(window, "RecentShelf")!;
            Assert.That(model.IsLoaded, Is.False);
            Assert.That(resume.IsEffectivelyVisible && recent.IsEffectivelyVisible, Is.True);
            Assert.That(resume.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Продолжить"), Is.True);
            Assert.That(recent.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Недавно добавлено"), Is.True);
            Assert.That(resume.GetVisualDescendants().OfType<Skeleton>().Count(), Is.EqualTo(2));
            Assert.That(recent.GetVisualDescendants().OfType<Skeleton>().All(x => !x.IsHitTestVisible), Is.True);
            Assert.That(recent.GetVisualDescendants().OfType<Skeleton>().Count(), Is.EqualTo(3));
            source.ReportStartupSections!(HomeSnapshot.Empty);
            Assert.That(resume.IsEffectivelyVisible && recent.IsEffectivelyVisible, Is.True,
                "Empty partial results keep the startup placeholders until the load completes.");
            source.Pending.SetResult(new(10, [FakeHomeSource.Item(1, "Продолжить здесь")], [FakeHomeSource.Album(2, "Новый")], 0));
            ShellHarness.PumpUntil(() => model.IsLoaded);
            window.UpdateLayout();
            Assert.That(resume.GetVisualDescendants().OfType<ContinueTile>().Count(), Is.EqualTo(1));
            Assert.That(recent.GetVisualDescendants().OfType<AlbumCard>().Count(), Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheCachedHomeLayoutKeepsTheRecentShelfInPlaceWhenContinueLoads()
    {
        var source = new FakeHomeSource { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var settings = new MemorySettings();
        settings.Set(HomeViewModel.LayoutKey, "5,1,1");
        using var model = new HomeViewModel(source, new ShellNavigator(ShellPages.All()), settings: settings);
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            var resume = ShellHarness.Find<Control>(window, "ContinueSection")!;
            var recent = ShellHarness.Find<Control>(window, "RecentShelf")!;
            var top = recent.TranslatePoint(default, window)!.Value.Y;
            Assert.That(resume.GetVisualDescendants().OfType<Skeleton>().Count(), Is.EqualTo(5));
            Assert.That(recent.GetVisualDescendants().OfType<Skeleton>().Single().Bounds.Height, Is.EqualTo(144));
            source.Pending.SetResult(new(10, Enumerable.Range(1, 5).Select(id => FakeHomeSource.Item(id, "Альбом " + id)).ToList(),
                [FakeHomeSource.Album(7, "Новый")], 1));
            ShellHarness.PumpUntil(() => model.IsLoaded);
            window.UpdateLayout();
            Assert.That(recent.TranslatePoint(default, window)!.Value.Y, Is.EqualTo(top).Within(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task RecentHomeCardOpensTheAlbumUnderTheFingerBeforeARefresh()
    {
        await using var shell = ShellHarness.Create();
        var first = FakeHomeSource.Album(1, "Первый");
        var second = FakeHomeSource.Album(2, "Второй");
        shell.HomeSource.Snapshot = new(10, [], [first, second], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();
        var shelf = shell.Get<Control>("RecentShelf");
        var before = shelf.GetVisualDescendants().OfType<AlbumCard>().ToArray();
        var point = shell.BoundsInWindow(before[1]).Center;
        shell.Window.MouseDown(point, MouseButton.Left);
        shell.HomeSource.Snapshot = new(10, [], [second with { AlbumArtist = "Обновлён" }, first], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();
        Assert.That(shelf.GetVisualDescendants().OfType<AlbumCard>(), Is.EqualTo(before));
        shell.Window.MouseUp(point, MouseButton.Left);
        shell.Pump();
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(2)));
    }

    [AvaloniaTest]
    public async Task HiddenHomeKeepsItsCardsUntilTheTabReturns()
    {
        await using var shell = ShellHarness.Create();
        var shelf = shell.Get<Control>("RecentShelf");
        shell.HomeSource.Snapshot = new HomeSnapshot(1, [], [FakeHomeSource.Album(1, "Первый")], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();
        var original = shelf.GetVisualDescendants().OfType<AlbumCard>().Single();

        shell.Shell.SelectTab(TabId.Library);
        shell.View.FinishTransitions();
        Assert.That(shelf.IsEffectivelyVisible, Is.False);
        shell.HomeSource.Snapshot = new HomeSnapshot(2, [], [FakeHomeSource.Album(2, "Второй") with { ArtworkId = 29 }], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();
        Assert.That(shelf.GetVisualDescendants().OfType<AlbumCard>().Single(), Is.SameAs(original));
        Assert.That(shell.HomeSource.CoverRequests, Is.Empty);

        shell.Shell.SelectTab(TabId.Home);
        shell.View.FinishTransitions();
        shell.Pump();
        Assert.That(shelf.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Второй"), Is.True);
        ShellHarness.PumpUntil(() => !shell.HomeSource.CoverRequests.IsEmpty);
        Assert.That(shell.HomeSource.CoverRequests.ToArray(), Is.EqualTo(new[] { (29L, false) }));
    }

    [AvaloniaTest]
    public async Task Home_ShowsContinueRecentAndFavorites_InThisOrder_AndHidesAnEmptySection()
    {
        await using var shell = ShellHarness.Create();
        shell.HomeSource.Snapshot = new HomeSnapshot(10, [FakeHomeSource.Item(1, "Альбом А"), FakeHomeSource.Item(2, "Альбом Б")],
            [FakeHomeSource.Album(3, "Новый")], 5);
        await shell.Home.RefreshAsync();
        shell.Pump();

        var sections = new[] { "ContinueSection", "RecentShelf", "FavoritesCard" }.Select(shell.Get<Control>).ToList();
        Assert.That(sections.Select(s => s.IsEffectivelyVisible), Is.All.True);
        var tops = sections.Select(s => shell.BoundsInWindow(s).Top).ToList();
        Assert.That(tops, Is.Ordered.Ascending);
        Assert.That(shell.Get<Control>("HomeEmpty").IsVisible, Is.False);

        shell.HomeSource.Snapshot = shell.HomeSource.Snapshot with { FavoritesCount = 0 };
        shell.HomeSource.RaiseChanged();
        ShellHarness.PumpUntil(() => !shell.Get<Control>("FavoritesCard").IsVisible);

        Assert.That(shell.Get<Control>("FavoritesCard").IsVisible, Is.False);
        Assert.That(shell.Get<Control>("ContinueSection").IsVisible, Is.True);
        Assert.That(shell.Get<Control>("RecentShelf").IsVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task NarrowHomeAtLargeTypeKeepsLongNamesClearOfArtworkAndOtherTiles()
    {
        const string title = "Очень длинное название альбома для продолжения воспроизведения";
        await using var shell = ShellHarness.Create(width: 280, fontScale: 1.3);
        shell.HomeSource.Snapshot = new HomeSnapshot(10, [FakeHomeSource.Item(1, title), FakeHomeSource.Item(2, title)],
            [FakeHomeSource.Album(3, title), FakeHomeSource.Album(4, title)], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();

        var tiles = shell.Get<Control>("ContinueTiles").GetVisualChildren().OfType<ContinueTile>().ToArray();
        Assert.That(tiles, Has.Length.EqualTo(2));
        Assert.That(shell.BoundsInWindow(tiles[0]).Right, Is.LessThanOrEqualTo(shell.BoundsInWindow(tiles[1]).Left + .5));
        foreach (var tile in tiles)
        {
            var label = tile.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
            Assert.That(label.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(shell.BoundsInWindow(label).Left, Is.GreaterThanOrEqualTo(shell.BoundsInWindow(tile.Cover).Right));
            DesignControlTests.AssertInside(label, tile);
        }

        var card = shell.Get<Control>("RecentShelf").GetVisualDescendants().OfType<AlbumCard>().First();
        var cardTitle = card.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
        Assert.That(cardTitle.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
        DesignControlTests.AssertInside(cardTitle, card);
        DesignResourceTests.AssertSharedRows(shell.Shell.SelectedTab.Stack.Top.View!);
    }

    [AvaloniaTest]
    public async Task Home_ContinueTilesAreEquallyWide_AndTheCardTextKeepsOffThePlateEdges()
    {
        await using var shell = ShellHarness.Create();
        shell.HomeSource.Snapshot = new HomeSnapshot(10, [FakeHomeSource.Item(1, "Long Album Name For Ellipsis Testing Purposes"), FakeHomeSource.Item(2, "Рассвет")],
            [FakeHomeSource.Album(3, "Рассвет"), FakeHomeSource.Album(4, "Long Album Name For Ellipsis Testing Purposes")], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();

        var tiles = shell.Get<Control>("ContinueTiles").GetVisualChildren().OfType<ContinueTile>().Select(t => shell.BoundsInWindow(t)).ToList();
        Assert.That(tiles, Has.Count.EqualTo(2));
        Assert.That(tiles[0].Width, Is.EqualTo(tiles[1].Width).Within(.5));
        Assert.That(tiles[0].Left, Is.EqualTo(16).Within(.5));
        Assert.That(tiles[1].Right, Is.EqualTo(shell.Window.Bounds.Width - 16).Within(.5), "the pair spans the page margins");

        var card = shell.View.GetVisualDescendants().OfType<AlbumCard>().First();
        var plate = shell.BoundsInWindow(card);
        foreach (var text in card.GetVisualDescendants().OfType<TextBlock>().Where(t => t is not PmIcon && t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
        {
            var bounds = shell.BoundsInWindow(text);
            Assert.That(bounds.Left - plate.Left, Is.InRange(8, 12), text.Text);
            Assert.That(plate.Bottom - bounds.Bottom, Is.GreaterThanOrEqualTo(8), text.Text);
        }
    }

    [AvaloniaTest]
    public async Task Home_SettingsOpenInTheStackOfHome()
    {
        await using var shell = ShellHarness.Create();

        shell.Click("SettingsButton");
        shell.View.FinishTransitions();

        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new SettingsRef()));
    }

    [AvaloniaTest]
    public async Task ContinueTilesNameTheQueueAndEveryKindOfRadio()
    {
        await using var shell = ShellHarness.Create();
        var kinds = new[] { ResumeObjectType.Queue, ResumeObjectType.MyRadio, ResumeObjectType.ArtistRadio,
            ResumeObjectType.AlbumRadio, ResumeObjectType.PlaylistRadio, ResumeObjectType.TrackRadio };
        var titles = new[] { "Очередь", "Моё радио", "Радио · Группа", "Радио · Альбом", "Радио · Дорога", "Радио · Песня" };
        shell.HomeSource.Snapshot = new(10, kinds.Select((kind, i) => FakeHomeSource.Item(kind == ResumeObjectType.MyRadio ? 0 : i, titles[i]) with { ObjectType = kind }).ToList(), [], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();
        var tiles = shell.Get<UniformGrid>("ContinueTiles").Children.OfType<ContinueTile>().ToArray();
        Assert.That(tiles.Select(AutomationProperties.GetName), Is.EqualTo(new[] { "Очередь, продолжить" }
            .Concat(titles.Skip(1).Zip(new[] { "открыть", "открыть", "открыть", "открыть", "продолжить" }, (title, verb) => $"Радио „{title}“, {verb}"))));
    }

    private static readonly EditionList Repeat = EditionCatalog.OnRepeat;

    private static IEnumerable<TestCaseData> ContinuePages()
    {
        yield return new(FakeHomeSource.Item(7, "Альбом"), new AlbumRef(7));
        yield return new(FakeHomeSource.Item(7, "Плейлист") with { ObjectType = ResumeObjectType.Playlist }, new PlaylistRef(7));
        yield return new(FakeHomeSource.Item(7, "") with { ObjectType = ResumeObjectType.Edition, GeneratedList = Repeat }, new EditionRef(Repeat.Generator, 0, 7));
        yield return new(FakeHomeSource.Item(0, "") with { ObjectType = ResumeObjectType.MyRadio }, new MyRadioRef());
        yield return new(FakeHomeSource.Item(7, "Радио · Группа") with { ObjectType = ResumeObjectType.ArtistRadio }, new ArtistRef(7));
        yield return new(FakeHomeSource.Item(7, "Радио · Альбом") with { ObjectType = ResumeObjectType.AlbumRadio }, new AlbumRef(7));
        yield return new(FakeHomeSource.Item(7, "Радио · Дорога") with { ObjectType = ResumeObjectType.PlaylistRadio }, new PlaylistRef(7));
    }

    [AvaloniaTest]
    [TestCaseSource(nameof(ContinuePages))]
    public async Task ContinueTile_OpensThePageOfItsObject_AndPlaysNothing(object item, object page)
    {
        await using var shell = ShellHarness.Create();
        var shown = (ContinueItem)item;
        shell.HomeSource.Snapshot = new(10, [shown], [], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();

        shell.Click("ContinueTile" + shown.ObjectId);
        shell.View.FinishTransitions();

        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(page));
        Assert.That(shell.HomeSource.Resumed, Is.Empty);
    }

    [AvaloniaTest]
    public async Task ContinueTile_WithoutAPageResumesItsObject_AndARemovedObjectLeavesTheSection()
    {
        await using var shell = ShellHarness.Create();
        var kept = FakeHomeSource.Item(1, "Радио · Песня") with { ObjectType = ResumeObjectType.TrackRadio };
        var removed = FakeHomeSource.Item(2, "Очередь") with { ObjectType = ResumeObjectType.Queue };
        shell.HomeSource.Snapshot = new HomeSnapshot(10, [kept, removed], [], 0);
        shell.HomeSource.Missing.Add(removed.Target);
        await shell.Home.RefreshAsync();
        shell.Pump();

        shell.Click("ContinueTile1");
        ShellHarness.PumpUntil(() => shell.HomeSource.Resumed.Count == 1);
        Assert.That(shell.HomeSource.Resumed, Is.EqualTo(new[] { kept.Target }));

        shell.Click("ContinueTile2");
        ShellHarness.PumpUntil(() => shell.Find<Control>("ContinueTile2") is null);
        Assert.That(shell.HomeSource.Resumed, Is.EqualTo(new[] { kept.Target, removed.Target }));
        Assert.That(shell.Find<Control>("ContinueTile2"), Is.Null);
        Assert.That(shell.Find<Control>("ContinueTile1"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task ContinueTilesAndTheirCoversStayWhenThePositionOrTheOrderChanges()
    {
        await using var library = await TempLibrary.CreateAsync();
        using var picture = new SkiaSharp.SKBitmap(32, 32);
        using var png = picture.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var path = Path.Combine(library.Root, "cover.png");
        await File.WriteAllBytesAsync(path, png.ToArray());

        var first = FakeHomeSource.Item(1, "Альбом А") with { ArtworkId = 11 };
        var second = FakeHomeSource.Item(2, "Альбом Б") with { ArtworkId = 12 };
        var source = new FakeHomeSource { Thumbnail = path, Snapshot = new(10, [first, second], [], 0) };
        using var model = new HomeViewModel(source, new ShellNavigator(ShellPages.All()));
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            ContinueTile[] Tiles() => ShellHarness.Find<UniformGrid>(window, "ContinueTiles")!.Children.OfType<ContinueTile>().ToArray();
            ShellHarness.PumpUntil(() => Tiles() is { Length: 2 } shown && shown.All(tile => tile.Cover.Source is not null));
            var tiles = Tiles();
            var covers = tiles.Select(tile => tile.Cover.Source).ToArray();

            source.Snapshot = source.Snapshot with { Continue = [first with { PositionMs = 65_000, UpdatedAtUtc = 5 }, second] };
            await model.RefreshAsync();
            window.UpdateLayout();
            Assert.That(Tiles(), Is.EqualTo(tiles));

            source.Snapshot = source.Snapshot with { Continue = [second with { UpdatedAtUtc = 9 }, first] };
            await model.RefreshAsync();
            window.UpdateLayout();
            Assert.That(Tiles(), Is.EqualTo(tiles.Reverse()));
            Assert.That(tiles.Select(tile => tile.Cover.Source), Is.EqualTo(covers));
            Assert.That(source.CoverRequests, Has.Count.EqualTo(2));

            source.Snapshot = source.Snapshot with { Continue = [second with { ArtworkId = 13 }, first] };
            await model.RefreshAsync();
            Assert.That(tiles[1].Cover.Source, Is.Not.Null, "the old cover stays until the new one is read");
            ShellHarness.PumpUntil(() => !ReferenceEquals(tiles[1].Cover.Source, covers[1]));
            Assert.That(Tiles(), Is.EqualTo(tiles.Reverse()));
            Assert.That(tiles[1].Cover.Source, Is.Not.Null);

            source.Snapshot = source.Snapshot with { Continue = [second with { ArtworkId = null }, first] };
            await model.RefreshAsync();
            Assert.That(tiles[1].Cover.Source, Is.Null);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheCoverOfACardThatLeftTheHomeIsReleased_AndTheOneOfACardThatStaysIsNot()
    {
        await using var library = await TempLibrary.CreateAsync();
        using var picture = new SkiaSharp.SKBitmap(32, 32);
        using var png = picture.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var path = Path.Combine(library.Root, "cover.png");
        await File.WriteAllBytesAsync(path, png.ToArray());
        ContinueItem tile = FakeHomeSource.Item(1, "Альбом А") with { ArtworkId = 11 }, goingTile = FakeHomeSource.Item(2, "Альбом Б") with { ArtworkId = 12 };
        Core.Library.RecentAlbum album = FakeHomeSource.Album(3, "Альбом В") with { ArtworkId = 13 }, goingAlbum = FakeHomeSource.Album(4, "Альбом Г") with { ArtworkId = 14 };
        var source = new FakeHomeSource { Thumbnail = path, Snapshot = new(10, [tile, goingTile], [album, goingAlbum], 0) };
        using var model = new HomeViewModel(source, new ShellNavigator(ShellPages.All()));
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            Artwork[] Covers() => [.. window.GetVisualDescendants().OfType<ContinueTile>().Select(t => t.Cover), .. window.GetVisualDescendants().OfType<AlbumCard>().Select(c => c.Cover)];
            ShellHarness.PumpUntil(() => { window.UpdateLayout(); return Covers() is { Length: 4 } shown && shown.All(cover => cover.Source is not null); });
            var pictures = Covers().Select(cover => (Avalonia.Media.Imaging.Bitmap)cover.Source!).ToArray();

            source.Snapshot = source.Snapshot with { Continue = [tile], Recent = [album] };
            await model.RefreshAsync();
            window.UpdateLayout();
            Assert.That(pictures.Select(Released), Is.EqualTo(new[] { false, true, false, true }), "only the cards that left");

            source.Snapshot = source.Snapshot with { Continue = [tile with { ArtworkId = 15 }] };
            await model.RefreshAsync();
            ShellHarness.PumpUntil(() => Released(pictures[0]));
            Assert.That(Covers()[0].Source, Is.Not.Null.And.Not.SameAs(pictures[0]), "a replaced cover goes when the next one is there");
            Assert.That(Released(pictures[2]), Is.False);
        }
        finally { window.Close(); }

        static bool Released(Avalonia.Media.Imaging.Bitmap bitmap)
        {
            try { _ = bitmap.Size; return false; }
            catch (ObjectDisposedException) { return true; }
        }
    }

    [AvaloniaTest]
    public async Task AFirstReadThatFailsOffersToTryAgain_AndALaterFailureKeepsWhatIsShown()
    {
        var source = new FakeHomeSource { Snapshot = new(10, [FakeHomeSource.Item(1, "Альбом А")], [FakeHomeSource.Album(2, "Альбом Б")], 5), Failure = new IOException("busy") };
        using var model = new HomeViewModel(source, new ShellNavigator(ShellPages.All()));
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            Button? Retry() => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible && b.Content as string == "Повторить");
            string?[] Texts() => [.. window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)];
            ShellHarness.PumpUntil(() => { window.UpdateLayout(); return Retry() is not null; });
            Assert.That(Texts(), Does.Contain("Не удалось прочитать данные."));
            Assert.That(window.GetVisualDescendants().OfType<Skeleton>().Where(s => s.IsEffectivelyVisible), Is.Empty);

            source.Failure = null;
            Retry()!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => { window.UpdateLayout(); return model.IsLoaded && Retry() is null; });
            Assert.That(Texts(), Does.Contain("Альбом А").And.Contain("Альбом Б"));

            source.Failure = new IOException("busy");
            await model.RefreshAsync();
            window.UpdateLayout();
            Assert.That(Retry(), Is.Null);
            Assert.That(Texts(), Does.Contain("Альбом А").And.Contain("Альбом Б"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task RecentAlbumsStayWhenATrackIsDownloadedIntoOneOfThem()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Core.Library.RecentAlbum first = new(1, "Альбом А", "Исполнитель", null, now - 5000), second = new(2, "Альбом Б", "Исполнитель", null, now - 9000);
        var source = new FakeHomeSource { Snapshot = new(10, [], [first, second], 0) };
        using var model = new HomeViewModel(source, new ShellNavigator(ShellPages.All()));
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            AlbumCard[] Cards() => ShellHarness.Find<Shelf>(window, "RecentShelf")!.GetVisualDescendants().OfType<AlbumCard>().ToArray();
            ShellHarness.PumpUntil(() => { window.UpdateLayout(); return Cards().Length == 2; });
            var cards = Cards();
            var left = 0;
            foreach (var card in cards) card.DetachedFromVisualTree += (_, _) => left++;
            source.Snapshot = source.Snapshot with { Recent = [second with { AddedAt = now }, first] };
            await model.RefreshAsync();
            window.UpdateLayout();
            Assert.That(Cards(), Is.EquivalentTo(cards));
            Assert.That(left, Is.Zero);
        }
        finally { window.Close(); }
    }

    [Test]
    public async Task HomeIsNotReadAgainWhenOnlyTheSavedPositionMoves()
    {
        await using var library = await TempLibrary.CreateAsync();
        var resume = new ReportingContinue();
        using var source = new LibraryHomeSource(new(library.Database), resume, new MemoryFavorites(), new(library.Database), library.Events, library.Thumbnails);
        var changes = 0;
        source.Changed += (_, _) => changes++;
        var item = FakeHomeSource.Item(1, "Альбом");

        resume.Report([item]);
        Assert.That(changes, Is.EqualTo(1));
        resume.Report([item with { PositionMs = 65_000, UpdatedAtUtc = 5 }]);
        Assert.That(changes, Is.EqualTo(1));
        resume.Report([item with { TrackId = 2, PositionMs = 0, UpdatedAtUtc = 10 }]);
        Assert.That(changes, Is.EqualTo(2));
        resume.Report([FakeHomeSource.Item(2, "Другой"), item with { TrackId = 2 }]);
        Assert.That(changes, Is.EqualTo(3));
    }

    private sealed class ReportingContinue : IContinueProvider
    {
        public IReadOnlyList<ContinueItem> Items { get; private set; } = [];
        public event EventHandler<IReadOnlyList<ContinueItem>>? Changed;
        public Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = 6, CancellationToken cancellationToken = default) => Task.FromResult(Items);
        public Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);
        public Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public void Report(IReadOnlyList<ContinueItem> items) => Changed?.Invoke(this, Items = items);
    }

    [AvaloniaTest]
    [TestCase(1.0, 2)]
    [TestCase(1.5, 1)]
    public async Task ContinueTiles_HaveOneColumnFrom150Percent(double scale, int columns)
    {
        await using var shell = ShellHarness.Create(fontScale: scale);
        shell.HomeSource.Snapshot = new HomeSnapshot(10, Enumerable.Range(1, 6).Select(i => FakeHomeSource.Item(i, "Альбом " + i)).ToList(), [], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();

        Assert.That(shell.Get<UniformGrid>("ContinueTiles").Columns, Is.EqualTo(columns));
    }

    [AvaloniaTest]
    public async Task FavoritesCard_CountsTracks_AndOpensFavoritesInTheStackOfHome()
    {
        await using var shell = ShellHarness.Create();
        shell.HomeSource.Snapshot = new HomeSnapshot(10, [], [], 21);
        await shell.Home.RefreshAsync();
        shell.Pump();
        var card = shell.Get<Button>("FavoritesCard");

        Assert.That(card.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Любимое · 21 трек"));

        shell.Click(card);
        shell.View.FinishTransitions();
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new FavoritesRef()));
    }

    [AvaloniaTest]
    public async Task EmptyHome_OffersFindMusicAndAddFiles_AndTheFirstTrackShowsRecentlyAdded()
    {
        await using var fixture = await ImportFixture.CreateAsync();
        var status = new ShellHarness.ReadyStatus();
        var folders = new FolderStepViewModel(status, fixture.Library.AppState, new FolderFinder(fixture.Library.Storage, NullLogger<FolderFinder>.Instance),
            fixture.Service, fixture.Library.Storage, fixture.Data.Files, NullLogger<FolderStepViewModel>.Instance);
        var picker = new FakePicker();
        var entry = new ImportEntryViewModel(fixture.Service, picker, folders, NullLogger<ImportEntryViewModel>.Instance);
        var source = new FakeHomeSource { Snapshot = HomeSnapshot.Empty };
        var model = new HomeViewModel(source, new ShellNavigator(ShellPages.All()), entry);
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            ShellHarness.PumpUntil(() => model.IsLoaded);
            window.UpdateLayout();
            var empty = ShellHarness.Find<EmptyState>(window, "HomeEmpty")!;

            Assert.That(empty.IsEffectivelyVisible, Is.True);
            var buttons = empty.GetVisualDescendants().OfType<Button>().Select(b => b.Content).ToList();
            Assert.That(buttons, Is.EqualTo(new object[] { "Найти музыку на телефоне", "Добавить файлы" }));
            Assert.That(ShellHarness.Find<Control>(window, "RecentShelf")!.IsVisible, Is.False);

            ShellHarness.Find<Button>(window, "HomeAddFiles")!.Command!.Execute(null);
            ShellHarness.PumpUntil(() => picker.Asked == 1);
            Assert.That(picker.Asked, Is.EqualTo(1));

            source.Snapshot = new HomeSnapshot(1, [], [FakeHomeSource.Album(1, "Первый")], 0);
            source.RaiseChanged();
            ShellHarness.PumpUntil(() => !empty.IsVisible);

            Assert.That(empty.IsVisible, Is.False);
            Assert.That(ShellHarness.Find<Control>(window, "RecentShelf")!.IsVisible, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Lyrics_MutedLinesKeepContrast_AndTheSixthLineIsNotSelected()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText(null, string.Join("\n", Enumerable.Range(0, 8).Select(i => $"[00:{i * 5:00}.00]Строка {i}")));
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);

        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine7") is not null);
        shell.Pump();

        var page = shell.Get<Panel>("Lyrics");
        var muted = Label(shell, 3);
        var mutedColor = ((ISolidColorBrush)muted.Foreground!).Color;

        // The page, the tint a white cover would give its top at the most, and every stop of the gradient it shows now.
        var backgrounds = new[] { ((ISolidColorBrush)page.Background!).Color, LyricsView.TintOf(Rgb.FromBytes(255, 255, 255)) };
        Assert.That(backgrounds.Select(background => Rgb.FromBytes(mutedColor.R, mutedColor.G, mutedColor.B).Contrast(Rgb.FromBytes(background.R, background.G, background.B))),
            Is.All.GreaterThanOrEqualTo(4.5));
        Assert.That(Label(shell, 0).Classes, Does.Contain("TextTitle2"), "the current line");

        var lyrics = (LyricsViewModel)shell.Get<LyricsView>("Lyrics").DataContext!;
        lyrics.StartSelection(0);
        for (var i = 1; i <= 5; i++)
        {
            shell.Click("LyricsLine" + i);
        }

        Assert.That(lyrics.SelectedCount, Is.EqualTo(5));
        Assert.That(lyrics.IsSelected(5), Is.False);
        Assert.That(((ISolidColorBrush)shell.Get<Button>("LyricsLine5").Background!).Color.A, Is.Zero);
        Assert.That(((ISolidColorBrush)shell.Get<Button>("LyricsLine4").Background!).Color.A, Is.GreaterThan(0));
        Assert.That(shell.Get<Button>("LyricsShare").IsVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task ALateReadOfTheLyrics_DoesNotOpenThePageAfterBack()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        var gate = new TaskCompletionSource();
        shell.Facts.LyricsGate = gate;

        shell.Click("LyricsButton");
        Assert.That(shell.View.HandleBack(), Is.True);
        shell.View.FinishTransitions();
        gate.SetResult();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
        Assert.That(shell.Get<Control>("LyricsLayer").IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task AFailedReadOfTheLyrics_LeavesNowPlayingAsItWas_AndSaysSo()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Facts.LyricsFail = true;

        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);

        Assert.That(shell.Snackbars.Current?.Text, Is.EqualTo(PocketMusic.Resources.Strings.LibActionFailed));
        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }

    [AvaloniaTest]
    public async Task OpenLyrics_AreThereInTheShellOfARecreatedActivity()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsLyricsOpen);
        shell.View.FinishTransitions();

        shell.Window.Content = null;
        shell.Pump();
        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.True, "the model of the lyrics lives on");
        var again = new ShellView { DataContext = shell.Shell };
        shell.Window.Content = again;
        shell.Pump();

        var page = again.GetVisualDescendants().OfType<LyricsView>().SingleOrDefault();
        Assert.That(page, Is.Not.Null);
        Assert.That(page!.IsEffectivelyVisible, Is.True);
        Assert.That(again.HandleBack(), Is.True);
        again.FinishTransitions();
        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True, "«назад» closes the lyrics only");
    }

    [AvaloniaTest]
    public async Task OpenLyrics_HideNowPlayingUnderThem_AndClosingThemBringsItBackWithFocus()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText("Строка", null);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        var nowPlaying = shell.Get<NowPlayingView>("NowPlaying");

        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsLyricsOpen);
        ShellHarness.Wait(PocketMusic.DesignSystem.Motion.Motion.Medium + TimeSpan.FromMilliseconds(100));

        Assert.That(nowPlaying.IsEffectivelyVisible, Is.False, "the screen reader does not walk «Сейчас играет» behind the lyrics");
        Assert.That(shell.Get<Control>("LyricsLayer").IsEffectivelyVisible, Is.True);

        shell.Click("LyricsClose");
        shell.Pump();

        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False);
        Assert.That(nowPlaying.IsEffectivelyVisible, Is.True);
        Assert.That(shell.Get<Button>("LyricsButton").IsFocused, Is.True, "the focus returns to the button that opened the lyrics");
    }

    [AvaloniaTest]
    public async Task TheNextTrack_ReplacesTheLyricsOnThePage_AndOldLinesNeverSeekIt_AndWithoutLyricsThePageStaysWithTextaNet()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText(null, "[00:05.00]Первая\n[00:10.00]Вторая");
        shell.Facts.Lyrics[2] = new LyricsText(null, "[00:20.00]Другая\n[00:30.00]Песня");
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsLyricsOpen);
        var old = shell.NowPlaying.Lyrics!;

        shell.Playback.Engine.Next();
        old.Tap(1);
        ShellHarness.PumpUntil(() => shell.NowPlaying.Lyrics?.TrackId == 2);
        shell.Pump();

        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("SeekTo")), Is.Empty, "the old lines do not seek the new track");
        Assert.That(shell.Get<LyricsView>("Lyrics").DataContext, Is.SameAs(shell.NowPlaying.Lyrics));
        Assert.That(Label(shell, 0).Text, Is.EqualTo("Другая"));

        // The third track has no lyrics: the page does not close on its own, it says so and offers the search.
        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.NowPlaying.Lyrics?.TrackId == 3 && shell.Find<Control>("LyricsEmpty") is not null);
        shell.Pump();

        Assert.That(shell.NowPlaying.IsLyricsOpen, Is.True);
        Assert.That(shell.Get<Control>("LyricsLayer").IsVisible, Is.True);
        Assert.That(shell.Find<Button>("LyricsLine0"), Is.Null, "no line of the previous track stays");
        Assert.That(shell.Get<Control>("LyricsEmpty").GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Текста нет"));
        Assert.That(shell.Get<Button>("LyricsEmptyAction").Content, Is.EqualTo("Найти текст"));
        Assert.That(shell.Get<TextBlock>("LyricsTitle").Text, Is.EqualTo("Трек 3"), "the title is the new track's");
        Assert.That(shell.Get<Button>("LyricsButton").IsVisible, Is.False, "the button «Текст» of the previous track is gone");
        Assert.That(shell.Finder.Asked, Is.Empty, "nothing is asked until the owner taps «Найти текст»");
    }

    [AvaloniaTest]
    public async Task SyncedLyrics_TheFirstAndTheLastLineStandAtAThirdOfTheHeight_AndATouchSeeksToTheLine()
    {
        await using var shell = OpenSynced();
        var scroll = shell.Get<LyricsView>("Lyrics").Scroller;

        Assert.That(CentreInViewport(shell, 0), Is.EqualTo(scroll.Viewport.Height / 3).Within(2), "the first line");

        shell.Playback.Engine.SeekTo(35_000);
        shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
        ShellHarness.PumpUntil(() => ((LyricsViewModel)shell.Get<LyricsView>("Lyrics").DataContext!).CurrentIndex == 7);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(450));
        shell.Pump();
        Assert.That(CentreInViewport(shell, 7), Is.EqualTo(scroll.Viewport.Height / 3).Within(2), "the last line");

        shell.Click("LyricsLine3");
        Assert.That(shell.Playback.Calls, Does.Contain("SeekTo(15000)"));
    }

    [AvaloniaTest]
    public async Task AFingerHeldOnTheLyrics_KeepsFollowingOff_UntilThreeSecondsAfterItLifts()
    {
        await using var shell = OpenSynced();
        var lyrics = (LyricsViewModel)shell.Get<LyricsView>("Lyrics").DataContext!;

        // Above the first line: the room that lets it stand at a third of the height, not a line to touch.
        var scroller = shell.BoundsInWindow(shell.Get<LyricsView>("Lyrics").Scroller);
        var point = new Point(scroller.Center.X, scroller.Top + 12);

        shell.Window.MouseDown(point, MouseButton.Left);
        shell.Playback.Clock.Advance(TimeSpan.FromSeconds(5));
        shell.Pump();
        Assert.That(lyrics.Follow.IsFollowing, Is.False, "the finger is still down");

        shell.Window.MouseUp(point, MouseButton.Left);
        shell.Playback.Clock.Advance(TimeSpan.FromSeconds(2.9));
        Assert.That(lyrics.Follow.IsFollowing, Is.False);
        shell.Playback.Clock.Advance(TimeSpan.FromSeconds(.2));
        Assert.That(lyrics.Follow.IsFollowing, Is.True);
    }

    [AvaloniaTest]
    public async Task AManualScroll_DropsAFollowStillWaitingToRun()
    {
        await using var shell = OpenSynced();
        var view = shell.Get<LyricsView>("Lyrics");
        var lyrics = (LyricsViewModel)view.DataContext!;
        // Above the first line: a held finger on a line would become a long press and select it.
        var scroller = shell.BoundsInWindow(view.Scroller);
        var point = new Point(scroller.Center.X, scroller.Top + 12);

        // A new line queues a follow; the finger comes down before it runs.
        shell.Playback.Engine.SeekTo(20_000);
        shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Normal);
        shell.Window.UpdateLayout();
        var before = view.Scroller.Offset;

        // The press is raised on the scroller itself: the headless MouseDown first runs every queued job (the follow among them,
        // depending on how long the machine takes), so the finger would not come down before the follow runs.
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var properties = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        view.Scroller.RaiseEvent(new PointerPressedEventArgs(
            view.Scroller, pointer, shell.Window, point, (ulong)Environment.TickCount64, properties, KeyModifiers.None)
        {
            RoutedEvent = InputElement.PointerPressedEvent,
        });
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));

        Assert.That(lyrics.Follow.IsFollowing, Is.False);
        Assert.That(view.Scroller.Offset, Is.EqualTo(before), "the list stays where the finger took it");
    }

    [Test]
    public async Task Share_OnAComputer_CopiesTheSelectedLinesAndSaysSo()
    {
        var clipboard = new RecordingClipboard();
        var playback = new CoordinatorPlayback(1);
        playback.StartAlbum();
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        using var lyrics = new LyricsViewModel(session, new LyricsState(LyricsOutcome.Synced, new LyricsText(null, "[00:01.00]Раз\n[00:02.00]Два")),
            playback.Clock, clipboard, trackId: 99, track: new PocketMusic.Core.Playback.PlaybackTrack(99, "Утренний трамвай", null, Artist: "Северный ветер"));

        lyrics.StartSelection(1);
        Assert.That(await lyrics.ShareOrCopyAsync(), Is.EqualTo("Текст скопирован в буфер обмена"));
        Assert.That(clipboard.Copied, Is.EqualTo(new[] { "Два\n\nСеверный ветер · Утренний трамвай" }));
        Assert.That(lyrics.SelectedCount, Is.Zero);
    }

    [Test]
    public void Share_SendsExactlyTheSelectedLines()
    {
        var share = new RecordingShare();
        var playback = new CoordinatorPlayback(1);
        playback.StartAlbum();
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        using var lyrics = new LyricsViewModel(session, new LyricsState(LyricsOutcome.Synced, new LyricsText(null, "[00:01.00]Раз\n[00:02.00]Два\n[00:03.00]Три\n[00:04.00]Четыре")),
            playback.Clock, share, trackId: 99, track: new PocketMusic.Core.Playback.PlaybackTrack(99, "Утренний трамвай", null, Artist: "Северный ветер"));

        lyrics.StartSelection(1);
        lyrics.Extend(2);
        Assert.That(lyrics.Share(), Is.True);

        Assert.That(share.Shared, Is.EqualTo(new[] { "Два\nТри\n\nСеверный ветер · Утренний трамвай" }), "the selected lines, then the artist and the title");
        Assert.That(lyrics.SelectedCount, Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheLines_FadeUnderTheHeaderAndAtTheBottom_WithoutAScrollBar()
    {
        await using var shell = OpenSynced();
        var view = shell.Get<LyricsView>("Lyrics");
        var scroller = shell.BoundsInWindow(view.Scroller);
        var top = shell.BoundsInWindow(shell.Get<Control>("LyricsFadeTop"));
        var bottom = shell.BoundsInWindow(shell.Get<Control>("LyricsFadeBottom"));

        Assert.That(view.Scroller.VerticalScrollBarVisibility, Is.EqualTo(Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden));
        Assert.That(top.Top, Is.EqualTo(scroller.Top).Within(.5), "the fade starts right under the header");
        Assert.That(bottom.Bottom, Is.EqualTo(scroller.Bottom).Within(.5));
        Assert.That(top.Height, Is.EqualTo(LyricsView.FadeHeight));
        Assert.That(shell.Get<Control>("LyricsFadeTop").IsHitTestVisible, Is.False, "the lines under it stay touchable");
    }

    private static ShellHarness OpenSynced()
    {
        var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText(null, string.Join("\n", Enumerable.Range(0, 8).Select(i => $"[00:{i * 5:00}.00]Строка {i}")));
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine7") is not null);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));
        shell.Pump();
        return shell;
    }

    private static double CentreInViewport(ShellHarness shell, int line)
    {
        var scroll = shell.Get<LyricsView>("Lyrics").Scroller;
        var control = shell.Get<Button>("LyricsLine" + line);
        return (control.TranslatePoint(new Point(0, control.Bounds.Height / 2), scroll)?.Y ?? double.NaN);
    }


    private static TextBlock Label(ShellHarness shell, int line) =>
        shell.Get<Button>("LyricsLine" + line).GetVisualDescendants().OfType<TextBlock>().First();
}
