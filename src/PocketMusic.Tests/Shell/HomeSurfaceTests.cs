using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Tests.Analysis.Sound;
using Avalonia;
using Avalonia.Automation;
using PocketMusic.Core.Playback.Journal;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Home;
using PocketMusic.Library;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.LibraryUi;
using SkiaSharp;

namespace PocketMusic.Tests.Shell;

public sealed class HomeSurfaceTests
{
    private static async Task SeedAsync(TempLibrary library)
    {
        await UiCollection.Seed(library);
        await library.Writer.ExecuteAsync(c => c.Execute($"""
            INSERT INTO generated_issue(generator, slot, issue_date, visible_from, visible_utc, state, created_at)
            VALUES ('mix', 1, '2026-03-01', '2026-03-01T04:00', 0, 'ready', 0),
                ('release_radar', 0, '2026-02-27', '2026-02-27T06:00', 0, 'ready', 0);
            INSERT INTO generated_issue_item(issue_id,pos,track_id) VALUES {MixItems("1", [1, 2, 4])},(2,0,2);
            """));
    }

    /// <summary>
    /// Items of a mix edition long enough to be shown: the given tracks first, then other tracks of the collection.
    /// </summary>
    /// <param name="issue">
    /// SQL expression of the edition ID.
    /// </param>
    /// <param name="first">
    /// The tracks the edition opens with.
    /// </param>
    /// <returns>
    /// The VALUES rows of generated_issue_item.
    /// </returns>
    private static string MixItems(string issue, int[] first)
    {
        var tracks = first.Concat(Enumerable.Range(1, 24).Except(first)).Take(EditionGenerators.MixMinimum);
        return string.Join(",", tracks.Select((track, pos) => $"({issue},{pos},{track})"));
    }

    private static HomeViewModel Model(TempLibrary library, LibraryDbWriter writer, FakeHomeSource? source = null, SoundModelInstaller? soundModel = null) =>
        new(source ?? new FakeHomeSource(), new ShellNavigator(new PageRegistry()), editions: new(writer, library.Time),
            affinities: new(writer, library.Time, library.Log.For<AffinityStore>()), clock: library.Time, soundModel: soundModel);

    [AvaloniaTest]
    public async Task EmptyShelvesTakeAtMostOneActionRow()
    {
        await using var library = await TempLibrary.CreateAsync();
        await UiCollection.Seed(library);
        using var model = Model(library, library.Writer);
        var view = new HomeView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            ShellHarness.PumpUntil(() => model.Slots.All(slot => slot.State != SlotState.Loading));
            window.UpdateLayout();
            foreach (var section in new[] { HomeSection.ForYou, HomeSection.Radar, HomeSection.Discoveries, HomeSection.Forgotten, HomeSection.Artists })
            {
                var place = ShellHarness.Find<Border>(view, "Home" + section)!;
                Assert.That(!place.IsVisible || place.Bounds.Height <= 64, Is.True, section.ToString());
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task HomeLocalizesTheSameSavedRadioAfterRecreationAndHidesTheUnavailableMoodCard()
    {
        await using var library = await TempLibrary.CreateAsync();
        await SeedAsync(library);
        var item = new ContinueItem(ResumeObjectType.MyRadio, 0, "Моё радио", null, null, 1, 0, false, 0);
        var source = new FakeHomeSource { Snapshot = new HomeSnapshot(24, [item], [], 0) };
        using var installer = new ModelServer(library).Installer(mayDownload: false);
        using var model = Model(library, library.Writer, source, installer);
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            ShellHarness.PumpUntil(() => model.Slot(HomeSection.ForYou).State == SlotState.Data);
            ShellHarness.PumpUntil(() => ShellHarness.Find<ContinueTile>(window, "ContinueTile0") is not null);
            Assert.That(AutomationProperties.GetName(ShellHarness.Find<ContinueTile>(window, "ContinueTile0")!), Does.Contain("Моё радио"));
            Assert.That(model.Slot(HomeSection.ForYou).Awaited, Does.Contain(EditionCatalog.RightNow).And.Not.Contain(EditionCatalog.WeeklyMood));
            var hints = window.GetVisualDescendants().OfType<EditionHintCard>().Select(AutomationProperties.GetName).ToArray();
            Assert.That(hints, Has.None.Contains("Настроение недели"));

            using var english = TestLanguage.Use("en");
            window.Content = new HomeView(model);
            window.UpdateLayout();
            ShellHarness.PumpUntil(() => ShellHarness.Find<ContinueTile>(window, "ContinueTile0") is not null);
            Assert.That(AutomationProperties.GetName(ShellHarness.Find<ContinueTile>(window, "ContinueTile0")!), Does.Contain("My Radio"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ShelvesBelowTheFoldAreBuiltWhileTheScreenStandsStill()
    {
        await using var library = await TempLibrary.CreateAsync();
        await SeedAsync(library);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO generated_issue(generator, slot, issue_date, visible_from, visible_utc, state, created_at)
            VALUES ('forgotten_favorites', 0, '2026-03-01', '2026-03-01T04:00', 0, 'ready', 0);
            INSERT INTO generated_issue_item(issue_id,pos,track_id) VALUES (3,0,1);
            """));
        using var model = Model(library, library.Writer);
        var view = new HomeView(model);
        var window = DesignTestApp.Show(view);
        window.Height = 300;
        try
        {
            ShellHarness.PumpUntil(() => model.IsLoaded);
            var last = ShellHarness.Find<Border>(view, "HomeForgotten")!;
            Assert.That(last.Child, Is.Null, "not all at once at the start");
            ShellHarness.RunUntil(() => last.Child is Shelf);
            Assert.That(view.Scroller.Offset.Y, Is.Zero, "nothing was scrolled");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SlowReadReservesTheSlotsBeforeTheDelayAndReducedMotionDisablesShimmer()
    {
        await using var library = await TempLibrary.CreateAsync();
        await SeedAsync(library);
        await using var slow = new LibraryDbWriter(library.Database, NullLogger<LibraryDbWriter>.Instance);
        using var model = Model(library, slow);
        var app = (App)Application.Current!;
        app.Motion.Reduce(true);
        var view = new HomeView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            double Top(string name) => ShellHarness.Find<Control>(view, name)!.TranslatePoint(default, view)!.Value.Y;
            var expected = new[] { Top("HomeRadio"), Top("HomeForYou"), Top("HomeRadar") };
            Assert.That(expected, Is.Ordered.Ascending.And.Unique);
            library.Time.Advance(TimeSpan.FromMilliseconds(149));
            window.UpdateLayout();
            Assert.That(view.GetVisualDescendants().OfType<Skeleton>().Where(s => s.IsEffectivelyVisible), Is.Empty);
            library.Time.Advance(TimeSpan.FromMilliseconds(2));
            ShellHarness.PumpUntil(() => model.Slot(HomeSection.ForYou).Skeleton &&
                model.Slot(HomeSection.Radio).Skeleton && model.Slot(HomeSection.Radar).Skeleton);
            window.UpdateLayout();
            var skeletons = view.GetVisualDescendants().OfType<Skeleton>().Where(s => s.IsEffectivelyVisible).ToArray();
            Assert.That(skeletons.Length, Is.GreaterThanOrEqualTo(4));
            Assert.That(skeletons.All(s => !s.Shimmering && !s.IsHitTestVisible), Is.True);
            Assert.That(new[] { Top("HomeRadio"), Top("HomeForYou"), Top("HomeRadar") }, Is.EqualTo(expected));
            await slow.MigrateAsync(new MigrationRunner());
            ShellHarness.PumpUntil(() => model.Slots.All(s => s.State != SlotState.Loading));
            window.UpdateLayout();
            Assert.That(view.GetVisualDescendants().OfType<Skeleton>().Where(s => s.IsEffectivelyVisible), Is.Empty);
            Assert.That(new[] { Top("HomeRadio"), Top("HomeForYou"), Top("HomeRadar") }, Is.EqualTo(expected));
            var cards = view.GetVisualDescendants().OfType<EditionCard>().ToArray();
            Assert.That(cards, Is.Not.Empty);
            foreach (var card in cards)
            {
                Assert.That(card.Opacity, Is.EqualTo(1));
                Assert.That(card.IsAnimating(Visual.OpacityProperty), Is.False);
                Assert.That(card.IsAnimating(Visual.RenderTransformProperty), Is.False);
            }
        }
        finally
        {
            app.Motion.Reduce(false);
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task RecapsKeepTheirPlaceRightAfterTheEditions()
    {
        await using var library = await TempLibrary.CreateAsync();
        using var model = Model(library, library.Writer);
        var view = new HomeView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            var sections = (Panel)ShellHarness.Find<Control>(view, "RecentShelf")!.Parent!;
            int Index(string name) => sections.Children.IndexOf(ShellHarness.Find<Control>(view, name)!);
            Assert.That(new[] { Index("HomeForgotten"), Index("RecapShelf"), Index("RecentShelf"), Index("FavoritesCard") },
                Is.EqualTo(new[] { 0, 1, 2, 4 }.Select(i => Index("HomeForgotten") + i)), "«Итоги» stand between the editions and «Недавно добавлено»");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnUnreadableRadarRetriesInPlaceAndDoesNotBreakOtherShelves()
    {
        await using var library = await TempLibrary.CreateAsync();
        await SeedAsync(library);
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE generated_issue SET issue_date='broken' WHERE id=2"));
        using var model = Model(library, library.Writer);
        var view = new HomeView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            ShellHarness.PumpUntil(() => model.Slots.All(slot => slot.State != SlotState.Loading));
            window.UpdateLayout();
            Assert.That(model.Slot(HomeSection.Radar).State, Is.EqualTo(SlotState.Error));
            var mix = view.GetVisualDescendants().OfType<EditionCard>().Single();
            var radar = ShellHarness.Find<Border>(view, "HomeRadar")!;
            Assert.That(radar.Bounds.Height, Is.InRange(48, 64));
            Assert.That(radar.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Не удалось открыть подборку"));
            await library.Writer.ExecuteAsync(c => c.Execute("UPDATE generated_issue SET issue_date='2026-02-27' WHERE id=2"));
            radar.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Повторить")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => model.Slot(HomeSection.Radar).State == SlotState.Data);
            window.UpdateLayout();
            Assert.That(radar.GetVisualDescendants().OfType<EditionCard>().Single().Tag, Is.EqualTo(model.Slot(HomeSection.Radar).Editions.Single()));
            Assert.That(view.GetVisualDescendants().OfType<EditionCard>().First(), Is.SameAs(mix));
        }
        finally { window.Close(); }
    }

    [Test]
    public async Task HomeViewModelUsesVisibleEditionsInSlotOrderAndFirstSeenTimeIsPersistent()
    {
        await using var library = await TempLibrary.CreateAsync();
        await SeedAsync(library);
        var store = new EditionStore(library.Writer, library.Time);
        using var model = Model(library, library.Writer);
        await model.ReadSectionAsync(HomeSection.ForYou);
        Assert.That(model.Slot(HomeSection.ForYou).Editions.Single().IsNew, Is.True);
        Assert.That(await store.OpenAsync(1), Is.Not.Null);
        Assert.That((await store.StateAsync(EditionCatalog.Mix, 1)).IsNew, Is.True, "a background read is not an opening");
        await store.MarkSeenAsync(1);
        var at = library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        library.Time.Advance(TimeSpan.FromHours(20));
        await store.MarkSeenAsync(1);
        await model.ReadSectionAsync(HomeSection.ForYou);
        var mix = model.Slot(HomeSection.ForYou).Editions.Single();
        Assert.That((mix.IsNew, mix.Delayed), Is.EqualTo((false, true)));
        Assert.That(library.Read(c => c.Scalar<long>("SELECT seen_at FROM generated_issue WHERE id=1")), Is.EqualTo(at));
        Assert.That((await store.HomeAsync(EditionCatalog.ReleaseRadar)).Single().IsNew, Is.True);
    }

    [Test]
    public async Task AnEmptyFridayRadarAndARunWithFewerMixesAreNotLate()
    {
        await using var library = await TempLibrary.CreateAsync();
        await SeedAsync(library);
        var store = new EditionStore(library.Writer, library.Time);
        var friday = new DateOnly(2026, 3, 6);
        library.Time.Advance(TimeSpan.FromDays(5));
        Assert.That((await store.HomeAsync(EditionCatalog.ReleaseRadar)).Single().Delayed, Is.True);
        Assert.That(await store.PublishAsync([new(EditionCatalog.ReleaseRadar, 0, friday, []) { Hint = EditionHint.NoReleases }]), Is.True);
        Assert.That((await store.StateAsync(EditionCatalog.ReleaseRadar, 0)).Hint, Is.EqualTo(EditionHint.NoReleases));
        var radar = (await store.HomeAsync(EditionCatalog.ReleaseRadar)).Single();
        Assert.That((radar.IssueId, radar.Delayed), Is.EqualTo(((long?)2, false)));

        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO generated_issue(generator,slot,issue_date,visible_from,visible_utc,state,created_at)
            VALUES ('mix',2,'2026-03-06','2026-03-06T04:00',0,'ready',0)
            """));
        await library.Writer.ExecuteAsync(c => c.Execute($"""
            INSERT INTO generated_issue_item(issue_id,pos,track_id) VALUES {MixItems("(SELECT max(id) FROM generated_issue WHERE generator = 'mix' AND slot = 2)", [])}
            """));
        var mixes = await store.HomeAsync(EditionCatalog.Mix);
        Assert.That(mixes.Select(m => m.Slot), Is.EqualTo(new[] { 2 }), "a mix of an older run does not stay beside the last one");
        Assert.That(mixes.Select(m => m.Delayed), Is.All.False);
        library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That((await store.HomeAsync(EditionCatalog.Mix)).Select(m => m.Delayed), Is.EqualTo(new[] { true }));
        library.Time.Advance(TimeSpan.FromDays(6));
        Assert.That((await store.HomeAsync(EditionCatalog.ReleaseRadar)).Single().Delayed, Is.True, "the next Friday has no run");
    }

    [AvaloniaTest]
    public void DetachedMosaicsReleaseTheirBitmapAndDiscardLateLoads()
    {
        var host = new Border();
        var image = new Image();
        var pending = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<Bitmap?>();
        HomeArtwork.Bind(image, () => pending.Task, bitmap => { image.Source = bitmap; seen.Add(bitmap); });
        var window = DesignTestApp.Show(host);
        try
        {
            host.Child = image;
            var old = pending;
            host.Child = null;
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Child = image;
            var late = new WriteableBitmap(new(8, 8), new(96, 96));
            var current = new WriteableBitmap(new(8, 8), new(96, 96));
            old.SetResult(late);
            pending.SetResult(current);
            ShellHarness.PumpUntil(() => Disposed(late) && image.Source == current);
            Assert.That(seen, Does.Not.Contain(late));
            host.Child = null;
            Assert.That(image.Source, Is.Null);
            Assert.That(Disposed(current), Is.True);
        }
        finally { window.Close(); }

        static bool Disposed(Bitmap bitmap)
        {
            try { _ = bitmap.Size; return false; }
            catch (ObjectDisposedException) { return true; }
        }
    }

    [AvaloniaTest]
    public async Task SparseArtUsesDistinctCoversAndFillsThreeCellsAndRadioUsesAThumbnail()
    {
        await using var library = await TempLibrary.CreateAsync();
        await SeedAsync(library);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES (1,'one','folder','a','image/png');
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES (2,'two','folder','b','image/png');
            UPDATE release SET artwork_id=1 WHERE id=1;
            UPDATE file SET artwork_id=2 WHERE id=1;
            """));
        var store = new EditionStore(library.Writer, library.Time);
        Assert.That(await store.CoversAsync(1), Is.EqualTo(new long[] { 1 }));
        using var image = new SKBitmap(32, 32);
        image.Erase(SKColors.Red);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var path = Path.Combine(library.Root, "cover.png");
        await File.WriteAllBytesAsync(path, png.ToArray());
        using var mosaic = SKBitmap.Decode(LibraryMosaicCache.Compose([path], SKColors.Navy));
        Assert.That(mosaic.GetPixel(70, 70).Red, Is.GreaterThan(240));
        foreach (var (x, y) in new[] { (240, 70), (70, 240), (240, 240) })
            Assert.That((int)mosaic.GetPixel(x, y).Blue, Is.EqualTo(128).Within(3));

        var source = new FakeHomeSource { Thumbnail = path };
        using var backgrounds = new BackgroundCache();
        var art = new HomeArtwork(source, backgrounds, library.Log.For<HomeArtwork>());
        using var first = await art.LoadAsync([1], Colors.Navy, 1);
        using var again = await art.LoadAsync([1], Colors.Navy, 1);
        Assert.That(first!.PixelSize, Is.EqualTo(new PixelSize(320, 320)));
        Assert.That(again!.PixelSize, Is.EqualTo(first.PixelSize));
        Assert.That(source.CoverRequests.Count, Is.EqualTo(1));
        using var radio = await art.LoadAsync([1], Colors.Navy);
        Assert.That(radio!.PixelSize, Is.EqualTo(new PixelSize(96, 96)));
        Assert.That(source.CoverRequests.All(request => !request.OnUi), Is.True);
        for (int id = 2; id <= 23; id++)
        {
            using var fill = await art.LoadAsync([1], Colors.Navy, id);
        }
        using var refreshed = await art.LoadAsync([1], Colors.Navy, 1);
        using var next = await art.LoadAsync([1], Colors.Navy, 24);
        using var newest = await art.LoadAsync([1], Colors.Navy, 25);
        var requests = source.CoverRequests.Count;
        using var retained = await art.LoadAsync([1], Colors.Navy, 1);
        using var recent = await art.LoadAsync([1], Colors.Navy, 24);
        Assert.That(source.CoverRequests.Count, Is.EqualTo(requests));
        using var evicted = await art.LoadAsync([1], Colors.Navy, 2);
        Assert.That(source.CoverRequests.Count, Is.EqualTo(requests + 1));
    }
}
