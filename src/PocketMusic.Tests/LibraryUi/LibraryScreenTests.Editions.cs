using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Tests.Analysis.Sound;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Editions;
using PocketMusic.Health;
using PocketMusic.Library;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// «Подборки», the page of an edition, what can be downloaded, the radio and the smart shuffle on the screens.
/// </summary>
public sealed partial class LibraryScreenTests
{
    private static readonly Explanation Why = new(ExplanationKind.SimilarTo, "Земфира", "Pearl Jam");

    private FakeOffers offers = null!;
    private RecordingFind find = null!;
    private DiscoveryShelf shelf = null!;
    private EndlessQueue? endless;

    private ShellHarness StartEditions(int tracks = 24, bool home = false, double scale = 1, bool network = false, FakeSource[]? sources = null, bool? soundModelOffered = null)
    {
        offers = new FakeOffers();
        find = new RecordingFind();
        var h = Start(tracks, scale: scale, recommendations: true, network: network, radio: Radio, configureRoots: (shell, roots) =>
        {
            var library = shell.Library;
            if (sources is not null)
            {
                var index = new FakeIndexStatus();
                var search = new SearchService(library.Database, index, NullLogger<SearchService>.Instance);
                var history = new SearchHistory(library.Writer, library.Database, library.Time);
                SearchPages.Root(roots, new SearchViewModel(search, history, new TestSearchHost(shell), shell.Playback, index,
                    shell.Playback.Clock, online: OnlineRig.Create(library, sources), settings: shell.Settings));
            }
            if (!home) return;
            shell.Home = new Home.HomeViewModel(shell.HomeSource, shell.Navigator, library: actions, recommendations: shell.Recommendations,
                editions: offers.Store, affinities: new(library.Writer, library.Time, library.Log.For<AffinityStore>()), clock: library.Time,
                artwork: new(shell.HomeSource, services.GetRequiredService<BackgroundCache>(), library.Log.For<Home.HomeArtwork>()),
                soundModel: services.GetService<SoundModelInstaller>());
            ShellRoots.Register(roots, shell.Home);
        }, register: (shell, collection) =>
        {
            var library = shell.Library;
            if (soundModelOffered is { } offered)
                collection.AddSingleton(_ => new ModelServer(library).Installer(mayDownload: offered));
            var store = shell.Editions;
            offers.Store = store;
            var services = new PocketMusic.Core.Metadata.Outbound.ExternalServices(new HookedSettings(), library.Writer);
            shelf = new DiscoveryShelf(library.Writer, store, new AffinityStore(library.Writer, library.Time, NullLogger<AffinityStore>.Instance),
                new(library.Writer, services, library.Time), services, [], new FakeNetwork(), library.Time, NullLogger<DiscoveryShelf>.Instance);
            collection.AddSingleton<BackgroundCache>().AddSingleton(typeof(ILogger<>), typeof(NullLogger<>)).AddSingleton(store).AddSingleton(shelf).AddSingleton(services).AddSingleton(library.Events)
                .AddSingleton<TimeProvider>(library.Time).AddSingleton<INavigator>(shell.Navigator).AddSingleton<IHealthNavigation>(find).AddSingleton(actions.Radio!)
                .AddSingleton(shell.Session).AddSingleton(shell.Recommendations!.Reactions)
                .AddSingleton(new OfferActions(offers, shell.Snackbars, shell.Navigator, NullLogger<OfferActions>.Instance));
        });
        EditionPages.Register(h.Navigator.Pages, services!);
        h.Navigator.Pages.Register<NetworkArtistRef>(target => target, _ => new Panel { Name = "ArtistPage" });
        h.Navigator.Pages.Register<DiscographyAlbumRef>(target => target, _ => new Panel { Name = "ReleasePage" });
        return h;
    }

    [AvaloniaTest]
    [TestCase(false, "Анализ звучания недоступен")]
    [TestCase(true, "Появится после недели прослушиваний с анализом звучания")]
    public async Task WeeklyMoodDescribesModelAvailabilityOnBothEditionPages(bool offered, string expected)
    {
        await using var h = StartEditions(soundModelOffered: offered);
        h.Library.Time.Advance(TimeSpan.FromHours(20));
        await PublishAsync(EditionCatalog.WeeklyMood, Day(2), 0, [], hint: EditionHint.NoSoundOfWeek);
        Assert.That(h.Navigator.Open(new EditionsRef()), Is.True);
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => h.Find<SettingsRow>("Edition.weekly_mood.0") is not null);
        var row = h.Get<SettingsRow>("Edition.weekly_mood.0");
        Assert.That(row.Description, Is.EqualTo(expected));

        h.Click((Button)row.FocusTarget);
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Texts(Page(h)).Contains(expected));
        if (!offered)
            Assert.That(Texts(Page(h)), Has.None.Contains("Появится после недели"));
    }

    private RadioActions Radio(ShellHarness h)
    {
        var library = h.Library;
        var graph = h.Recommendations!.Graph!;
        var settings = new Settings.TestSettingsStore();
        var recommender = new RecommendationService(library.Writer, new AffinityStore(library.Writer, library.Time, NullLogger<AffinityStore>.Instance), graph, settings, library.Time,
            NullLogger<RecommendationService>.Instance);
        endless = new EndlessQueue(h.Playback, recommender, h.Recommendations.Exposures, h.Recommendations.Reactions, settings, NullLogger<EndlessQueue>.Instance);
        return new RadioActions(endless, h.Snackbars, NullLogger<RadioActions>.Instance);
    }

    private static DraftRow Row(long track) => new(new ExposureEntry("library", 1, null, Why, track), track);

    // A mix shorter than EditionGenerators.MixMinimum is not shown, so the given tracks are followed by others.
    private static DraftRow[] MixRows(params long[] first) =>
        [.. first.Concat(Enumerable.Range(1, 24).Select(t => (long)t).Except(first)).Take(EditionGenerators.MixMinimum).Select(Row)];

    private Task PublishAsync(EditionList list, DateOnly day, params long[] tracks) => PublishAsync(list, day, 0, [.. tracks.Select(Row)]);

    private async Task PublishAsync(EditionList list, DateOnly day, int slot, IReadOnlyList<DraftRow> rows, string? subtitle = null, EditionHint? hint = null, bool cold = false) =>
        Assert.That(await offers.Store.PublishAsync([new EditionDraft(list, slot, day, rows) { Subtitle = subtitle, Hint = hint, ColdStart = cold }]), Is.True);

    private static EditionView Page(ShellHarness h) => (EditionView)h.Shell.SelectedTab.Stack.Top.GetOrCreateView();

    private static EditionView Open(ShellHarness h, EditionRef target, Func<EditionView, bool>? ready = null)
    {
        Assert.That(h.Navigator.Open(target), Is.True);
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Page(h) is { } page && (ready?.Invoke(page) ?? Find<TrackRow>(page, _ => true) is not null));
        h.Pump();
        return Page(h);
    }

    private static string[] Texts(Control root) => root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Text!).ToArray();

    private static Button Named(Control root, string name) => Find<Button>(root, b => b.Name == name) ?? throw new AssertionException($"No button «{name}»");

    // The first of March 2026 is a Sunday.
    private static DateOnly Day(int day, int month = 3) => new(2026, month, day);

    [AvaloniaTest]
    public async Task AnEditionShowsItsTracksWithReasonsTheNextDayAndItsButtons()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.Mix, Day(1), 2, MixRows(), "Рок · Pearl Jam и Земфира");

        // The only mix shown is the first one, whatever its slot.
        var page = Open(h, new EditionRef(EditionCatalog.Mix.Generator, 2));

        Assert.That(Texts(page), Does.Contain("Микс 1").And.Contain("Рок · Pearl Jam и Земфира").And.Not.Contain("Микс 2"));
        Assert.That(Find<TextBlock>(page, t => t.Name == "EditionInfo")!.Text, Is.EqualTo("1 марта · Обновится завтра\n "));
        Assert.That(page.GetVisualDescendants().OfType<TrackRow>().Select(r => Find<Button>(r, b => b.Name == "TrackRowInlineAction")).OfType<Button>().Select(b => AutomationProperties.GetName(b)),
            Is.Not.Empty.And.All.StartsWith("Почему этот трек"));
        Assert.That(Button(page, "Сохранить как плейлист").IsEffectivelyEnabled, Is.True);
        Assert.That(Find<Button>(page, b => b.Name == "EditionPrevious"), Is.Null, "the first edition has none");

        h.Click(Button(page, "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.State.Queue.Current is not null);
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(Enumerable.Range(1, 15).Select(i => (long)i)));
        Assert.That(h.Playback.LastContext.ListRows, Is.EqualTo(Enumerable.Range(0, 15)));
        Assert.That(h.Playback.LastContext.Source, Is.EqualTo(new QueueSource("mix", "issue:1", "slot:2")));
        ShellHarness.PumpUntil(() => h.NowPlaying.SourceTarget is not null);
        Assert.That(h.NowPlaying.PlayingFrom, Is.EqualTo("Играет из подборки „Микс 1“"));
        Assert.That(h.NowPlaying.SourceTarget, Is.InstanceOf<EditionRef>());

        h.Click(Button(page, "Перемешать"));
        ShellHarness.PumpUntil(() => h.Playback.LastContext!.Shuffle);
        Assert.That(h.Playback.LastContext.Shuffle, Is.True);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task OnAComputer_WhyATrackIsInAMixStandsInItsMenu_NotInItsRow(bool playlist)
    {
        HostFeatures.Current = new(IsPhone: false);
        try
        {
            await using var h = StartEditions();
            Control page;
            if (playlist)
            {
                await h.Library.Writer.ExecuteAsync(c =>
                {
                    c.Execute("INSERT INTO playlist(id,name,name_norm,kind,source,created_at,modified_at) VALUES(50,'Микс 1','микс 1','generated',@mix,1,7)", ("@mix", RecommendationSurfaces.Mix));
                    c.Execute("INSERT INTO playlist_item(playlist_id,pos,track_id,reason_json) VALUES(50,0,1,@reason)", ("@reason", new Explanation(ExplanationKind.MemberOf, "Земфира", "Pearl Jam").ToJson()));
                });
                Assert.That(h.Navigator.Open(new PlaylistRef(50)), Is.True);
                h.View.FinishTransitions();
                page = Screen(h);
            }
            else
            {
                await PublishAsync(EditionCatalog.Mix, Day(1), 0, MixRows());
                page = Open(h, new EditionRef(EditionCatalog.Mix.Generator));
            }

            TrackRow? row = null;
            ShellHarness.PumpUntil(() => (row = Find<TrackRow>(page, r => r.TrackId is not null)) is not null);
            Assert.That(Find<Button>(page, b => b.Name == "TrackRowInlineAction"), Is.Null);

            h.Click(Find<Button>(row!, b => AutomationProperties.GetName(b)?.StartsWith("Ещё", StringComparison.Ordinal) == true)!);
            Button? why = null;
            ShellHarness.PumpUntil(() => (why = Find<Button>(h.View.Sheets, b => AutomationProperties.GetName(b) == "Почему этот трек")) is not null);
            h.Click(why!);
            ShellHarness.PumpUntil(() => Find<TextBlock>(h.View.Sheets, t => t.Name == "WhyReason") is not null);
        }
        finally
        {
            HostFeatures.Current = new();
        }
    }

    [AvaloniaTest]
    public async Task MixesAfterAGapAreNumberedWithoutOneOnHomeOnTheirPageInThePlayerAndInTheHistory()
    {
        await using var h = StartEditions(home: true);
        h.Library.Time.Advance(TimeSpan.FromHours(20));

        // The second mix gathered too few tracks: its slot stays free, and the mixes after it close the gap.
        Assert.That(await offers.Store.PublishAsync([.. new[] { 1, 3, 4 }.Select(n => new EditionDraft(EditionCatalog.Mix, n, Day(2), MixRows(n)))]), Is.True);
        ShowHome(h);
        ShellHarness.PumpUntil(() => Cards(h).Length == 3);
        h.Pump();
        var cards = Cards(h);
        Assert.That(cards.Select(c => (((EditionState)c.Tag!).Slot, ((EditionState)c.Tag!).Title)), Is.EqualTo(new[] { (1, "Микс 1"), (3, "Микс 2"), (4, "Микс 3") }));
        Assert.That(Texts(cards[1]), Does.Contain("Микс 2"));

        h.Click(cards[1]);
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Page(h) is { } opened && Find<TrackRow>(opened, _ => true) is not null);
        var page = Page(h);
        Assert.That(Texts(page), Does.Contain("Микс 2").And.Not.Contain("Микс 3"));
        h.Click(Button(page, "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.State.Queue.Current is not null);
        var issue = ((EditionState)cards[1].Tag!).IssueId;
        Assert.That(h.Playback.LastContext!.Source, Is.EqualTo(new QueueSource("mix", $"issue:{issue}", "slot:3")), "the queue keeps the slot");
        ShellHarness.PumpUntil(() => h.NowPlaying.SourceTarget is not null);
        Assert.That(h.NowPlaying.PlayingFrom, Is.EqualTo("Играет из подборки „Микс 2“"));

        // A listen of the mix stands in «Недавно слушали» under its playlist, which is called so as well.
        var origin = h.Playback.State.Queue.Current!.EffectiveOrigin;
        var journal = new PlayEventRepository(h.Library.Writer);
        var listen = await journal.InsertOpenAsync(new(h.Playback.State.Queue.Current.TrackId, 0, origin.SurfaceType, 1000, 0, 200000, 0,
            origin.SurfaceType, origin.SurfaceId, "user", EventRoute.Speaker, null, null, origin.ExposureId, ListId: origin.ListId, ListRow: origin.ListRow));
        await journal.CloseAsync(listen, 201000, 200000, 200000, PlayEndReason.Completed);
        var history = (await actions.Catalogue.List(new(Section.History, new(ListSort.LastPlayed, true))).GetPageAsync(0)).Single(r => r.Kind == Section.Playlists);
        Assert.That(history.Title, Is.EqualTo("Микс 2"));
        Assert.That((await actions.ObjectAsync(new PlaylistRef(history.Id)))!.Title, Is.EqualTo("Микс 2"));

        // The search of the history finds it by the number it is shown by, not by the one of its slot.
        Assert.That((await Search("Микс 2")).Select(r => r.Id), Is.EqualTo(new[] { history.Id }));
        Assert.That(await Search("Микс 3"), Is.Empty);

        async Task<IReadOnlyList<ListRow>> Search(string query) =>
            [.. (await actions.Catalogue.List(new(Section.History, new(ListSort.LastPlayed, true), Query: query)).GetPageAsync(0)).Where(r => r.Kind == Section.Playlists)];
    }

    [AvaloniaTest]
    public async Task AQuickTripAwayInterruptsTheExposureOfAnEdition()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), 1, 2);
        var page = Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));
        page.Watcher.Observe();
        h.Library.Time.Advance(TimeSpan.FromMilliseconds(700));
        Assert.That(h.Navigator.Open(new AlbumRef(1)), Is.True);
        h.Library.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.That(h.Shell.HandleBack(), Is.True);
        h.View.FinishTransitions();
        page.Watcher.Observe();
        h.Library.Time.Advance(TimeSpan.FromMilliseconds(700));
        page.Watcher.Observe();
        Assert.That(await Count(), Is.Zero);
        h.Library.Time.Advance(TimeSpan.FromMilliseconds(400));
        page.Watcher.Observe();
        Assert.That(await Count(), Is.Positive);

        Task<long> Count() => h.Library.Writer.ExecuteAsync(c => c.Scalar<long>("SELECT count(*) FROM exposure"));
    }

    [AvaloniaTest]
    public async Task RowsOfAnEditionCountAsShownAfterASecond()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), [.. Enumerable.Range(1, 24).Select(i => (long)i)]);
        var page = Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));

        page.Watcher.Observe();
        h.Library.Time.Advance(TimeSpan.FromSeconds(1));
        page.Watcher.Observe();

        ShellHarness.PumpUntil(() => Rows(h, "SELECT count(*) FROM exposure") > 0);
        Assert.That(Rows(h, "SELECT count(*) FROM exposure WHERE surface = 'on_repeat'"), Is.InRange(3, 14), "only the rows between the edges of the screen");
        Assert.That(Rows(h, "SELECT count(*) FROM exposure WHERE track_id = 24"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task AnOpenEditionDoesNotChangeWhenTheNextOneComesOut()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), 1, 2);
        var page = Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));
        var model = (EditionViewModel)h.Shell.SelectedTab.Stack.Top.ViewModel;

        h.Library.Time.Advance(TimeSpan.FromHours(17));
        await PublishAsync(EditionCatalog.OnRepeat, Day(2), 3, 4, 5);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        await model.Pending;
        Assert.That(model.Items.OfType<TrackItem>().Select(i => i.Row.TrackId), Is.EqualTo(new long?[] { 1, 2 }));

        h.Shell.HandleBack();
        h.View.FinishTransitions();
        page = Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));
        model = (EditionViewModel)h.Shell.SelectedTab.Stack.Top.ViewModel;
        Assert.That(model.Items.OfType<TrackItem>().Select(i => i.Row.TrackId), Is.EqualTo(new long?[] { 3, 4, 5 }));

        h.Click(Named(page, "EditionPrevious"));
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Find<TextBlock>(Page(h), t => t.Name == "EditionInfo")?.Text?.StartsWith("1 марта", StringComparison.Ordinal) == true);
        Assert.That(Find<TextBlock>(Page(h), t => t.Name == "EditionInfo")!.Text, Is.EqualTo("1 марта\n "), "an old edition has its day and no next one");
        Assert.That(Texts(Page(h)), Does.Contain("Song 000001"));
    }

    [AvaloniaTest]
    public async Task ALateEditionSaysThatTheUpdateIsDelayed()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.Discoveries, Day(23, 2), 0, [Row(1)], cold: true);
        h.Library.Time.Advance(TimeSpan.FromHours(20));

        var page = Open(h, new EditionRef(EditionCatalog.Discoveries.Generator));

        Assert.That(Find<TextBlock>(page, t => t.Name == "EditionInfo")!.Text, Is.EqualTo("23 февраля · Обновление задержалось\nПодборки станут точнее через несколько дней"));
    }

    [AvaloniaTest]
    public async Task TheFirstMixesByTheSoundSayItOnTheirPageAndCard()
    {
        await using var h = StartEditions();
        Assert.That(await offers.Store.PublishAsync([new EditionDraft(EditionCatalog.Mix, 1, Day(1), MixRows(1))
        {
            Subtitle = "Shoegaze · Dream Pop · Pearl Jam", Facet = ("test", [1, 0]), FirstBySound = true,
        }]), Is.True);

        var page = Open(h, new EditionRef(EditionCatalog.Mix.Generator, 1));

        Assert.That(Find<TextBlock>(page, t => t.Name == "EditionSubtitle")!.Text, Is.EqualTo("Shoegaze · Dream Pop · Pearl Jam"));
        Assert.That(Find<TextBlock>(page, t => t.Name == "EditionInfo")!.Text, Does.EndWith("\nМиксы теперь собираются по звучанию"));
        var state = (await offers.Store.HomeAsync(EditionCatalog.Mix)).Single();
        var card = new EditionCard(state, Day(1), false);
        var window = DesignTestApp.Show(card);
        try
        {
            Assert.That(Texts(card), Does.Contain("Миксы теперь собираются по звучанию"));
            Assert.That(AutomationProperties.GetName(card), Does.EndWith(", миксы теперь собираются по звучанию"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SavingAnEditionMakesAPlaylistOfTheOwner()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 5, 6);
        var page = Open(h, new EditionRef(EditionCatalog.ReleaseRadar.Generator));

        h.Click(Named(page, "EditionSave"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);

        Assert.That((h.Snackbars.Current!.Text, h.Snackbars.Current.ActionLabel), Is.EqualTo(("Сохранено", "Открыть")));
        var id = Rows(h, "SELECT id FROM playlist WHERE kind = 'manual'");
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT name FROM playlist WHERE id = @id", ("@id", id))), Is.EqualTo("Радар релизов · 27 февр."));
        Assert.That((await actions.Playlists.ItemsAsync(id)).Select(i => i.Track), Is.EqualTo(new long[] { 5, 6 }));
        h.Snackbars.Current.Action!();
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new PlaylistRef(id)));
    }

    [AvaloniaTest]
    public async Task AnEditionThatStoppedInTheMiddleContinuesFromItsPage()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 5, 6);
        var issue = Rows(h, "SELECT id FROM generated_issue");
        var target = new EditionRef(EditionCatalog.ReleaseRadar.Generator, 0, issue);

        var fresh = Open(h, target);
        bool Offered(Control page) => Find<Button>(page, b => b.Name == "EditionContinue" && b.IsVisible) is not null;
        Named(fresh, "EditionSave");
        Assert.That(Offered(fresh), Is.False);
        h.Shell.SelectedTab.Stack.PopToRoot();

        resume.Items = [new(ResumeObjectType.Edition, issue, "", null, null, 6, 80_000, false, 0)];
        var page = Open(h, target);
        ShellHarness.PumpUntil(() => Offered(page));
        h.Click(Named(page, "EditionContinue"));
        Assert.That(resume.Resumed, Is.EqualTo(new[] { new ContinueObjectRef(ResumeObjectType.Edition, issue) }));
        Assert.That(resume.FeedReads, Is.Zero, "the page does not wait for the whole shelf");
        h.Shell.SelectedTab.Stack.PopToRoot();

        await h.Recommendations!.Reactions.ReactAsync(5, TasteReaction.LessLike, "mix");
        await h.Recommendations.Reactions.ReactAsync(6, TasteReaction.LessLike, "mix");
        page = Open(h, target);
        Named(page, "EditionSave");
        await actions.Resume.GetPlaceAsync(new(ResumeObjectType.Edition, issue));
        h.Pump();
        Assert.That(Offered(page), Is.False, "it does not begin with a track the owner disliked");
    }

    [AvaloniaTest]
    public async Task AMissingFileStaysGreyWithFindACopyAndIsSkipped()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), 1, 2, 3);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'trashed' WHERE id = 2"));

        var page = Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));
        var row = page.GetVisualDescendants().OfType<TrackRow>().Single(r => r.Model.Title == "Song 000002");
        Assert.That(row.Model.UnavailableReason, Is.EqualTo("Файл не найден"));
        var copy = Find<Button>(row, b => b.Name == "TrackRowInlineAction")!;
        Assert.That(AutomationProperties.GetName(copy), Is.EqualTo("Найти копию, Song 000002"));
        h.Click(copy);
        Assert.That(find.Queries, Is.EqualTo(new[] { "Земфира Song 000002" }).Or.EqualTo(new[] { "Pearl Jam Song 000002" }));

        h.Click(Button(page, "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.LastContext is not null);
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(new long[] { 1, 3 }));
    }

    [AvaloniaTest]
    public async Task ADislikedTrackIsGreyInTheEditionAndOnlyItsOwnRowPlaysIt()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), 1, 2, 3);
        await h.Recommendations!.Reactions.ReactAsync(2, TasteReaction.LessLike, "mix");
        h.Playback.Catalogue.Disliked.Add(2);

        // The rows learn from the services of the app what plays.
        var original = App.Services;
        App.Services = services!;
        try
        {
            await ShowAsync();
        }
        finally
        {
            App.Services = original;
        }

        async Task ShowAsync()
        {
            var page = Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));
            TrackRow Row(int number) => page.GetVisualDescendants().OfType<TrackRow>().Single(r => r.Model.Title == $"Song 00000{number}");
            Assert.That((Row(2).Opacity, Row(1).Opacity), Is.EqualTo((0.5, 1.0)));
            Assert.That(Row(2).Model.Subtitle, Does.StartWith("Не нравится · "));
            Assert.That(Row(2).Model.Speech, Does.Contain("не нравится, пропускается"));

            h.Click(Button(page, "Играть"));
            ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 1);
            _ = h.Playback.Next();
            ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 3);

            h.Click(Find<ItemSurface>(Row(2), _ => true)!);
            ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 2);
            ShellHarness.PumpUntil(() => Row(2).Opacity == 1);
            Assert.That((h.Session.Current?.TrackId, Row(2).State, Row(2).Opacity), Is.EqualTo((2L, TrackState.Playing, 1.0)), "the track that plays is no grey one");

            // The menu of the row takes the answer back, and the page follows.
            await h.Recommendations.ReactAsync(2, TasteReaction.LessLike, "mix");
            ShellHarness.PumpUntil(() => Row(2).Model.Disliked is null);
            Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Возвращено"));
        }
    }

    [AvaloniaTest]
    public async Task AnEditionOfNothingButDislikedTracksOffersNeitherPlayNorSave()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), 1, 2);
        await h.Recommendations!.Reactions.ReactAsync(1, TasteReaction.LessLike, "mix");
        var page = Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));
        Assert.That((Button(page, "Играть").IsEffectivelyEnabled, Find<Button>(page, b => b.Name == "EditionSave")!.IsEnabled), Is.EqualTo((true, true)));

        await h.Recommendations.Reactions.ReactAsync(2, TasteReaction.LessLike, "mix");
        ShellHarness.PumpUntil(() => !Find<Button>(page, b => b.Name == "EditionSave")!.IsEnabled);
        Assert.That((Button(page, "Играть").IsEffectivelyEnabled, Find<Button>(page, b => b.Name == "EditionSave")!.IsEnabled), Is.EqualTo((false, false)));
    }

    [AvaloniaTest]
    [TestCase(1.0)]
    [TestCase(1.3)]
    [TestCase(2.0)]
    public async Task SkeletonsStandWhereTheTracksWillAppear(double font)
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), [.. Enumerable.Range(1, 12).Select(i => (long)i)]);
        var database = new LibraryDatabase(Path.Combine(h.Library.Root, "files", "db", "library.db"));
        var slow = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
        var model = new EditionViewModel(new EditionRef(EditionCatalog.OnRepeat.Generator), new EditionStore(slow, h.Library.Time), h.Library.Time, NullLogger<EditionViewModel>.Instance);
        var view = new EditionView(model, actions);
        var window = DesignTestApp.Show(view, font: new DesignControlTests.Font(font));
        window.Height = 1200;
        try
        {
            Assert.That(model.Items, Is.Empty, "a quick reading shows no skeletons");
            ShellHarness.RunUntil(() =>
            {
                h.Library.Time.Advance(TimeSpan.FromMilliseconds(80));
                return Find<Panel>(view, p => p.Name == "EditionSkeleton") is not null;
            });
            window.UpdateLayout();
            double[] Tops<T>(string name) where T : Control => view.GetVisualDescendants().OfType<T>().Where(c => c.Name == name && c.IsEffectivelyVisible).Select(c => c.TranslatePoint(default, view)!.Value.Y).Order().Take(6).ToArray();
            var expected = Tops<Panel>("EditionSkeleton");
            Assert.That(expected, Has.Length.EqualTo(6));
            Assert.That(Button(view, "Играть").IsEffectivelyEnabled, Is.False);

            await slow.MigrateAsync(new MigrationRunner());
            await model.Pending;
            ShellHarness.PumpUntil(() => Find<TrackRow>(view, _ => true) is not null);
            window.UpdateLayout();
            var rows = Tops<TrackRow>("EditionTrack");
            Assert.That(rows, Has.Length.EqualTo(6));
            for (var i = 0; i < rows.Length; i++)
            {
                Assert.That(rows[i], Is.EqualTo(expected[i]).Within(1), "row " + i + " does not move");
            }

            Assert.That(Find<Skeleton>(view, _ => true), Is.Null);
        }
        finally
        {
            window.Close();
            await slow.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task AMixThatCannotBeRead_HasItsRetryInReachAtTheLargestFont()
    {
        await using var h = StartEditions();
        var closed = new LibraryDbWriter(new LibraryDatabase(Path.Combine(h.Library.Root, "files", "db", "library.db")), NullLogger<LibraryDbWriter>.Instance);
        await closed.DisposeAsync();
        var model = new EditionViewModel(new EditionRef(EditionCatalog.OnRepeat.Generator), new EditionStore(closed, h.Library.Time), h.Library.Time, NullLogger<EditionViewModel>.Instance);
        var view = new EditionView(model, actions);
        var window = DesignTestApp.Show(view, font: new DesignControlTests.Font(2));
        window.Height = 320;
        try
        {
            ShellHarness.PumpUntil(() => Find<Control>(view, c => c.Name == "EditionFailed") is not null);
            DesignTestApp.AssertReachable(window, Find<Control>(view, c => c.Name == "EditionFailed")!.GetVisualDescendants().OfType<Button>().First());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnOpenPageLearnsThatTheHourHasComeAndKeepsItsEdition()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.OnRepeat, Day(1), 1, 2);
        Open(h, new EditionRef(EditionCatalog.OnRepeat.Generator));
        var model = (EditionViewModel)h.Shell.SelectedTab.Stack.Top.ViewModel;
        string Info() => Find<TextBlock>(Page(h), t => t.Name == "EditionInfo")!.Text!;
        void At(double hour)
        {
            var now = h.Library.Time.GetLocalNow();
            h.Library.Time.Advance(new DateTimeOffset(2026, 3, 2, 0, 0, 0, now.Offset).AddHours(hour) - now);
        }

        Assert.That(Info(), Is.EqualTo("1 марта · Обновится завтра\n "));
        At(0.1);
        ShellHarness.PumpUntil(() => Info().Contains("сегодня", StringComparison.Ordinal));
        Assert.That(Info(), Is.EqualTo("1 марта · Обновится сегодня\n "), "past midnight");
        At(4.1);
        ShellHarness.PumpUntil(() => Info().Contains("задержалось", StringComparison.Ordinal));
        Assert.That(Info(), Is.EqualTo("1 марта · Обновление задержалось\n "), "nothing came out at four");

        await PublishAsync(EditionCatalog.OnRepeat, Day(2), 3, 4, 5);
        ShellHarness.PumpUntil(() => Info() == "1 марта\n ");
        Assert.That(Info(), Is.EqualTo("1 марта\n "), "a newer one is out");
        Assert.That(model.Items.OfType<TrackItem>().Select(i => i.Row.TrackId), Is.EqualTo(new long?[] { 1, 2 }), "the edition on the screen is the one that was opened");
    }

    [AvaloniaTest]
    public async Task TheCardsChangeAtTheHourWithoutATouch()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 5);
        h.Library.Time.Advance(new DateTimeOffset(2026, 3, 6, 3, 30, 0, TimeSpan.Zero) - h.Library.Time.GetUtcNow());
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(6), 6);
        await PublishAsync(EditionCatalog.Mix, Day(6), 1, MixRows(1), "Рок · Земфира");
        var view = new EditionsView(offers.Store, h.Navigator, h.Library.Time, NullLogger<EditionsView>.Instance);
        var window = DesignTestApp.Show(view);
        try
        {
            string? Card(string name) => Find<SettingsRow>(view, r => r.Name == "Edition." + name)?.Description;
            ShellHarness.PumpUntil(() => Card("release_radar.0") is not null);
            Assert.That(Card("release_radar.0"), Is.EqualTo("Обновится сегодня"));
            Assert.That(Card("mix.1"), Is.Null, "made, but it is not four yet");

            h.Library.Time.Advance(TimeSpan.FromMinutes(31));
            ShellHarness.PumpUntil(() => Card("mix.1") is not null);
            Assert.That(Card("mix.1"), Is.EqualTo("Рок · Земфира\nОбновится завтра"));
            Assert.That(Card("release_radar.0"), Is.EqualTo("Обновится сегодня"), "comes out at six");

            h.Library.Time.Advance(TimeSpan.FromHours(2));
            ShellHarness.PumpUntil(() => Card("release_radar.0") != "Обновится сегодня");
            Assert.That(Card("release_radar.0"), Is.EqualTo("Обновится 13 марта"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ListsThatCannotBeReadSaySoAndAreReadAgain()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 5);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("ALTER TABLE generated_issue RENAME TO broken"));
        var view = new EditionsView(offers.Store, h.Navigator, h.Library.Time, NullLogger<EditionsView>.Instance);
        var window = DesignTestApp.Show(view);
        try
        {
            ShellHarness.PumpUntil(() => Find<ErrorState>(view, state => state.IsVisible) is not null);
            await h.Library.Writer.ExecuteAsync(c => c.Execute("ALTER TABLE broken RENAME TO generated_issue"));
            Find<Button>(view, button => button.Content as string == "Повторить")!.Command!.Execute(null);
            ShellHarness.PumpUntil(() => Find<SettingsRow>(view, r => r.Name == "Edition.release_radar.0") is not null);
            Assert.That(Find<ErrorState>(view, state => state.IsVisible), Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AReleaseTheOwnerRefusedStaysInTheEditionWithoutButtons()
    {
        await using var h = StartEditions();
        var release = new ReleaseOffer(0, "mbrg:g1", "Pearl Jam", "Новый альбом") { ArtistId = 2, Date = "2026-02-20", Reason = new Explanation(ExplanationKind.NewRelease, "Pearl Jam", "Pearl Jam") };
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 0, [new DraftRow(new ExposureEntry("follow", 1, null, release.Reason), 0, release), Row(5)]);
        var page = Open(h, new EditionRef(EditionCatalog.ReleaseRadar.Generator));

        h.Click(Named(Offer(page), "OfferRefuse"));
        ShellHarness.PumpUntil(() => Texts(Offer(page)).Contains("Скрыто"));

        Assert.That(Offer(page).GetVisualDescendants().OfType<Button>().Where(b => b.Name?.StartsWith("Offer", StringComparison.Ordinal) == true), Is.Empty);
        h.Snackbars.Current!.Operation!.Undo();
        ShellHarness.PumpUntil(() => !Texts(Offer(page)).Contains("Скрыто"));
        Assert.That(Named(Offer(page), "OfferRefuse"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task AListWithNothingToShowExplainsWhyAndOpensThePreviousEdition()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.Discoveries, Day(16, 2), 7);
        await PublishAsync(EditionCatalog.Discoveries, Day(23, 2), 0, [], hint: EditionHint.EverythingHeard);

        var page = Open(h, new EditionRef(EditionCatalog.Discoveries.Generator), p => Find<EmptyState>(p, _ => true) is not null);
        Assert.That(Texts(page), Does.Contain("Всё в коллекции уже прослушано").And.Contain("Можно скачать новое"));

        h.Tap(Button(page, "Прошлый выпуск"));
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Find<TrackRow>(Page(h), _ => true) is not null);
        Assert.That(Texts(Page(h)), Does.Contain("Song 000007"));
    }

    [AvaloniaTest]
    public async Task TheListOfTheListsStandsInTheLibraryAndStartsMyRadio()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.Mix, Day(1), 1, MixRows(1), "Рок · Pearl Jam", cold: true);
        var original = App.Services;
        App.Services = services;
        try
        {
            actions.Refresh();
            ItemRow? entry = null;
            ShellHarness.RunUntil(() => (entry = Find<ItemRow>(Screen(h), r => r.Name == "EditionsEntry")) is not null);
            Assert.That(VisibleTexts(entry!), Does.Contain("Миксы"));
            Assert.That(Find<Artwork>(entry!, _ => true)!.Width, Is.EqualTo(48));
            h.Click(entry!.Surface);
        }
        finally
        {
            App.Services = original;
        }

        h.View.FinishTransitions();
        EditionsView page = null!;
        ShellHarness.PumpUntil(() => (page = (h.Shell.SelectedTab.Stack.Top.GetOrCreateView() as EditionsView)!) is not null && Find<SettingsRow>(page, r => r.Name == "Edition.mix.1") is not null);
        Assert.That(page.GetVisualDescendants().OfType<SettingsRow>().Select(r => r.Label),
            Is.EqualTo(new[] { "Моё радио", "Микс 1", "На повторе", "Любимое, микс", "Настроение недели", "Сейчас подходит", "Радар релизов", "Открытия недели", "Забытое любимое" }));
        Assert.That(Find<SettingsRow>(page, r => r.Name == "Edition.mix.1")!.Description, Is.EqualTo("Рок · Pearl Jam\nОбновится завтра"));
        Assert.That(VisibleTexts(page).Count(text => text == "Подборки станут точнее через несколько дней"), Is.EqualTo(1), "said once for the whole list");

        h.Click((Button)Find<SettingsRow>(page, r => r.Name == "MyRadio")!.FocusTarget);
        ShellHarness.PumpUntil(() => h.Session.Queue.Source?.Type == "my_radio");
        Assert.That(h.Playback.LastContext!.Source, Is.EqualTo(new QueueSource("my_radio", null, "Моё радио")));
        Assert.That(h.NowPlaying.PlayingFrom, Is.EqualTo("Играет из: Моё радио"));
    }

    [AvaloniaTest]
    public async Task EditionOfferSearchUsesTheAlbumIdentityOfItsPreviewCopy()
    {
        var original = Raws.Album("MPREb_offer", "Signal", "Pearl Jam");
        var youtube = new FakeSource { Results = _ => [original] };
        var soundCloud = new FakeSource
        {
            Id = "SoundCloud", DisplayName = "SoundCloud", Provider = OutboundProvider.SoundCloud,
            Results = _ => [original with { Id = "42", Source = "SoundCloud" }],
        };
        await using var h = StartEditions(sources: [youtube, soundCloud]);
        var release = new ReleaseOffer(0, "mbrg:offer", "Pearl Jam", "Signal")
        {
            Copy = Raws.Track("preview", "First", "Pearl Jam") with { AlbumId = original.Id },
        };
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 0,
            [new DraftRow(new ExposureEntry("follow", 1, null, Why), 0, release)]);
        var page = Open(h, new EditionRef(EditionCatalog.ReleaseRadar.Generator), view => Find<ItemRow>(view, row => row.Name == "EditionOffer") is not null);

        h.Click(Button(Offer(page), ShellTexts.More));
        h.Click(Button(h.View.Sheets, OnlineSearchTexts.FindElsewhere));
        h.View.FinishTransitions();
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
        var search = (SearchViewModel)h.Shell.SelectedTab.Stack.Root.ViewModel;
        ShellHarness.PumpUntil(() => search.Online is { Searching: false });

        Assert.That(search.Query, Is.EqualTo("Pearl Jam Signal"));
        Assert.That(search.Chip, Is.EqualTo(SearchChip.Albums));
        Assert.That(youtube.Calls, Is.EqualTo(new[] { ("Pearl Jam Signal", OutboundOperation.SourceSearch) }));
        var album = search.Online!.Albums.Single();
        Assert.That(album.AllSources.Last().Ref, Is.EqualTo(original.Ref));
        Assert.That(album.AllSources.Last().CopyOrigin, Is.EqualTo(SearchCopyReason.Opened));
    }

    [AvaloniaTest]
    public async Task TheRadarReadsAllQueuedReleasesTogetherOnOpenAndOnProgress()
    {
        await using var h = StartEditions();
        DraftRow Release(int id) => new(new ExposureEntry("follow", id, null, Why), 0,
            new ReleaseOffer(0, $"mbrg:g{id}", "Pearl Jam", $"Release {id}"));
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 0, [Release(1), Release(2), Row(5)]);
        var ids = h.Library.Read(c => c.Query("SELECT id FROM release_offer", r => r.GetInt64(0)));
        Assert.That(ids, Has.Count.EqualTo(2));
        foreach (var id in ids) await offers.Store.MarkOfferAsync(id, OfferStatus.Queued, id + 77);
        offers.Job = Job(DownloadState.Downloading, 40, 100);
        var page = Open(h, new EditionRef(EditionCatalog.ReleaseRadar.Generator));
        Assert.That(Texts(page).Count(label => label == "Скачивается 40\u00a0%"), Is.EqualTo(2));
        Assert.That(offers.Looks, Is.EqualTo(1));
        offers.Job = Job(DownloadState.Downloading, 60, 100);
        offers.RaiseDownloads();
        ShellHarness.RunUntil(() => Texts(page).Count(label => label == "Скачивается 60\u00a0%") == 2);
        Assert.That(offers.Looks, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task AReleaseOfTheRadarThatIsNotDownloadedHasItsButtonsAndBecomesATrack()
    {
        await using var h = StartEditions();
        var release = new ReleaseOffer(0, "mbrg:g1", "Pearl Jam", "Новый альбом") { ArtistId = 2, Date = "2026-02-20", Reason = new Explanation(ExplanationKind.NewRelease, "Pearl Jam", "Pearl Jam") };
        await PublishAsync(EditionCatalog.ReleaseRadar, Day(27, 2), 0, [new DraftRow(new ExposureEntry("follow", 1, null, release.Reason), 0, release), Row(5)]);

        var page = Open(h, new EditionRef(EditionCatalog.ReleaseRadar.Generator));
        var row = Offer(page);
        Assert.That(Texts(row), Does.Contain("Новый альбом"));
        Assert.That(Find<Artwork>(row, _ => true)!.Opacity, Is.LessThan(1), "a muted cover");
        Assert.That(AutomationProperties.GetName(Named(row, "OfferDownload")), Is.EqualTo("Скачать релиз: Новый альбом"));
        Assert.That(Texts(row), Does.Contain("Послушать фрагмент"));

        h.Click(Button(page, "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.LastContext is not null);
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(new long[] { 5 }), "the release is skipped");

        // No copy to listen to: the wishlist is offered at once.
        offers.HasPreview = false;
        h.Click(Named(Offer(page), "OfferPreview"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That((h.Snackbars.Current!.Text, h.Snackbars.Current.ActionLabel), Is.EqualTo(("Фрагмент не найден", "В желаемое")));
        h.Snackbars.Dismiss(h.Snackbars.Current);

        offers.Gate = new TaskCompletionSource();
        h.Click(Named(Offer(page), "OfferDownload"));
        ShellHarness.PumpUntil(() => Texts(Offer(page)).Contains("Ищем источник"));
        Assert.That(Named(Offer(page), "OfferDownload").IsEffectivelyEnabled, Is.False, "one tap, one download");
        offers.Job = Job(DownloadState.Downloading, 40, 100);
        offers.Gate.SetResult();
        ShellHarness.PumpUntil(() => Texts(Offer(page)).Contains("Скачивается 40\u00a0%"));
        Assert.That(Texts(Offer(page)), Does.Contain("Скачивается 40\u00a0%").And.None.EqualTo("Скачать релиз"));
        Assert.That(offers.Calls, Does.Contain("shown Новый альбом").And.Contain("download Новый альбом"));

        // The release arrives: its row turns into a usual one where it stands.
        // Until then its progress costs a look at the download, not at the edition.
        var model = (EditionViewModel)h.Shell.SelectedTab.Stack.Top.ViewModel;
        await model.Pending;
        var (reading, looks) = (model.Pending, offers.Looks);
        for (var i = 41; i <= 60; i++)
        {
            offers.Job = Job(DownloadState.Downloading, i, 100);
            offers.RaiseDownloads();
        }

        ShellHarness.RunUntil(() =>
        {
            // Between two states of a row the list has no row for a moment.
            h.Library.Time.Advance(TimeSpan.FromMilliseconds(100));
            return Find<ItemRow>(page, r => r.Name == "EditionOffer") is { } shown && Texts(shown).Contains("Скачивается 60\u00a0%");
        });
        Assert.That(offers.Looks - looks, Is.LessThanOrEqualTo(4), "twenty reports, a few looks");
        Assert.That(model.Pending, Is.SameAs(reading), "the edition was not read again");

        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE release_offer SET owned_track_id = 6"));
        offers.Job = Job(DownloadState.Imported, 100, 100);
        offers.RaiseDownloads();
        ShellHarness.RunUntil(() =>
        {
            h.Library.Time.Advance(TimeSpan.FromMilliseconds(100));
            return Find<ItemRow>(page, r => r.Name == "EditionOffer") is null;
        });
        Assert.That(model.Items.OfType<TrackItem>().Select(i => i.Row.Position), Is.EqualTo(new[] { 0, 1 }));
        Assert.That(model.Items.OfType<TrackItem>().First().Row.Playable, Is.True);
    }

    [AvaloniaTest]
    public async Task TheShelfOffersAReleaseAndAnArtistAndForgetsARefusedOne()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.Discoveries, Day(23, 2), 1);
        await ShelfAsync(h,
            new ReleaseOffer(0, "bandcamp:1", "Новичок", "Глубина") { Url = "https://a.bandcamp.com/album/1", Reason = new Explanation(ExplanationKind.NewInStyle, null, "Новичок", "рок") },
            new ReleaseOffer(0, "mbid:x", "Сосед", null) { ArtistMbid = "x", Reason = new Explanation(ExplanationKind.ListenersAlsoPlay, "Земфира", "Сосед") });

        var page = Open(h, new EditionRef(EditionCatalog.Discoveries.Generator), p => p.GetVisualDescendants().OfType<ItemRow>().Count(r => r.Name == "EditionOffer") == 2);
        Assert.That(Texts(page), Does.Contain("Можно скачать"));
        ItemRow[] Rows() => page.GetVisualDescendants().OfType<ItemRow>().Where(r => r.Name == "EditionOffer").OrderBy(r => r.TranslatePoint(default, page)?.Y).ToArray();
        string[] Labels(ItemRow row) => row.GetVisualDescendants().OfType<Button>().Where(b => b.Name?.StartsWith("Offer", StringComparison.Ordinal) == true).Select(b => (string)b.Content!).ToArray();
        Assert.That(Labels(Rows()[0]), Is.EqualTo(new[] { "Послушать фрагмент", "Скачать", "В желаемое", "Не интересно" }));
        Assert.That(Labels(Rows()[1]), Is.EqualTo(new[] { "Послушать фрагмент", "Дискография", "В желаемое", "Не интересно" }));

        h.Click(Named(Rows()[0], "OfferRefuse"));
        ShellHarness.PumpUntil(() => Rows().Length == 1 && h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Скрыто"));
        h.Snackbars.Current.Operation!.Undo();
        ShellHarness.PumpUntil(() => Rows().Length == 2);
        Assert.That(Texts(Rows()[0]), Does.Contain("Глубина"), "back in its place");
        h.Snackbars.Dismiss(h.Snackbars.Current);

        h.Click(Named(Rows()[0], "OfferDownload"));
        ShellHarness.PumpUntil(() => Texts(Rows()[0]).Contains("В очереди"));
        Assert.That(Texts(Rows()[0]), Does.Contain("В очереди"));

        h.Click(Named(Rows()[1], "OfferWish"));
        ShellHarness.PumpUntil(() => Texts(Rows()[1]).Contains("В желаемом"));
        h.Click(Named(Rows()[1], "OfferPreview"));
        ShellHarness.PumpUntil(() => offers.Calls.Contains("preview Сосед"));

        h.Click(Named(Rows()[1], "OfferDiscography"));
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new NetworkArtistRef(string.Empty, "Сосед", Mbid: "x")));
    }

    [AvaloniaTest]
    public async Task TheShelfSaysWhatItWaitsForAndThatItIsOff()
    {
        await using var h = StartEditions();
        await PublishAsync(EditionCatalog.Discoveries, Day(23, 2), 1);
        var page = Open(h, new EditionRef(EditionCatalog.Discoveries.Generator), p => Find<TextBlock>(p, t => t.Name == "ShelfNote") is not null);
        Assert.That(Find<TextBlock>(page, t => t.Name == "ShelfNote")!.Text, Is.EqualTo("Ищем кандидатов, нужен Wi-Fi"));
        Assert.That(Texts(page), Does.Contain("Можно скачать"));

        services!.GetRequiredService<PocketMusic.Core.Metadata.Outbound.ExternalServices>().SetDiscoveryCandidatesEnabled(false);
        offers.Store.NotifyChanged();
        ShellHarness.PumpUntil(() => Find<TextBlock>(page, t => t.Name == "ShelfNote")?.Text?.StartsWith("Поиск", StringComparison.Ordinal) == true);
        Assert.That(Find<TextBlock>(page, t => t.Name == "ShelfNote")!.Text, Is.EqualTo("Поиск кандидатов выключен во «Внешних сервисах» раздела «О приложении»"));
        Assert.That(Texts(page), Does.Not.Contain("Можно скачать"), "no shelf, one line");
    }

    [AvaloniaTest]
    public async Task TheMenusAndThePageOfAnArtistStartARadio()
    {
        await using var h = StartEditions();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_genre (track_id, genre) SELECT id, 'рок' FROM track"));
        actions.Show(1, PocketMusic.Player.TrackMenuContext.Search);
        h.Click(Button(h.View.Sheets, "Радио по треку"));
        ShellHarness.PumpUntil(() => h.Session.Queue.Source?.Type == "radio");
        Assert.That(h.Playback.LastContext!.Source, Is.EqualTo(new QueueSource("radio", "track:1", "Радио · Song 000001")));
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(1));
        Assert.That(h.NowPlaying.PlayingFrom, Is.EqualTo("Играет из: Радио · Song 000001"));

        Assert.That(h.Navigator.Open(new ArtistRef(2)), Is.True);
        h.View.FinishTransitions();
        Button? radio = null;
        ShellHarness.PumpUntil(() => (radio = Find<Button>(Screen(h), b => b.Name == "ArtistRadio")) is not null);
        h.Click(radio!);
        ShellHarness.PumpUntil(() => h.Playback.LastContext!.Source.Id == "artist:2");
        Assert.That(h.Playback.LastContext.Source.Title, Is.EqualTo("Радио · Pearl Jam"));

        var album = await actions.ObjectAsync(new AlbumRef(1));
        await actions.MenuAsync(album!, null);
        Assert.That(SheetRows(h).Take(7), Is.EqualTo(new[] { "Играть", "Перемешать", "Умное перемешивание", "Радио", "Играть следующим", "В конец очереди", "Заменить очередь" }));
        h.Click(Button(h.View.Sheets, "Умное перемешивание"));
        ShellHarness.PumpUntil(() => h.Playback.LastContext!.Source.Type == PlaybackSurfaces.Album);
        Assert.That(h.Playback.LastContext.Inserts, Is.Not.Empty, "fitting tracks between those of the album");
    }

    [AvaloniaTest]
    public async Task ATrackWithNothingSimilarSaysSo()
    {
        await using var h = StartEditions();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'trashed' WHERE id > 2"));
        actions.Show(1, PocketMusic.Player.TrackMenuContext.Search);
        h.Click(Button(h.View.Sheets, "Радио по треку"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);

        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Похожего пока нет"));
        Assert.That(h.Playback.LastContext, Is.Null);
    }

    [AvaloniaTest]
    public async Task ARadioThatRanOutOfSimilarTracksSaysSo()
    {
        await using var h = StartEditions();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_genre (track_id, genre) VALUES (1, 'рок'), (2, 'рок'); UPDATE track SET state = 'trashed' WHERE id > 2"));
        endless!.Start();
        actions.Show(1, PocketMusic.Player.TrackMenuContext.Search);
        h.Click(Button(h.View.Sheets, "Радио по треку"));
        ShellHarness.PumpUntil(() => h.Session.Queue.Entries.Length == 2);
        Assert.That(h.Snackbars.Current, Is.Null, "a similar track is still ahead");

        await h.Playback.Next();
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);

        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Похожие треки закончились"));
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(2), "the last one plays to its end");
        endless.Dispose();
    }

    private static ItemRow Offer(Control page) => Find<ItemRow>(page, r => r.Name == "EditionOffer") ?? throw new AssertionException("No offer");

    private static DownloadJob Job(DownloadState state, long done, long total) =>
        new() { Id = 77, Kind = DownloadKind.Album, State = state, BytesDone = done, BytesTotal = total, Title = "Новый альбом", Source = "YouTubeMusic" };

    private Task ShelfAsync(ShellHarness h, params ReleaseOffer[] candidates) => h.Library.Writer.ExecuteAsync(c =>
    {
        for (var i = 0; i < candidates.Length; i++)
        {
            EditionStore.WriteOffer(c, RecommendationSurfaces.WeeklyDiscoveries, candidates[i], "2026-02-23", i, 1);
        }

        c.Execute("INSERT INTO discovery_shelf (week, searches, done_at) VALUES ('2026-02-23', 3, 1)");
    });

    private sealed class RecordingFind : IHealthNavigation
    {
        internal List<string> Queries { get; } = [];

        public void Open(NavRef target)
        {
        }

        public void FindCopy(string query) => Queries.Add(query);

        public void FindBetterCopy(long trackId)
        {
        }

        public void Listen(long trackId)
        {
        }

        public void AddFiles()
        {
        }

        public void OpenServices()
        {
        }

        public void OpenTrackDetails(long trackId)
        {
        }

        public Task<byte[]?> PickImageAsync() => Task.FromResult<byte[]?>(null);
    }

    private sealed class FakeOffers : IReleaseOffers
    {
        internal EditionStore Store { get; set; } = null!;

        internal List<string> Calls { get; } = [];

        internal bool HasPreview { get; set; } = true;

        internal TaskCompletionSource? Gate { get; set; }

        internal DownloadJob? Job { get; set; }

        public event Action? DownloadsChanged;

        internal void RaiseDownloads() => DownloadsChanged?.Invoke();

        public Task ShownAsync(string listId, string surface, IReadOnlyCollection<ReleaseOffer> offers)
        {
            Calls.AddRange(offers.Select(o => "shown " + (o.Title ?? o.Artist)));
            return Task.CompletedTask;
        }

        public async Task<OfferOutcome> DownloadAsync(ReleaseOffer offer, CancellationToken cancellationToken = default)
        {
            Calls.Add("download " + offer.Title);
            if (Gate is { } gate)
            {
                await gate.Task;
            }

            await Store.MarkOfferAsync(offer.Id, OfferStatus.Queued, 77);
            return OfferOutcome.Started;
        }

        public Task<bool> PreviewAsync(ReleaseOffer offer, CancellationToken cancellationToken = default)
        {
            Calls.Add("preview " + (offer.Title ?? offer.Artist));
            return Task.FromResult(HasPreview);
        }

        public Task WishAsync(ReleaseOffer offer) => Store.MarkOfferAsync(offer.Id, OfferStatus.Saved);

        public Task DismissAsync(ReleaseOffer offer, bool dismissed = true) => Store.MarkOfferAsync(offer.Id, dismissed ? OfferStatus.Dismissed : offer.Status);

        internal int Looks { get; private set; }

        public Task<IReadOnlyDictionary<long, DownloadJob>> DownloadsAsync(IReadOnlyCollection<long> jobIds)
        {
            Looks++;
            return Task.FromResult<IReadOnlyDictionary<long, DownloadJob>>(Job is { } job
                ? jobIds.ToDictionary(id => id, _ => job) : new Dictionary<long, DownloadJob>());
        }

        public Task<DownloadJob?> DownloadOfAsync(ReleaseOffer offer)
        {
            Looks++;
            return Task.FromResult(offer.JobId is null ? null : Job);
        }
    }
}
