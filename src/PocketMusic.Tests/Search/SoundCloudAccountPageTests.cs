using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;
using AlbumTile = PocketMusic.DesignSystem.Controls.AlbumCard;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The page of a SoundCloud account: its releases as cards, its tracks as a list read page by page, and «не найден».
/// </summary>
public sealed class SoundCloudAccountPageTests
{
    private const string Account = "203406920";
    private SoundCloudRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await SoundCloudRig.CreateAsync();
        _rig.Answer("/users/" + Account, "user.json").Answer("/users/" + Account + "/albums", "user-albums.json")
            .Answer("/users/" + Account + "/playlists_without_albums", "user-playlists.json");
        _rig.Web.Route(u => u.Host == Core.Sources.SoundCloud.SoundCloudClient.ApiHost && u.AbsolutePath == "/users/" + Account + "/tracks", request =>
            FakeWeb.JsonAnswer(SoundCloudFixtures.Read(request.RequestUri!.Query.Contains("offset=2010", StringComparison.Ordinal) ? "user-tracks-2.json"
                : request.RequestUri.Query.Contains("offset=2008", StringComparison.Ordinal) ? "user-tracks-3.json" : "user-tracks-1.json")));
    }

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private SoundCloudAccountViewModel Model(string id = Account) => new(new SoundCloudAccountRef(id, "After The Burial"), _rig.NewCatalog(),
        new CollectionMatcher(_rig.Library.Database, new AlbumTotals()), NullLogger<SoundCloudAccountViewModel>.Instance);

    [Test]
    public async Task AnOpenedAccount_ShowsItsReleasesAndItsTracksWithTheMarks()
    {
        var model = Model();

        await model.LoadAsync();

        Assert.That(model.State, Is.EqualTo(SoundCloudAccountState.Ready));
        Assert.That(model.Name, Is.EqualTo("After The Burial"));
        Assert.That(model.Albums, Has.Count.EqualTo(4));
        Assert.That(model.Tracks, Has.Count.EqualTo(50));
        Assert.That(model.Tracks, Has.All.Property(nameof(TrackCard.Owned)).EqualTo(OwnedMark.None), "nothing of it is in the collection");
        Assert.That(model.HasMore, Is.True);
    }

    [Test]
    public async Task TheNextPages_AreAddedAtTheEndAndTheShownRowsStay()
    {
        var model = Model();
        await model.LoadAsync();
        var shown = model.Tracks.ToList();

        await model.LoadMoreAsync();
        await model.LoadMoreAsync();
        await model.LoadMoreAsync();

        Assert.That(model.Tracks, Has.Count.EqualTo(66));
        Assert.That(model.Tracks.Take(50), Is.EqualTo(shown), "the rows already shown do not move");
        Assert.That(model.HasMore, Is.False);
        Assert.That(_rig.Api.Count(u => u.AbsolutePath == "/users/" + Account + "/tracks"), Is.EqualTo(3));
    }

    [Test]
    public async Task AGoneAccount_IsNotFound()
    {
        var model = Model("1");

        await model.LoadAsync();

        Assert.That(model.State, Is.EqualTo(SoundCloudAccountState.NotFound));
    }

    [AvaloniaTest]
    public async Task TheViewOfAGoneAccount_SaysSoAndLeadsBackToTheSearch()
    {
        var model = Model("1");
        var view = new SoundCloudAccountView(model, new ServiceCollection().BuildServiceProvider());
        var window = new Window { Content = view };
        window.Show();
        await Settle(model);

        var texts = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.That(texts, Does.Contain(SoundCloudAccountView.NotFoundTitle));
        Assert.That(texts, Does.Contain(SoundCloudAccountView.NotFoundText));
        Assert.That(SoundCloudAccountView.NotFoundTitle, Is.EqualTo("Аккаунт SoundCloud не найден"));
        Assert.That(SoundCloudAccountView.NotFoundText, Is.EqualTo("Он удалён или закрыт"));
        Assert.That(view.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.Content as string == SoundCloudAccountView.BackToSearch), Is.True);
        window.Close();
    }

    [AvaloniaTest]
    public async Task TheHeadingOfTheTracks_FollowsTheLanguageOfTheInterface()
    {
        foreach (var language in new[] { "ru", "en" })
        {
            using var _ = TestLanguage.Use(language);
            var model = Model();
            var view = new SoundCloudAccountView(model, new ServiceCollection().BuildServiceProvider());
            var window = new Window { Content = view, Width = 400, Height = 2000 };
            window.Show();
            await Settle(model);

            Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain(language == "ru" ? "Треки" : "Tracks"));
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AccountMenusSearchByTheAlbumAndTrackShown()
    {
        var source = new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud", Provider = OutboundProvider.SoundCloud, PlansOwnVariants = true };
        var rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, source));
        await using var shell = rig.Harness;
        using var services = new ServiceCollection().AddSingleton(shell.Shell).AddSingleton(shell.Snackbars).BuildServiceProvider();
        var account = new SoundCloudAccountRef(Account, "After The Burial");
        shell.Navigator.Pages.Register<SoundCloudAccountRef>(_ => Model(), model => new SoundCloudAccountView((SoundCloudAccountViewModel)model, services));

        SoundCloudAccountView OpenAccount()
        {
            Assert.That(shell.Navigator.Open(account), Is.True);
            shell.View.FinishTransitions();
            return (SoundCloudAccountView)shell.Shell.SelectedTab.Stack.Top.GetOrCreateView();
        }

        void Find(RawResult copy, SearchIntent intent, int calls)
        {
            source.Results = _ => [copy];
            var sheet = shell.View.Sheets.Current!;
            var find = sheet.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == OnlineSearchTexts.FindElsewhere);
            shell.Click(find);
            shell.View.FinishTransitions();
            ShellHarness.PumpUntil(() => rig.Model.Online is { Searching: false });
            Assert.That(rig.Model.Query, Is.EqualTo(intent.Query));
            Assert.That(rig.Model.Chip, Is.EqualTo(intent.Chip));
            Assert.That(source.Calls, Has.Count.EqualTo(calls));
            Assert.That(rig.Model.Online!.OpenedFrom, Is.EqualTo(new SearchCopyOrigin(copy.Source, copy.Id, Kind: copy.Kind)));
        }

        var view = OpenAccount();
        await Settle((SoundCloudAccountViewModel)shell.Shell.SelectedTab.Stack.Top.ViewModel);
        var album = ((SoundCloudAccountViewModel)shell.Shell.SelectedTab.Stack.Top.ViewModel).Albums[0].Raw;
        var tile = view.GetVisualDescendants().OfType<AlbumTile>().First();
        shell.Click(tile.GetVisualParent()!.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == ShellTexts.More));
        Find(album, SearchIntent.Album(album.Artists.FirstOrDefault() ?? account.Name, album.Title), 1);

        view = OpenAccount();
        await Settle((SoundCloudAccountViewModel)shell.Shell.SelectedTab.Stack.Top.ViewModel);
        var trackRow = view.GetVisualDescendants().OfType<NetworkTrackRow>().First();
        var track = trackRow.Card.Primary;
        shell.Click(trackRow.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "NetworkTrackOpen"));
        Find(track.Raw, SearchIntent.Track(track.Artists.FirstOrDefault() ?? account.Name, track.Title), 2);
    }

    [AvaloniaTest]
    public async Task AnImportedAccountTrackNoLongerOffersDownload()
    {
        await using var downloads = await Acquisition.DownloadHarness.CreateAsync();
        await downloads.Coordinator.SetSoundCloudAsync(true);
        var source = new FakeSource { Id = "SoundCloud", Provider = OutboundProvider.SoundCloud };
        var rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, source));
        await using var shell = rig.Harness;
        using var preview = new PreviewController(shell.Playback, shell.Playback, new SoundCloudStreamResolver(_rig.Client, _rig.Services),
            NullLogger<PreviewController>.Instance, services: _rig.Services);
        using var services = new ServiceCollection().AddSingleton(shell.Shell).AddSingleton(shell.Snackbars)
            .AddSingleton(sp => new NetworkSearchActions(downloads.Coordinator, preview, new WishlistStore(_rig.Library.Writer, _rig.Library.Time),
                OnlineRig.Create(_rig.Library, source), shell.Snackbars, sp)).BuildServiceProvider();
        var model = Model();
        await model.LoadAsync();
        // The recorded account has subscription-only streams. Give its first track a public stream.
        var first = model.Tracks[0];
        model.Tracks[0] = first with { Primary = first.Primary with { Raw = first.Primary.Raw with { Restriction = SourceRestriction.None } } };
        shell.Navigator.Pages.Register<SoundCloudAccountRef>(_ => model, _ => new SoundCloudAccountView(model, services));
        shell.Navigator.Open(model.Target);
        shell.View.FinishTransitions();
        await Settle(model);
        var row = shell.View.GetVisualDescendants().OfType<NetworkTrackRow>().First(r => NetworkSearchActions.CanDownload(r.Card.Primary));
        await services.GetRequiredService<NetworkSearchActions>().DownloadAsync(row.Card.Primary);
        var job = (await downloads.Store.GetAllAsync()).Single();
        await downloads.Store.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 42 });
        await Until(() => row.Button.State == DownloadButtonState.Play);
        shell.Click(row.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "NetworkTrackOpen"));
        var labels = shell.View.Sheets.Current!.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToList();
        Assert.That(labels, Does.Contain(OnlineSearchTexts.FindElsewhere));
        Assert.That(labels, Does.Not.Contain(OnlineSearchTexts.Download));
    }

    private sealed class AccountArtwork : IArtworkSource
    {
        internal Dictionary<string, CancellationToken> Tokens { get; } = [];

        public Task<byte[]?> LoadAsync(OutboundIntent? intent, string url, int sizePx, CancellationToken token)
        {
            Tokens[url] = token;
            return Task.FromResult<byte[]?>(FakeArtwork.Png);
        }
    }

    [AvaloniaTest]
    public async Task AccountThumbnailsUseDisplayWidthAndReleaseCompletedRequestsBeforeDetach()
    {
        var model = Model();
        var source = new AccountArtwork();
        using var services = new ServiceCollection().AddSingleton<IArtworkSource>(source).BuildServiceProvider();
        var view = new SoundCloudAccountView(model, services);
        var window = new Window { Content = view, Height = 800, Width = 400 };
        window.Show();
        try
        {
            await Settle(model);
            var photo = view.GetVisualDescendants().OfType<Artwork>().Single(a => a.Width == 120);
            await Until(() => photo.Source is not null);
            var width = ((Avalonia.Media.Imaging.Bitmap)photo.Source!).PixelSize.Width;
            var completed = source.Tokens[model.Picture!];
            window.Content = null;
            Assert.Multiple(() =>
            {
                Assert.That(width, Is.EqualTo(Math.Ceiling(photo.Width * window.RenderScaling)));
                Assert.That(photo.Source, Is.Null);
                Assert.That(completed.IsCancellationRequested, Is.False, "a completed request is no longer linked to the page");
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TheViewOfAnAccount_ShowsItsAlbumsAndOnlyTheRowsOnTheScreen()
    {
        var model = Model();
        var view = new SoundCloudAccountView(model, new ServiceCollection().BuildServiceProvider());
        var window = new Window { Content = view, Height = 800, Width = 400 };
        window.Show();
        await Settle(model);

        var photo = view.GetVisualDescendants().OfType<Artwork>().Single(a => a.Width == 120);
        Assert.That(photo.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForArtist("After The Burial", source: "SoundCloud", sourceId: Account)));
        Assert.That(view.GetVisualDescendants().OfType<ScrollViewer>().Any(s => s.Name == "SoundCloudAlbums"), Is.True);
        Assert.That(view.List.ItemsPanelRoot, Is.TypeOf<VirtualizingStackPanel>());
        var first = view.GetVisualDescendants().OfType<NetworkTrackRow>().Count();
        Assert.That(first, Is.InRange(1, 20), "of 50 tracks only the rows on the screen are controls");
        await model.LoadMoreAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.List.ItemCount, Is.EqualTo(1 + 1 + 1 + 66), "the account, its albums, the heading and every track");
        Assert.That(view.GetVisualDescendants().OfType<NetworkTrackRow>().Count(), Is.InRange(1, 20), "the next page realizes nothing more");

        view.List.ScrollIntoView(view.List.ItemCount - 1);
        Dispatcher.UIThread.RunJobs();
        var rows = view.GetVisualDescendants().OfType<NetworkTrackRow>().ToList();
        Assert.That(rows, Has.Count.InRange(1, 20), "scrolled to the end, still only what is on the screen");
        Assert.That(rows.Select(r => r.Card), Does.Contain(model.Tracks[^1]));
        window.Close();
    }

    private sealed class CountingArtwork : Core.Sources.IArtworkSource
    {
        public List<(OutboundIntent? Intent, string Url)> Loads { get; } = [];

        public Task<byte[]?> LoadAsync(OutboundIntent? intent, string url, int sizePx, CancellationToken token)
        {
            lock (Loads)
                Loads.Add((intent, url));
            return Task.FromResult<byte[]?>(null);
        }
    }

    [AvaloniaTest]
    public async Task AnAccountOfManyReleases_AsksForAFewThingsAndIsOneRowOfTheJournal()
    {
        // A hundred releases, each with a tracklist that ends in IDs: the cards on the screen load their covers, the IDs are read
        // together, and the visit is one row of «Что приложение отправляло».
        var page = System.Text.Json.Nodes.JsonNode.Parse(SoundCloudFixtures.Read("user-albums.json"))!;
        var template = page["collection"]![3]!;
        var many = new System.Text.Json.Nodes.JsonArray();
        for (var i = 0; i < 100; i++)
        {
            var release = template.DeepClone();
            release["id"] = 900_000 + i;
            release["title"] = "Release " + i;
            release["artwork_url"] = "https://i1.sndcdn.com/artworks-release" + i + "-large.jpg";
            many.Add(release);
        }

        page["collection"] = many;
        _rig.Web.Json(u => u.Host == Core.Sources.SoundCloud.SoundCloudClient.ApiHost && u.AbsolutePath == "/users/" + Account + "/albums", page.ToJsonString());
        _rig.Web.Json(u => u.Host == Core.Sources.SoundCloud.SoundCloudClient.ApiHost && u.AbsolutePath == "/tracks", "[]");
        var artwork = new CountingArtwork();
        var model = Model();
        var view = new SoundCloudAccountView(model, new ServiceCollection().AddSingleton<Core.Sources.IArtworkSource>(artwork).BuildServiceProvider());
        var window = new Window { Content = view, Height = 800, Width = 400 };
        window.Show();
        await Settle(model);
        Dispatcher.UIThread.RunJobs();

        Assert.That(model.Albums, Has.Count.EqualTo(100));
        var cards = view.GetVisualDescendants().OfType<DesignSystem.Controls.AlbumCard>().Count();
        Assert.That(cards, Is.InRange(1, 10), "the shelf realizes the cards in view");
        Assert.That(artwork.Loads.Count(l => l.Url.Contains("artworks-release", StringComparison.Ordinal)), Is.EqualTo(cards),
            "a cover is loaded only for a card that is shown");
        Assert.That(_rig.Api.Count(u => u.AbsolutePath == "/tracks"), Is.EqualTo(1), "the IDs of the hundred tracklists in one request");
        Assert.That(_rig.Api.Count, Is.LessThanOrEqualTo(6), "the account, its releases, its playlists, its tracks and the IDs");
        Assert.That(artwork.Loads.Select(l => l.Intent), Has.All.SameAs(model.Intent), "the pictures belong to the visit");
        var rows = await _rig.Journal.ReadAsync();
        Assert.That(rows.Where(r => r.Provider == OutboundProvider.SoundCloud), Has.Exactly(1).Items, "one visit, one row");
        window.Close();
    }

    [AvaloniaTest]
    public async Task ThePageThatWentAwayWhileItRead_ReadsAgainWhenItIsBack()
    {
        var gated = new GatedWeb(_rig.Web, u => u.AbsolutePath == "/users/" + Account);
        var model = new SoundCloudAccountViewModel(new SoundCloudAccountRef(Account, "After The Burial"), _rig.NewCatalog(gated),
            new CollectionMatcher(_rig.Library.Database, new AlbumTotals()), NullLogger<SoundCloudAccountViewModel>.Instance);
        var view = new SoundCloudAccountView(model, new ServiceCollection().BuildServiceProvider());
        var window = new Window { Height = 800, Width = 400 };
        window.Show();

        window.Content = view;
        await Until(() => gated.Waiting == 1);
        window.Content = null;
        Dispatcher.UIThread.RunJobs();
        gated.Gate.TrySetResult();
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.That(model.State, Is.EqualTo(SoundCloudAccountState.Loading), "the cancelled reading changed nothing");
        Assert.That(model.Tracks, Is.Empty);

        window.Content = view;
        await Settle(model);

        Assert.That(model.State, Is.EqualTo(SoundCloudAccountState.Ready), "not «Загружаем аккаунт…» forever");
        Assert.That(model.Tracks, Has.Count.EqualTo(50));
        Assert.That(view.GetVisualDescendants().OfType<NetworkTrackRow>(), Is.Not.Empty);
        window.Close();
    }

    [Test]
    public async Task ANextPageThatWasCancelled_AddsNothingAndIsReadAgain()
    {
        var gated = new GatedWeb(_rig.Web, u => u.AbsolutePath.EndsWith("/tracks", StringComparison.Ordinal) && u.Query.Contains("offset=2010", StringComparison.Ordinal));
        var model = new SoundCloudAccountViewModel(new SoundCloudAccountRef(Account, "After The Burial"), _rig.NewCatalog(gated),
            new CollectionMatcher(_rig.Library.Database, new AlbumTotals()), NullLogger<SoundCloudAccountViewModel>.Instance);
        await model.LoadAsync();
        using var away = new CancellationTokenSource();

        var cancelled = model.LoadMoreAsync(away.Token);
        await Until(() => gated.Waiting == 1);
        away.Cancel();
        await cancelled;

        Assert.That(model.Tracks, Has.Count.EqualTo(50), "nothing of the cancelled page was added");
        Assert.That(model.HasMore, Is.True, "the cursor stayed on the page before");
        gated.Gate.TrySetResult();
        await model.LoadMoreAsync();
        Assert.That(model.Tracks, Has.Count.GreaterThan(50), "the same page is read again and added");
        Assert.That(gated.Waiting, Is.EqualTo(1), "the cancelled request never got its answer");
        Assert.That(_rig.Api.Count(u => u.Query.Contains("offset=2010", StringComparison.Ordinal)), Is.EqualTo(1), "the page was asked again");
        Assert.That(model.Tracks.Select(t => t.Primary.Ref).Distinct().Count(), Is.EqualTo(model.Tracks.Count));
    }

    [Test]
    public async Task AReleaseTheCollectionHasWhole_IsMarkedOwned()
    {
        await IndexAsync("Nothing Gold", 256_549);
        await IndexAsync("Death Keeps Us From Living", 270_106);
        var totals = new AlbumTotals();
        var model = new SoundCloudAccountViewModel(new SoundCloudAccountRef(Account, "After The Burial"), _rig.NewCatalog(),
            new CollectionMatcher(_rig.Library.Database, totals), NullLogger<SoundCloudAccountViewModel>.Instance, totals);

        await model.LoadAsync();

        var album = model.Albums.First(a => a.Raw.Id == "2030986269");
        Assert.That(album.Owned.State, Is.EqualTo(OwnedState.Yes), "«есть»: every track of its tracklist is in the collection");
        Assert.That(totals.Get(album.Raw.Ref), Has.Count.EqualTo(2));
        Assert.That(model.Albums.First(a => a.Raw.Id == "1387139281").Owned.State, Is.EqualTo(OwnedState.No));
    }

    [AvaloniaTest]
    public async Task TheButtonOfAnOwnedTrack_PlaysTheTrackOfTheCollection()
    {
        var local = await IndexAsync("Death Keeps Us From Living", 270_106);
        var playback = new Shell.CoordinatorPlayback();
        var model = Model();
        var view = new SoundCloudAccountView(model, new ServiceCollection().AddSingleton<Core.Playback.IPlaybackService>(playback).BuildServiceProvider());
        var window = new Window { Content = view, Height = 800, Width = 400 };
        window.Show();
        await Settle(model);
        var row = view.GetVisualDescendants().OfType<NetworkTrackRow>().Single(r => r.Card.Primary.Raw.Id == "1475484250");
        Assert.That(row.Card.Owned, Is.EqualTo(new OwnedMark(OwnedState.Yes, local)));

        row.GetVisualDescendants().OfType<DesignSystem.Controls.DownloadButton>().Single()
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Until(() => playback.Calls.Count > 0);

        Assert.That(playback.Calls, Is.EqualTo(new[] { "PlayContext(search)" }));
        Assert.That(playback.State.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new[] { local }), "the local track, not a download");
        window.Close();
    }

    [AvaloniaTest]
    public async Task ADownloadOfATrackLeadsToItsRowInTheDownloadsAndAChoiceIsMadeHere()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        await downloads.Coordinator.SetSoundCloudAsync(true);
        // The tracks of the account above are closed without an account; this one is not.
        _rig.Web.Route(u => u.AbsolutePath == "/users/" + Account + "/tracks",
            _ => FakeWeb.JsonAnswer($$"""{"collection":[{{SoundCloudFixtures.Read("track-downloadable.json")}}],"next_href":null}"""));
        await using var shell = ShellHarness.Create(height: 1600, configureRoots: (h, _) =>
            h.AddDownloads(new DownloadsViewModel(downloads.Coordinator, h.Navigator, h.Settings, time: downloads.Library.Time)));
        using var model = shell.Downloads!;
        using var routes = new ServiceCollection().AddSingleton<INavigator>(shell.Navigator).BuildServiceProvider();
        using var preview = new PreviewController(shell.Playback, shell.Playback, new Silent(), NullLogger<PreviewController>.Instance);
        using var network = new NetworkSearchActions(downloads.Coordinator, preview, new WishlistStore(shell.Library.Writer, shell.Library.Time),
            OnlineRig.Create(shell.Library, new FakeSource()), shell.Snackbars, routes, shell.Library.Time);
        using var services = new ServiceCollection().AddSingleton(shell.Shell).AddSingleton(shell.Snackbars).AddSingleton(network).BuildServiceProvider();
        shell.Navigator.Pages.Register<SoundCloudAccountRef>(_ => Model(), m => new SoundCloudAccountView((SoundCloudAccountViewModel)m, services));
        shell.Shell.SelectTab(TabId.Search);
        shell.Navigator.Open(new SoundCloudAccountRef(Account, "After The Burial"));
        shell.View.FinishTransitions();
        var stack = shell.Shell.SelectedTab.Stack;
        await Settle((SoundCloudAccountViewModel)stack.Top.ViewModel);
        shell.Pump();
        var row = stack.Top.View!.GetVisualDescendants().OfType<NetworkTrackRow>().Single();

        shell.Click(row.Button);
        await Until(() => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.ActionLabel, Is.EqualTo(OnlineSearchTexts.Open));
        var job = network.JobOf(row.Card)!.Id;
        Assert.That(row.Button.State, Is.EqualTo(DesignSystem.Controls.DownloadButtonState.Waiting));
        shell.Click(row.Button);
        Assert.That(stack.Top.Target, Is.EqualTo(new DownloadsRef(DownloadSegment.Downloads, job)));
        shell.View.HandleBack();
        shell.View.FinishTransitions();
        shell.Pump();

        await downloads.Store.ApplyAsync(job, DownloadTrigger.NeedsChoice, update: j => j with
        {
            CandidatesJson = DownloadCandidates.Write([new DownloadCandidate("one", "One", null, null, "SoundCloud", null)]),
        });
        await Until(() => row.Button.State == DesignSystem.Controls.DownloadButtonState.Choice);
        shell.Click(row.Button);
        Assert.That(stack.Top.Target, Is.TypeOf<SoundCloudAccountRef>());
        Assert.That(shell.View.Sheets.IsOpen, Is.True);
    }

    private sealed class Silent : IPreviewStreamResolver
    {
        public Task<Core.Playback.PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token) => throw new NotSupportedException();
    }

    private async Task<long> IndexAsync(string title, long durationMs)
    {
        await _rig.Library.IndexAsync(_rig.Library.Lib("After The Burial", title + ".mp3"), new Core.Library.Tags.TagSnapshot
        {
            Title = title, Artists = ["After The Burial"], AlbumArtist = "After The Burial", Album = "Embrace the Infinity", DurationMs = durationMs,
        });
        return _rig.Library.Read(c => c.Scalar<long>("SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id WHERE r.title = @t", ("@t", title)));
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True);
    }

    // The page reads the account itself when it is shown; the answers come on the thread of the screen.
    private static async Task Settle(SoundCloudAccountViewModel model)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (model.State == SoundCloudAccountState.Loading && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.That(model.State, Is.Not.EqualTo(SoundCloudAccountState.Loading));
    }

    [Test]
    public void TheJournalNamesThePreviewOfSoundCloud()
    {
        var label = typeof(OutboundLogViewModel).GetMethod("Format", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [new OutboundEntry(OutboundOperation.Preview, OutboundProvider.SoundCloud, DateTimeOffset.UnixEpoch, true, false),
                DateTimeOffset.UnixEpoch]) as OutboundLogRow;

        Assert.That(label!.Text, Is.EqualTo("Превью"));
        Assert.That(label.Detail, Does.StartWith("SoundCloud · "));
    }
}
