using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.InternetRadio;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.InternetRadio;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.InternetRadio;

/// <summary>
/// The section «Радио» on the screen, on recorded answers of the catalog: without the consent, empty, loading, the catalog unavailable,
/// the search, «Добавить по ссылке», a font of 200 % and what TalkBack reads.
/// </summary>
public sealed class RadioViewTests
{
    private static readonly RadioStation Favourite = new(RadioSource.Url, null, "Моя станция", "http://my.example:8000/live");

    [AvaloniaTest]
    public async Task WithoutTheConsent_TheExplanationAndTheButtonShowAndNothingIsSent()
    {
        await using var scene = await Scene.CreateAsync(consent: false);

        Assert.Multiple(() =>
        {
            Assert.That(scene.Get<Control>("RadioOff").IsEffectivelyVisible, Is.True);
            Assert.That(scene.Get<Control>("RadioOn").IsVisible, Is.False);
            Assert.That(scene.Get<TextBlock>("RadioExplanation").Text, Is.EqualTo(RadioTexts.Explanation));
            Assert.That(scene.Transport.Requests, Is.Empty);
        });

        scene.Press(scene.Get<Button>("RadioTurnOn"));
        Assert.That(scene.Host.IsOpen, Is.True);
        var sheet = scene.Texts("RadioConsentSheet");
        Assert.That(sheet, Is.EqualTo(new[] { RadioTexts.SheetCatalog, RadioTexts.SheetStream, RadioTexts.SheetNever }));
        scene.Press(scene.Get<Button>("RadioConsentNotNow"));
        Assert.That((scene.Services.InternetRadio.Enabled, scene.Transport.Requests.Count), Is.EqualTo((false, 0)), "«Не сейчас» changes nothing");

        scene.Press(scene.Get<Button>("RadioTurnOn"));
        scene.Press(scene.Get<Button>("RadioConsentAccept"));
        ShellHarness.PumpUntil(() => scene.Get<Control>("RadioOn").IsVisible);
        Assert.That(scene.Services.InternetRadio.Enabled, Is.True);
        ShellHarness.PumpUntil(() => scene.Model.Tags.Count > 0);
        Assert.That(scene.Transport.Requests.Select(r => r.AbsolutePath), Is.EquivalentTo(new[] { "/json/tags", "/json/countries" }),
            "with the consent only the lists of the chips are read until a search");

        var query = scene.Get<TextBox>("RadioSearch");
        Assert.That(query.IsFocused, Is.True);
        query.Text = "jazz";
        scene.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        ShellHarness.PumpUntil(() => scene.Model.Results.Count > 0);
        scene.Library.Time.Advance(RadioViewModel.TypingPause);
        scene.Settle();
        Assert.That(scene.Transport.Requests.Count(r => r.AbsolutePath == "/json/stations/search"), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task NoFavourites_IsTheEmptyStateOfEachSegment()
    {
        await using var scene = await Scene.CreateAsync();

        Assert.That(scene.Texts("RadioEmpty"), Does.Contain(RadioTexts.NoFavoritesTitle).And.Contain(RadioTexts.NoFavoritesText));
        scene.Model.Segment = RadioSegment.Recent;
        scene.Settle();
        Assert.That(scene.Texts("RadioEmpty"), Does.Contain(RadioTexts.NoRecentTitle).And.Contain(RadioTexts.NoRecentText));

        await scene.Stations.AddFavoriteAsync(Favourite);
        scene.Model.Segment = RadioSegment.Favorites;
        ShellHarness.PumpUntil(() => scene.Rows().Count == 1);
        Assert.That(scene.Get<Control>("RadioEmpty").IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task AGenreAndACountry_ShowTheStationsWithTheirGenresAndFormat()
    {
        await using var scene = await Scene.CreateAsync();
        ShellHarness.PumpUntil(() => scene.Model.Tags.Count > 0);
        var genres = scene.Get<ContentControl>("RadioGenres").GetVisualDescendants().OfType<Chip>().ToList();
        Assert.That(genres.Select(c => c.GetVisualDescendants().OfType<TextBlock>().Last().Text).Take(4), Is.EqualTo(new[] { RadioTexts.AnyGenre, "pop", "music", "rock" }));

        await scene.Model.SelectGenreAsync("jazz");
        await scene.Model.SelectCountryAsync("RU");
        scene.Settle();

        var search = scene.Transport.Requests.Last(r => r.AbsolutePath == "/json/stations/search");
        Assert.That(search.Query, Does.Contain("tag=jazz").And.Contain("countrycode=RU"));
        Assert.That(scene.Transport.Requests.Select(r => r.AbsolutePath), Has.None.Contains("/json/url/").And.None.Contains("/json/vote/"),
            "no click and no vote is reported to the catalog");
        Assert.That(scene.Get<SettingsRow>("RadioCountry").Value, Is.EqualTo("Россия"));
        Assert.That(scene.Get<Control>("RadioSegments").IsVisible, Is.False, "a search replaces the segments");
        var rows = scene.Rows();
        Assert.That(rows, Has.Count.EqualTo(4));
        var first = scene.Model.Results[0];
        var texts = rows[0].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.That(texts, Does.Contain("Radio Jazz").And.Contain("jazz, smooth jazz, russian · MP3 128"));
        Assert.That(AutomationProperties.GetName(rows[0].Surface), Is.EqualTo(RadioTexts.Speech(first, false)));
        var more = rows[0].GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == RadioTexts.More + " · Radio Jazz");

        scene.Press(more);
        Assert.That(scene.Texts("RadioStationMenu"), Does.Contain(RadioTexts.ToFavorites).And.Contain(RadioTexts.OpenSite));
        scene.Press(scene.Get<SettingsRow>("RadioToggleFavorite").FocusTarget as Button ?? throw new AssertionException("no button"));
        ShellHarness.PumpUntil(() => scene.Model.FavoriteKeys.Contains(first.Key));
        Assert.That((await scene.Stations.FavoritesAsync()).Single().Name, Is.EqualTo("Radio Jazz"));

        rows[1].Surface.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ShellHarness.PumpUntil(() => scene.Playback.Calls.Contains("StartRadio(Jazz FM Moscow)"));
        Assert.That(scene.Playback.State.Radio?.Station.Name, Is.EqualTo("Jazz FM Moscow"));
        Assert.That(scene.Stations.RecentAsync().Result, Is.Empty, "the coordinator of the test has no host: «Недавние» are written by the service");
    }

    [AvaloniaTest]
    public async Task WhileTheCatalogAnswers_TheSectionShowsLoading()
    {
        await using var scene = await Scene.CreateAsync();
        ShellHarness.PumpUntil(() => scene.Model.Tags.Count > 0);
        var hold = new TaskCompletionSource();
        scene.Transport.Hold = hold;

        Assert.That(scene.Get<PocketMusic.Search.SearchField>("SearchField").Box, Is.SameAs(scene.Get<TextBox>("RadioSearch")));
        scene.Get<TextBox>("RadioSearch").Text = "jazz";
        scene.Settle();
        Assert.That(scene.Transport.Requests.Count(r => r.AbsolutePath == "/json/stations/search"), Is.Zero, "the search waits 400 ms after the last letter");
        Assert.That((scene.Get<Control>("RadioLoading").IsVisible, scene.Get<Control>("RadioEmpty").IsVisible), Is.EqualTo((true, false)),
            "nothing is said about the result before the catalog is asked");
        scene.Library.Time.Advance(RadioViewModel.TypingPause);
        ShellHarness.PumpUntil(() => hold.Task.IsCompleted);
        scene.Settle();

        Assert.That(scene.Get<Control>("RadioLoading").IsVisible, Is.True);
        Assert.That(scene.Get<Control>("RadioEmpty").IsVisible, Is.False);
        scene.Transport.Hold = null;
        scene.Get<TextBox>("RadioSearch").Text = "";
        scene.Settle();
        Assert.That(scene.Get<Control>("RadioLoading").IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task LettersTypedAtTheEndOfAPage_DoNotAskTheNextPageOfTheNewWord()
    {
        await using var scene = await Scene.CreateAsync();
        scene.Transport.SearchFixture = "stations-jazz-ru-page1.json";
        await scene.Model.SelectGenreAsync("jazz");
        Assert.That(scene.Model.HasMore, Is.True);
        scene.Transport.SearchFixture = "stations-jazz-ru.json";
        scene.Transport.Requests.Clear();

        scene.Model.SetQuery("rock");
        await scene.Model.MoreAsync();
        scene.Library.Time.Advance(RadioViewModel.TypingPause);
        ShellHarness.PumpUntil(() => !scene.Model.IsLoading);

        Assert.That(scene.Transport.Requests.Single(r => r.AbsolutePath == "/json/stations/search").Query, Does.Contain("name=rock").And.Contain("offset=0"));
        Assert.That(scene.Model.Results, Has.Count.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task TurningTheRadioOnAgain_AnswersTheSearchThatIsStillInTheField()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Model.SelectGenreAsync("jazz");
        await scene.Services.InternetRadio.SetAsync(false);
        ShellHarness.PumpUntil(() => !scene.Model.IsOn);
        Assert.That(scene.Model.Results, Is.Empty);

        await scene.Services.InternetRadio.SetAsync(true);

        ShellHarness.PumpUntil(() => scene.Model.Results.Count == 4);
        Assert.That(scene.Model.Results, Has.Count.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task WhileThePageIsClosed_NothingIsSearchedAndTheNextOpeningAnswers([Values] bool typed)
    {
        await using var scene = await Scene.CreateAsync();
        if (typed)
            scene.Model.SetQuery("rock");
        else
            await scene.Model.SelectGenreAsync("jazz");
        scene.Host.Page = new Border();
        scene.Settle();
        scene.Transport.Requests.Clear();

        if (typed)
        {
            scene.Library.Time.Advance(RadioViewModel.TypingPause);
            ShellHarness.PumpUntil(() => !scene.Model.IsLoading);
        }
        else
        {
            await scene.Services.InternetRadio.SetAsync(false);
            ShellHarness.PumpUntil(() => !scene.Model.IsOn);
            await scene.Services.InternetRadio.SetAsync(true);
            ShellHarness.PumpUntil(() => scene.Model.IsOn);
        }

        scene.Settle();
        Assert.That((scene.Model.IsLoading, scene.Model.Results.Count), Is.EqualTo((false, 0)));
        Assert.That(scene.Transport.Requests.Where(r => r.AbsolutePath == "/json/stations/search"), Is.Empty);

        scene.Host.Page = new RadioView(scene.Model);
        ShellHarness.PumpUntil(() => scene.Model.Results.Count == 4);
        Assert.That(scene.Model.Results, Has.Count.EqualTo(4));
        Assert.That(scene.Transport.Requests.Count(r => r.AbsolutePath == "/json/stations/search"), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ClosingThePage_GivesUpWhatIsReadAndTheNextOpeningAsksItAgain([Values] bool nextPage)
    {
        await using var scene = await Scene.CreateAsync();
        List<string> Searches() => scene.Transport.Requests.Where(r => r.AbsolutePath == "/json/stations/search").Select(r => r.Query).ToList();
        if (nextPage)
        {
            scene.Transport.SearchFixture = "stations-jazz-ru-page-raw.json";
            await scene.Model.SelectGenreAsync("jazz");
        }

        var shown = scene.Model.Results.Count;
        scene.Transport.Requests.Clear();
        var hold = scene.Transport.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = nextPage ? scene.Model.MoreAsync() : scene.Model.SelectGenreAsync("jazz");
        await hold.Task.WaitAsync(TimeSpan.FromSeconds(5));

        scene.Host.Page = new Border();
        scene.Settle();
        ShellHarness.PumpUntil(() => reading.IsCompleted);

        Assert.That(reading.IsCompleted, Is.True, "the request is given up");
        Assert.That((scene.Model.IsLoading, scene.Model.IsCatalogUnavailable), Is.EqualTo((false, false)));
        await scene.Model.MoreAsync();
        var asked = Searches().Single();
        Assert.That(asked, Does.Contain(nextPage ? "offset=50" : "offset=0"));

        scene.Transport.Hold = null;
        scene.Transport.SearchFixture = "stations-jazz-ru.json";
        scene.Host.Page = new RadioView(scene.Model);
        ShellHarness.PumpUntil(() => scene.Model.Results.Count > shown);
        Assert.That(scene.Model.Results, Has.Count.GreaterThan(shown));
        Assert.That(Searches(), Is.EqualTo(new[] { asked, asked }));
    }

    [AvaloniaTest]
    public async Task APageThatLeavesAfterTheNextOneCame_DoesNotStopTheSearch()
    {
        await using var scene = await Scene.CreateAsync();

        scene.Model.Open();
        scene.Model.Close();
        scene.Model.SetQuery("rock");
        scene.Library.Time.Advance(RadioViewModel.TypingPause);

        ShellHarness.PumpUntil(() => scene.Model.Results.Count == 4);
        Assert.That(scene.Model.Results, Has.Count.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task TheCatalogUnavailable_OffersRetryAndTheFavouritesStillPlay()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Stations.AddFavoriteAsync(Favourite);
        scene.Transport.Failing.Add("de1.api.radio-browser.info");

        await scene.Model.SelectGenreAsync("jazz");
        scene.Settle();

        var unavailable = scene.Get<Control>("RadioCatalogUnavailable");
        Assert.That(unavailable.IsVisible, Is.True);
        Assert.That(scene.Texts("RadioCatalogUnavailable"), Does.Contain(RadioTexts.CatalogUnavailable));
        var retry = unavailable.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == RadioTexts.Retry);

        scene.Transport.Failing.Clear();
        scene.Press(retry);
        ShellHarness.PumpUntil(() => scene.Rows().Count == 4);
        Assert.That(unavailable.IsVisible, Is.False);

        scene.Transport.Failing.Add("de1.api.radio-browser.info");
        await scene.Model.SelectGenreAsync(null);
        scene.Settle();
        var row = scene.Rows().Single();
        row.Surface.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ShellHarness.PumpUntil(() => scene.Playback.Calls.Contains("StartRadio(Моя станция)"));
    }

    [AvaloniaTest]
    public async Task AtTheLargestFontInALowWindow_TheButtonsOfThePageWithoutStationsAreInReach()
    {
        await using (var off = await Scene.CreateAsync(consent: false, font: new DesignControlTests.Font(2)))
        {
            off.Window.Height = 360;
            DesignTestApp.AssertReachable(off.Window, off.Get<Button>("RadioTurnOn"));
        }

        await using var scene = await Scene.CreateAsync(font: new DesignControlTests.Font(2));
        scene.Window.Height = 360;
        scene.Transport.Failing.Add("de1.api.radio-browser.info");
        await scene.Model.SelectGenreAsync("jazz");
        scene.Settle();
        DesignTestApp.AssertReachable(scene.Window, scene.Get<Control>("RadioCatalogUnavailable").GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == RadioTexts.Retry));

        scene.Transport.Failing.Clear();
        await scene.Model.SelectGenreAsync("jazz");
        scene.Settle();
        Assert.That(scene.Model.Results, Has.Count.EqualTo(4));
        ScrollToTheEnd(scene);
        DesignTestApp.AssertReachable(scene.Window, scene.Rows().Single(r => r.Name == "RadioStation." + scene.Model.Results[^1].Key));
    }

    [AvaloniaTest]
    public async Task AtTheLargestFontInALowWindow_TheNoticeAndTheFavouriteUnderItAreBothInReach()
    {
        await using var scene = await Scene.CreateAsync(true, new DesignControlTests.Font(2), "/json/countries");
        scene.Window.Height = 360;
        await scene.Stations.AddFavoriteAsync(Favourite);
        ShellHarness.PumpUntil(() => scene.Model.Favorites.Count == 1);
        scene.Settle();

        DesignTestApp.AssertReachable(scene.Window, scene.Get<Control>("RadioCatalogUnavailable").GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == RadioTexts.Retry));
        ScrollToTheEnd(scene);
        DesignTestApp.AssertReachable(scene.Window, scene.Rows().Single());
    }

    [AvaloniaTest]
    public async Task ALongListScrollsWithThePage_MakesOnlyTheRowsInView_AndShowsAFailedNextPageAtItsEnd()
    {
        await using var scene = await Scene.CreateAsync();
        scene.Transport.SearchFixture = "stations-jazz-ru-page-raw.json";
        await scene.Model.SelectGenreAsync("rock");
        scene.Settle();
        Assert.That(scene.Model.Results, Has.Count.EqualTo(45));
        Assert.That(scene.Rows().Count, Is.InRange(1, 30));
        Assert.That(scene.Transport.Requests.Count(r => r.AbsolutePath == "/json/stations/search"), Is.EqualTo(1), "the next page waits for the end of the list");

        var last = "RadioStation." + scene.Model.Results[^1].Key;
        scene.Transport.Failing.Add("de1.api.radio-browser.info");
        ScrollToTheEnd(scene);
        ShellHarness.PumpUntil(() => scene.Model.IsCatalogUnavailable);
        scene.Settle();
        Assert.That(scene.Rows().Count, Is.InRange(1, 30));
        DesignTestApp.AssertReachable(scene.Window, scene.Rows().Single(r => r.Name == last));
        var notice = scene.Get<Control>("RadioCatalogUnavailable");
        DesignTestApp.AssertReachable(scene.Window, notice.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == RadioTexts.Retry));
        Assert.That(notice.TranslatePoint(default, scene.Window)!.Value.Y,
            Is.GreaterThan(scene.Rows().Single(r => r.Name == last).TranslatePoint(default, scene.Window)!.Value.Y));
    }

    // The height of the rows that were not made yet is a guess: the end moves while they are made.
    private static void ScrollToTheEnd(Scene scene)
    {
        var page = scene.Get<ScrollViewer>("RadioPage");
        for (var i = 0; i < 6; i++)
        {
            page.Offset = new Vector(0, page.Extent.Height);
            scene.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TheGenresOrCountriesUnavailable_OfferRetryOverTheFavouritesAndRetryAsksOnlyTheMissingList()
    {
        await using var scene = await Scene.CreateAsync(true, null, "/json/countries");
        await scene.Stations.AddFavoriteAsync(Favourite);
        ShellHarness.PumpUntil(() => scene.Rows().Count == 1);

        Assert.That((scene.Model.Tags.Count > 0, scene.Model.Countries.Count, scene.Model.AreFiltersUnavailable), Is.EqualTo((true, 0, true)));
        var unavailable = scene.Get<Control>("RadioCatalogUnavailable");
        Assert.That(unavailable.IsVisible, Is.True, "«Каталог станций недоступен · Повторить» while the favourites stay");
        scene.Rows().Single().Surface.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ShellHarness.PumpUntil(() => scene.Playback.Calls.Contains("StartRadio(Моя станция)"));

        scene.Transport.FailingPaths.Clear();
        scene.Press(unavailable.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == RadioTexts.Retry));
        ShellHarness.PumpUntil(() => scene.Model.Countries.Count > 0);
        scene.Settle();
        Assert.That(unavailable.IsVisible, Is.False);
        Assert.That(scene.Transport.Requests.Count(r => r.AbsolutePath == "/json/tags"), Is.EqualTo(1), "the genres that came are not asked again");
        Assert.That(scene.Transport.Requests.Count(r => r.AbsolutePath == "/json/countries"), Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task TheRowsAreAVirtualListThatKeepsItsRowsAndReadsEachLogoOnce()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Model.SelectGenreAsync("jazz");
        scene.Settle();
        Assert.That(scene.Get<Control>("RadioStations"), Is.InstanceOf<ListBox>());
        ShellHarness.PumpUntil(() => scene.Rows()[0].GetVisualDescendants().OfType<Image>().Any(i => i.Source is not null));
        var first = scene.Rows()[0];

        await scene.Stations.AddFavoriteAsync(scene.Model.Results[1]);
        scene.Model.Segment = RadioSegment.Recent;
        scene.Settle();
        Assert.That(scene.Rows()[0], Is.SameAs(first), "a notification that does not change the station keeps its row");
        Assert.That(scene.Transport.Requests.Count(r => r.Host == "radiojazzfm.ru"), Is.EqualTo(1), "a logo is read once");

        // A full page of the catalog: the next one starts where the catalog stopped, and a repeated station is shown once.
        scene.Transport.SearchFixture = "stations-jazz-ru-page-raw.json";
        await scene.Model.SelectGenreAsync("rock");
        scene.Settle();
        Assert.That(scene.Model.Results, Has.Count.EqualTo(45), "47 given, two of them repeated");
        Assert.That(scene.Rows().Count, Is.LessThan(45), "only the rows on the screen are made");
        await scene.Model.MoreAsync();
        Assert.That(scene.Transport.Requests[^1].Query, Does.Contain("offset=50"));
    }

    [AvaloniaTest]
    public async Task ClosingTheLinkSheetDuringTheCheck_AddsNothingAndLeavesAnotherSheetOpen()
    {
        await using var scene = await Scene.CreateAsync();
        var hold = new TaskCompletionSource();
        scene.Transport.Hold = hold;
        scene.Press(scene.Get<SettingsRow>("RadioAddByLink").FocusTarget as Button ?? throw new AssertionException("no button"));
        scene.Get<TextBox>("RadioLinkInput").Text = "http://stream.example:8000/live";
        var add = scene.Get<Button>("RadioLinkAdd");
        scene.Press(add);
        ShellHarness.PumpUntil(() => hold.Task.IsCompleted);
        Assert.That(add.IsEnabled, Is.False);
        // The closed sheet leaves the tree when its exit animation ends: its status is taken while it is there.
        var status = scene.Get<TextBlock>("RadioLinkStatus");

        scene.Host.TryCloseTop();
        scene.Press(scene.Get<SettingsRow>("RadioCountry").FocusTarget as Button ?? throw new AssertionException("no button"));
        var countries = scene.Host.Current;
        scene.Transport.Hold = null;
        scene.Settle();
        ShellHarness.PumpUntil(() => add.IsEnabled);
        scene.Settle();

        Assert.That(scene.Host.Current, Is.SameAs(countries), "the sheet opened after it stays");
        Assert.That(await scene.Stations.FavoritesAsync(), Is.Empty);
        Assert.That(scene.Playback.Calls, Has.None.StartsWith("StartRadio"));
        Assert.That(status.Text, Is.EqualTo(RadioTexts.Checking), "no answer is shown on the closed sheet");
    }

    [AvaloniaTest]
    public async Task ALinkWithoutSound_IsNoStreamAndNothingIsAdded()
    {
        await using var scene = await Scene.CreateAsync();
        scene.Press(scene.Get<SettingsRow>("RadioAddByLink").FocusTarget as Button ?? throw new AssertionException("no button"));
        var input = scene.Get<TextBox>("RadioLinkInput");
        Assert.That(input.IsFocused, Is.True);
        input.Text = "https://radio.example/cover.png";
        scene.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        ShellHarness.PumpUntil(() => scene.Get<TextBlock>("RadioLinkStatus").Text == RadioTexts.NoStream);

        Assert.That(scene.Host.IsOpen, Is.True);
        Assert.That(scene.Get<Button>("RadioLinkAdd").IsEnabled, Is.True, "the button is back for another link");
        Assert.That(await scene.Stations.FavoritesAsync(), Is.Empty);
        Assert.That(scene.Playback.Calls, Has.None.StartsWith("StartRadio"));
    }

    [AvaloniaTest]
    public async Task AtAFontOfTwoHundredPercent_TheRowsKeepTheirTextAndTargets()
    {
        await using var scene = await Scene.CreateAsync(font: new DesignControlTests.Font(2));
        await scene.Model.SelectGenreAsync("jazz");
        scene.Settle();

        foreach (var row in scene.Rows())
        {
            Assert.That(row.Bounds.Height, Is.GreaterThanOrEqualTo(56));
            Assert.That(row.Bounds.Width, Is.LessThanOrEqualTo(scene.Window.Bounds.Width));
            foreach (var text in row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible))
                Assert.That(text.Bounds.Width, Is.LessThanOrEqualTo(row.Bounds.Width), text.Text);
            var more = row.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b)?.StartsWith(RadioTexts.More) == true);
            Assert.That(Math.Min(more.Bounds.Width, more.Bounds.Height), Is.GreaterThanOrEqualTo(48));
        }

        Assert.That(scene.Get<TextBox>("RadioSearch").Bounds.Height, Is.GreaterThanOrEqualTo(48));
    }

    private sealed class Scene : IAsyncDisposable
    {
        private Scene(TempLibrary library, ExternalServices services, RadioBrowserClientTests.CatalogTransport transport, HttpClient http,
            RadioStations stations, CoordinatorPlayback playback, RadioViewModel model, SheetHost host, Window window)
        {
            Library = library;
            Services = services;
            Transport = transport;
            Http = http;
            Stations = stations;
            Playback = playback;
            Model = model;
            Host = host;
            Window = window;
        }

        public TempLibrary Library { get; }

        public ExternalServices Services { get; }

        public RadioBrowserClientTests.CatalogTransport Transport { get; }

        public HttpClient Http { get; }

        public RadioStations Stations { get; }

        public CoordinatorPlayback Playback { get; }

        public RadioViewModel Model { get; }

        public SheetHost Host { get; }

        public Window Window { get; }

        public static async Task<Scene> CreateAsync(bool consent = true, IFontScale? font = null, params string[] failingPaths)
        {
            var library = await TempLibrary.CreateAsync();
            var settings = new MemorySettings();
            var services = new ExternalServices(settings, library.Writer);
            await services.InternetRadio.Ready;
            if (consent)
                await services.InternetRadio.SetAsync(true);
            var journal = new OutboundJournal(library.Writer, library.Time);
            var boundary = new OutboundBoundary(journal, services, () => true, library.Log.For<OutboundBoundary>());
            var transport = new RadioBrowserClientTests.CatalogTransport();
            transport.FailingPaths.UnionWith(failingPaths);
            var http = new OutboundHttpClientFactory(boundary).CreateClient(transport);
            var catalog = new RadioBrowserClient(http, services, library.Time, library.Log.For<RadioBrowserClient>(),
                _ => Task.FromResult<IReadOnlyList<string>>(["de1.api.radio-browser.info"]), new Random(7));
            var stations = new RadioStations(library.Writer, library.Time);
            var playback = new CoordinatorPlayback(3);
            var actions = new RadioActions(playback, new WishlistStore(library.Writer, library.Time));
            var link = new RadioLinkCheck(http, services, stations, library.Log.For<RadioLinkCheck>());
            var consentModel = new RadioConsentViewModel(services, settings);
            var model = new RadioViewModel(consentModel, stations, catalog, actions, library.Time, link, new Launcher());
            var host = new SheetHost { Page = new RadioView(model) };
            var window = DesignTestApp.Show(host, font: font);
            var scene = new Scene(library, services, transport, http, stations, playback, model, host, window);
            ShellHarness.PumpUntil(() => !consent || model.Tags.Count > 0 || model.AreFiltersUnavailable);
            scene.Settle();
            return scene;
        }

        public T Get<T>(string name) where T : Control =>
            Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

        public List<string?> Texts(string name) =>
            Get<Control>(name).GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();

        public List<ItemRow> Rows() => Get<Control>("RadioStations").GetVisualDescendants().OfType<ItemRow>().ToList();

        public void Press(Button button)
        {
            if (button.Command is { } command)
                command.Execute(button.CommandParameter);
            else
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
        }

        public void Settle()
        {
            for (var i = 0; i < 5; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
            }
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            Model.Dispose();
            Http.Dispose();
            Transport.Dispose();
            await Library.DisposeAsync();
        }
    }

    private sealed class Launcher : ISourceLinkLauncher
    {
        public void Open(Uri address)
        {
        }
    }
}
