using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Home;
using PocketMusic.Imports;
using PocketMusic.Library;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

public sealed partial class LibraryScreenTests
{
    private static HomeView ShowHome(ShellHarness h)
    {
        h.Shell.SelectTab(TabId.Home);
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => h.Home.Slots.All(slot => slot.State != SlotState.Loading));
        h.Pump();
        return h.Get<HomeView>("Home");
    }

    private static EditionCard[] Cards(ShellHarness h) =>
        h.Get<Shelf>("ForYouShelf").GetVisualDescendants().OfType<EditionCard>().ToArray();

    private static void HoldHomeCard(ShellHarness h, MediaCard card)
    {
        h.Pump();
        var point = h.BoundsInWindow(card).Center;
        h.Window.MouseDown(point, MouseButton.Left);
        h.Pump();
        var feedback = card.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ItemFeedback");
        Assert.That(feedback.Bounds.Size, Is.EqualTo(card.Bounds.Size));
        ShellHarness.RunUntil(() => h.View.Sheets.IsOpen);
        h.Window.MouseUp(point, MouseButton.Left);
        h.Pump();
        Assert.That(h.View.Sheets.IsOpen, Is.True);
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.Null);
    }

    [AvaloniaTest]
    public async Task HomeHasStableSlotsVisibleThirdCardAndFridayRadarEvenWhenDiscoveriesAreLate()
    {
        await using var h = StartEditions(home: true);
        h.Library.Time.Advance(TimeSpan.FromHours(20));
        await offers.Store.PublishAsync(Enumerable.Range(1, 6).Select(n => new EditionDraft(EditionCatalog.Mix, n, Day(2), [Row(n)])).ToArray());
        await PublishAsync(EditionCatalog.OnRepeat, Day(2), 1, 2);
        await PublishAsync(EditionCatalog.FavoritesMix, Day(25, 2), 3);
        await PublishAsync(EditionCatalog.Discoveries, Day(23, 2), 4);
        h.HomeSource.Snapshot = new(24, [FakeHomeSource.Item(1, "Альбом")], [FakeHomeSource.Album(1, "Новый")], 1);
        await h.Home.RefreshAsync();
        var view = ShowHome(h);
        ShellHarness.PumpUntil(() => h.Home.Slot(HomeSection.ForYou).Editions.Count == 8 &&
            h.Home.Slot(HomeSection.Discoveries).Editions.Count == 1);
        h.Pump();
        string?[] Order() => h.Get<StackPanel>("HomeSections").Children.Where(c => c.IsVisible).Select(c => c.Name).ToArray();
        var order = Order();
        Assert.That(order, Is.EqualTo(new[] { "HomeRadio", "ContinueSection", "HomeForYou", "HomeRadar", "HomeDiscoveries",
            "HomeForgotten", "RecentShelf", "FavoritesCard", "HomeArtists" }));
        var titles = new[] { "Микс 1", "Микс 2", "Микс 3", "Микс 4", "Микс 5", "Микс 6", "На повторе", "Любимое, микс" };
        var cards = Cards(h);
        Assert.That(cards.Select(c => ((EditionState)c.Tag!).Title), Is.EqualTo(titles));
        Assert.That(h.BoundsInWindow(cards[0]).X, Is.EqualTo(16).Within(.5));
        Assert.That(cards[0].Bounds.Width, Is.EqualTo(160));
        Assert.That(h.BoundsInWindow(cards[2]).X, Is.InRange(310, 355));
        var shelf = h.Get<Shelf>("ForYouShelf");
        Assert.That(shelf.GetVisualDescendants().OfType<ScrollViewer>().Single().HorizontalSnapPointsType, Is.EqualTo(SnapPointsType.Mandatory));
        Assert.That(AutomationProperties.GetHeadingLevel(Find<TextBlock>(shelf, t => t.Text == "Подборки для вас")!), Is.EqualTo(2));
        Assert.That(AutomationProperties.GetName(cards[2]), Is.EqualTo("Подборка „Микс 3“, новый выпуск, обновлено сегодня"));
        Assert.That(ControlAutomationPeer.CreatePeerForElement(cards[2]).GetChildren(), Is.Empty);
        Assert.That(h.Find<Shelf>("ArtistsShelf"), Is.Null);
        Assert.That(h.Home.Slot(HomeSection.Discoveries).Editions.Single().Delayed, Is.True);
        h.Library.Time.Advance(TimeSpan.FromDays(4));
        await PublishAsync(EditionCatalog.Mix, Day(6), 4, [Row(10)]);
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(6), 5, 6);
        ShellHarness.PumpUntil(() => h.Home.Slot(HomeSection.Radar).State == SlotState.Data &&
            h.Home.Slot(HomeSection.ForYou).Editions.Any(s => s.Day == Day(6)));
        h.Pump();
        Assert.That(Cards(h).Select(c => ((EditionState)c.Tag!).Title), Is.EqualTo(titles));
        Assert.That(Order(), Is.EqualTo(order));
        view.Scroller.Offset = new(0, 500);
        h.Pump();
        Assert.That(Texts(h.Get<Shelf>("RadarShelf")), Does.Contain("Новый выпуск").And.Contain("Радар релизов · пт"));
        Assert.That(Texts(h.Get<Shelf>("DiscoveriesShelf")), Does.Contain("обновление задержалось"));
        var header = h.Get<RootHeader>("HomeHeader");
        Assert.That(header.IsHitTestVisible, Is.False);
        var y = h.BoundsInWindow(shelf).Y;
        view.Scroller.Offset = new(0, 490);
        h.Pump();
        Assert.That(header.IsHitTestVisible, Is.True);
        Assert.That(h.BoundsInWindow(shelf).Y - y, Is.EqualTo(10).Within(1));
        DesignResourceTests.AssertSharedRows(view);
    }

    [AvaloniaTest]
    public async Task HomeOpensThatMixAndMarksOnlyThatIssueAsSeen()
    {
        await using var h = StartEditions(home: true);
        await offers.Store.PublishAsync([new(EditionCatalog.Mix, 1, Day(1), [Row(1)]), new(EditionCatalog.Mix, 2, Day(1), [Row(2)])]);
        ShowHome(h);
        ShellHarness.PumpUntil(() => Cards(h).Length == 2);
        h.Tap(Cards(h)[1]);
        h.View.FinishTransitions();
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.InstanceOf<EditionRef>());
        var page = Page(h);
        Assert.That(Button(page, "Играть").IsEnabled, Is.True);
        Assert.That(Button(page, "Перемешать").IsEnabled, Is.True);
        Assert.That(Button(page, "Сохранить как плейлист").IsEnabled, Is.True);
        ShellHarness.PumpUntil(() => h.Library.Count("SELECT count(*) FROM generated_issue WHERE seen_at IS NOT NULL") == 1);
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => h.Home.Slot(HomeSection.ForYou).Editions.Last().IsNew == false);
        h.Pump();
        Assert.That(AutomationProperties.GetName(Cards(h)[0]), Does.Contain("новый выпуск"));
        Assert.That(AutomationProperties.GetName(Cards(h)[1]), Does.Not.Contain("новый выпуск"));
    }

    [AvaloniaTest]
    public async Task HomeHoldSavesWithoutReadingThenStartsAndMarksTheIssue()
    {
        await using var h = StartEditions(home: true);
        await PublishAsync(EditionCatalog.Mix, Day(1), 2, [Row(1), Row(2)]);
        ShowHome(h);
        ShellHarness.PumpUntil(() => Cards(h).Length == 1);
        HoldHomeCard(h, Cards(h).Single());
        Assert.That(SheetRows(h), Is.EqualTo(new[] { "Играть", "Перемешать", "Сохранить как плейлист" }));
        h.Click(Button(h.View.Sheets, "Сохранить как плейлист"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "Сохранено");
        Assert.That(h.Library.Count("SELECT count(*) FROM playlist WHERE kind = 'manual'"), Is.EqualTo(1));
        Assert.That(h.Home.Slot(HomeSection.ForYou).Editions.Single().IsNew, Is.True);
        HoldHomeCard(h, Cards(h).Single());
        h.Click(Button(h.View.Sheets, "Играть"));
        ShellHarness.PumpUntil(() => !h.Home.Slot(HomeSection.ForYou).Editions.Single().IsNew);
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(Texts(Cards(h).Single()), Does.Not.Contain("Новый выпуск"));
        HoldHomeCard(h, Cards(h).Single());
        h.Click(Button(h.View.Sheets, "Перемешать"));
        ShellHarness.PumpUntil(() => h.Playback.LastContext.Shuffle);
        Assert.That(h.Playback.LastContext.Shuffle, Is.True);
    }

    [AvaloniaTest]
    public async Task HomeMenuDiscoverySkipAndContinueKeepAttributionWithoutAnExposure()
    {
        await using var h = StartEditions(home: true);
        await PublishAsync(EditionCatalog.Discoveries, Day(23, 2), 1, 2);
        var home = ShowHome(h);
        home.Scroller.Offset = new(0, 620);
        h.Pump();
        var shelf = h.Get<Shelf>("DiscoveriesShelf");
        ShellHarness.PumpUntil(() => shelf.GetVisualDescendants().OfType<EditionCard>().Any());
        HoldHomeCard(h, shelf.GetVisualDescendants().OfType<EditionCard>().Single());
        h.Click(Button(h.View.Sheets, "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.LastContext is not null);
        var context = h.Playback.LastContext!;
        var entry = PlaybackQueue.Empty.Start(context, new HashSet<long>(), true, 1).Current!;
        var origin = entry.EffectiveOrigin;
        Assert.That(origin.SurfaceId, Does.StartWith("issue:"));
        Assert.That(h.Library.Count("SELECT count(*) FROM exposure"), Is.Zero);

        var journal = new PlayEventRepository(h.Library.Writer);
        async Task<long> Record(QueueOrigin from, bool skip)
        {
            var id = await journal.InsertOpenAsync(new(entry.TrackId, 0, from.SurfaceType, 1000, 0, 200000, 0,
                from.SurfaceType, from.SurfaceId, "user", EventRoute.Speaker, null, null, from.ExposureId,
                ListId: from.ListId, ListRow: from.ListRow));
            var played = skip ? 10000 : 200000;
            await journal.CloseAsync(id, 1000 + played, played, played, skip ? PlayEndReason.SkipNext : PlayEndReason.Completed);
            return id;
        }

        var skipped = await Record(origin, true);
        Assert.That(h.Library.Read(c => c.Scalar<double>("SELECT signal_factor FROM play_event WHERE id=@id", ("@id", skipped))),
            Is.EqualTo(0.6).Within(1e-9));
        await Record(origin with { ListId = null, ListRow = null }, false);
        await Record(new QueueOrigin(PlaybackSurfaces.Continue, origin.SurfaceId), false);
        Assert.That(h.Library.Count("""
            SELECT count(*) FROM play_event WHERE rec_surface='discoveries' AND exposure_id IS NULL
                AND list_id LIKE 'playlist:%' AND list_row=0
            """), Is.EqualTo(3));
        var history = await actions.Catalogue.List(new(Section.History, new(ListSort.LastPlayed))).GetPageAsync(0);
        var playlistId = h.Library.Read(c => c.Scalar<long>("SELECT playlist_id FROM generated_issue WHERE generator='discoveries'"));
        Assert.That(history, Has.Count.EqualTo(1));
        Assert.That((history[0].Kind, history[0].Id, history[0].Title, history[0].Tracks),
            Is.EqualTo((Section.Playlists, playlistId, EditionCatalog.Discoveries.Title, 2)));

        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE generated_issue SET playlist_id=NULL"));
        await Record(new QueueOrigin(PlaybackSurfaces.Continue, origin.SurfaceId), false);
        Assert.That(h.Library.Count("SELECT count(*) FROM play_event WHERE rec_surface='discoveries' AND list_id IS NULL"), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task HomeAllOpensEachShelfsOwnDestination()
    {
        await using var h = StartEditions(home: true);
        await PublishAsync(EditionCatalog.Mix, Day(1), 1, [Row(1)]);
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 2);
        await PublishAsync(EditionCatalog.Discoveries, Day(23, 2), 3);
        await PublishAsync(EditionCatalog.ForgottenFavorites, Day(23, 2), 4);
        var home = ShowHome(h);
        foreach (var (name, destination, offset) in new (string, NavRef, int)[]
        {
            ("ForYouShelf", new EditionsRef(), 0),
            ("RadarShelf", new EditionRef(EditionCatalog.ReleaseRadar.Generator), 360),
            ("DiscoveriesShelf", new EditionRef(EditionCatalog.Discoveries.Generator), 620),
            ("ForgottenShelf", new EditionRef(EditionCatalog.ForgottenFavorites.Generator), 840),
        })
        {
            home.Scroller.Offset = new(0, offset);
            h.Pump();
            var all = Button(h.Get<Shelf>(name), "Все");
            Assert.That(all.IsEffectivelyVisible, Is.True);
            h.Click(all);
            h.View.FinishTransitions();
            Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(destination));
            h.Shell.HandleBack();
            h.View.FinishTransitions();
        }
    }

    [AvaloniaTest]
    public async Task HomeRadioPageRequiresRecommendationServices()
    {
        await using var h = Start();
        EditionPages.Register(h.Navigator.Pages, services);
        Assert.That(h.Navigator.Pages.CanCreate(new MyRadioRef("На основе вашей коллекции")), Is.False);
        Assert.That(h.Navigator.Pages.CanCreate(new EditionsRef()), Is.True);
    }

    [AvaloniaTest]
    public async Task HomeRadioHasTwoActionsAndItsOwnSliderAndHidesWhenNothingIsPlayable()
    {
        await using var h = StartEditions(home: true);
        var view = ShowHome(h);
        var open = h.Get<Button>("OpenMyRadio");
        var play = h.Get<Button>("PlayMyRadio");
        Assert.That(h.BoundsInWindow(open).Size, Is.EqualTo(new Size(328, 112)));
        Assert.That(play.Bounds.Size, Is.EqualTo(new Size(56, 56)));
        Assert.That(play.Background, Is.InstanceOf<ISolidColorBrush>());
        Assert.That(((ISolidColorBrush)play.Background!).Color.A, Is.EqualTo(255));
        Assert.That(play.CornerRadius, Is.EqualTo(new CornerRadius(28)));
        Assert.That(AutomationProperties.GetName(open), Is.EqualTo("Моё радио, на основе вашей коллекции, открыть"));
        Assert.That(AutomationProperties.GetName(play), Is.EqualTo("Играть Моё радио"));
        Assert.That(view.GetVisualDescendants().OfType<RadioCard>().Single().Children.OfType<Button>(), Is.EqualTo(new[] { open, play }));
        foreach (var (name, label) in new[] { ("StatisticsButton", "Статистика"), ("SettingsButton", "Настройки"), ("HomeMenuButton", "Ещё") })
        {
            var button = h.Get<Button>(name);
            Assert.That(button.Bounds.Size, Is.EqualTo(new Size(48, 48)));
            Assert.That(AutomationProperties.GetName(button), Is.EqualTo(label));
        }
        h.Tap(play);
        ShellHarness.PumpUntil(() => h.Mini.IsVisible);
        Assert.That(h.Mini.IsVisible, Is.True);
        Assert.That(h.Session.Queue.Source?.Type, Is.EqualTo("my_radio"));
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.Null);
        h.Tap(open);
        h.View.FinishTransitions();
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.InstanceOf<MyRadioRef>());
        var page = h.Shell.SelectedTab.Stack.Top.GetOrCreateView();
        Assert.That(Texts(page), Does.Contain("На основе вашей коллекции"));
        Find<Slider>(page, _ => true)!.Value = 80;
        Assert.That(h.Recommendations!.Settings.Get(RecommendationSettings.Novelty), Is.EqualTo(80));
        h.Click(Button(page, "Играть"));
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        h.HomeSource.Snapshot = new(1, [], [FakeHomeSource.Album(1, "Недоступно")], 0) { HasPlayable = false };
        await h.Home.RefreshAsync();
        h.Pump();
        Assert.That(h.Get<Control>("HomeEmpty").IsEffectivelyVisible, Is.True);
        Assert.That(h.Get<Control>("HomeRadio").IsVisible || h.Get<Control>("HomeForYou").IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task HomeHintsOpenImportAndLibraryArtistsAndLeaveHistoryOnlyHintsWithoutButtons()
    {
        await using var h = StartEditions(home: true);
        h.Navigator.Pages.Register<HistoryImportRef>(target => target, _ => new Panel());
        var home = ShowHome(h);
        Assert.That(Texts(home), Does.Contain("Послушайте немного, и здесь появятся миксы"));
        h.Click(Button(home, "Импорт истории"));
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.InstanceOf<HistoryImportRef>());
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        home = ShowHome(h);
        Assert.That(Texts(home), Does.Contain("Подпишитесь на исполнителей, чтобы видеть их новинки"));
        home.Scroller.ScrollToEnd();
        h.Pump();
        Assert.That(Texts(home), Does.Contain("Здесь появятся треки, которые вы ещё не слушали")
            .And.Contain("Появится, когда накопится история за несколько месяцев").And.Contain("Здесь появятся радио ваших исполнителей"));
        foreach (var name in new[] { "ForgottenShelf", "ArtistsShelf" })
            Assert.That(Find<Button>(h.Get<Shelf>(name), _ => true), Is.Null);
        h.Click(Button(h.Get<Shelf>("DiscoveriesShelf"), "Открыть"));
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new EditionRef(EditionCatalog.Discoveries.Generator)));
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        home = ShowHome(h);
        h.Click(Button(home, "Исполнители"));
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
        Assert.That(((LibraryScreenModel)h.Shell.SelectedTab.Stack.Root.ViewModel).RootSection, Is.EqualTo(Section.Artists));
    }

    [AvaloniaTest]
    public async Task HomeUsesPositiveArtistAffinityAndTheArtistSeedAndShowsTheSourceOnMiniPlayer()
    {
        await using var h = StartEditions(home: true);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_genre (track_id, genre) SELECT id, 'рок' FROM track"));
        foreach (var id in new long[] { 1, 2, 3 })
            await new FeedbackRepository(h.Library.Writer).InsertAsync(FeedbackTargetType.Recording, id, FeedbackKind.Like,
                h.Library.Time.GetUtcNow().ToUnixTimeMilliseconds(), "test", id);
        h.Home.StopSurfaces();
        h.Home.StartSurfaces();
        var home = ShowHome(h);
        ShellHarness.PumpUntil(() => h.Home.Slot(HomeSection.Artists).Artists.Count == 2);
        Assert.That(Texts(home), Does.Contain("На основе Pearl Jam, Земфира и других"));
        home.Scroller.ScrollToEnd();
        h.Pump();
        var card = h.Get<ArtistCard>("ArtistRadioCard");
        Assert.That(card.Picture.CornerRadius, Is.EqualTo(new CornerRadius(60)));
        h.Tap(card);
        ShellHarness.PumpUntil(() => h.Mini.IsVisible);
        Assert.That(h.Session.Queue.Source?.Id, Is.EqualTo("artist:2"));
        Assert.That(h.Get<TextBlock>("MiniArtist").Text, Is.EqualTo("Играет из: Радио · Pearl Jam"));
        home.Scroller.ScrollToEnd();
        HoldHomeCard(h, card);
        Assert.That(SheetRows(h), Is.EqualTo(new[] { "Играть радио", "Открыть исполнителя" }));
        h.Click(Button(h.View.Sheets, "Открыть исполнителя"));
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new ArtistRef(2)));
    }

    [AvaloniaTest]
    public async Task HomeAtDoubleTypeWrapsLabelsAndKeepsTheNextCardVisible()
    {
        await using var h = StartEditions(home: true, scale: 2);
        await offers.Store.PublishAsync(Enumerable.Range(1, 3).Select(n =>
            new EditionDraft(EditionCatalog.Mix, n, Day(1), [Row(n)]) { Subtitle = "Земфира и другие исполнители" }).ToArray());
        h.HomeSource.Snapshot = new(24, [FakeHomeSource.Item(1, "Длинное название для двух строк"), FakeHomeSource.Item(2, "Второй")], [], 0);
        await h.Home.RefreshAsync();
        ShowHome(h);
        ShellHarness.PumpUntil(() => Cards(h).Length == 3);
        h.Pump();
        Assert.That(h.Get<UniformGrid>("ContinueTiles").Columns, Is.EqualTo(1));
        Assert.That(h.BoundsInWindow(Cards(h)[2]).Left, Is.LessThan(360));
        var detail = Find<TextBlock>(Cards(h)[0], t => t.Text?.StartsWith("Земфира") == true)!;
        Assert.That((detail.MaxLines, detail.TextTrimming), Is.EqualTo((0, TextTrimming.None)));
        Assert.That(detail.Bounds.Height, Is.GreaterThan(35));
    }
}
