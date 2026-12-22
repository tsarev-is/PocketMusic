using Microsoft.Extensions.DependencyInjection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The «Загрузки» tab in the shell and its screen: segments, sections, banner, rows, sheets and the header actions.
/// </summary>
public sealed partial class DownloadsViewTests
{
    private sealed class DetailsPresenter(Func<Player.ITrackDetailsPresenter> presenter) : Player.ITrackDetailsPresenter
    {
        public void Show(long trackId) => presenter().Show(trackId);
    }

    /// <summary>
    /// The shell with «Загрузки» over the library of the harness.
    /// </summary>
    private sealed class Screen : IAsyncDisposable
    {
        private Screen(ShellHarness shell, DownloadsViewModel model, DownloadJobStore store, DownloadCoordinator coordinator, FakeBackgroundWork work,
            DownloadRunner runner)
        {
            Runner = runner;
            Shell = shell;
            Model = model;
            Store = store;
            Coordinator = coordinator;
            Work = work;
        }

        public ShellHarness Shell { get; }

        public DownloadsViewModel Model { get; }

        public DownloadJobStore Store { get; }

        public DownloadCoordinator Coordinator { get; }

        public FakeBackgroundWork Work { get; }

        public DownloadRunner Runner { get; }

        /// <summary>
        /// The screen; with <paramref name="replacement"/> its executor hands replacement candidates to the journal, in the
        /// staging of the directories the replacement returns.
        /// </summary>
        public static Screen Create(Action<ShellHarness>? before = null, Func<ShellHarness, FileSwapService>? swaps = null,
            Func<ShellHarness, FileSwapService, DownloadJobStore, IDownloadFiles, (IAppDirectories Directories, DownloadFileReplacement Publisher)>? replacement = null,
            FakeEngine? engine = null, FakeSource[]? sources = null, bool localSearch = false, ISearchTabRoot? searchRoot = null, bool access = true)
        {
            DownloadsViewModel? model = null;
            DownloadJobStore? store = null;
            DownloadCoordinator? coordinator = null;
            DownloadRunner? runner = null;
            var work = new FakeBackgroundWork();
            var shell = ShellHarness.Create(search: searchRoot, access: access, configureRoots: (h, roots) =>
            {
                before?.Invoke(h);
                IAppDirectories directories = new AppDirectories(Path.Combine(h.Library.Root, "files"), Path.Combine(h.Library.Root, "nobackup"));
                var files = new FakeDownloadFiles();
                var network = new FakeNetwork();
                store = new DownloadJobStore(h.Library.Writer, h.Library.Time, NullLogger<DownloadJobStore>.Instance);
                var journal = swaps?.Invoke(h);
                DownloadFileReplacement? publisher = null;
                if (journal is not null && replacement is not null)
                    (directories, publisher) = replacement(h, journal, store, files);
                runner = new DownloadRunner(store, engine ?? new FakeEngine(), new FakeVerifier(), new DirectPublishing(() => throw new InvalidOperationException()),
                    h.Library.Storage, network, files, directories, NullLogger<DownloadRunner>.Instance, replacement: publisher);
                coordinator = new DownloadCoordinator(store, runner, work, network, h.Library.Storage, files, directories, h.Settings,
                    NullLogger<DownloadCoordinator>.Instance);
                model = new DownloadsViewModel(coordinator, h.Navigator, h.Settings, h.Library.Storage, announcer: h.Announcer, time: h.Library.Time,
                    details: new DetailsPresenter(() => h.NowPlaying), swaps: journal);
                h.AddDownloads(model);
                if (sources is not null || localSearch)
                {
                    var index = new FakeIndexStatus();
                    var search = new SearchService(h.Library.Database, index, NullLogger<SearchService>.Instance);
                    var history = new SearchHistory(h.Library.Writer, h.Library.Database, h.Library.Time);
                    SearchPages.Root(roots, new SearchViewModel(search, history, new TestSearchHost(h), h.Playback, index,
                        h.Playback.Clock, online: sources is null ? null : OnlineRig.Create(h.Library, sources), settings: h.Settings));
                }
            });
            return new Screen(shell, model!, store!, coordinator!, work, runner!);
        }

        public async Task RefreshAsync()
        {
            await Model.RefreshAsync();
            Settle();
        }

        public void Open()
        {
            Shell.OpenDownloads();
            Settle();
        }

        public void Settle()
        {
            Shell.View.FinishTransitions();
            Shell.Pump();
            ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
            Shell.Pump();
        }

        public BottomSheet? Sheet() => Shell.View.GetVisualDescendants().OfType<BottomSheet>().LastOrDefault(s => s.IsEffectivelyVisible && s.IsEnabled);

        public SearchViewModel Search => (SearchViewModel)Shell.Shell.Tabs.Single(tab => tab.Id == TabId.Search).Stack.Root.ViewModel;

        public async ValueTask DisposeAsync()
        {
            Model.Dispose();
            (Shell.Shell.Tabs.Single(tab => tab.Id == TabId.Search).Stack.Root.ViewModel as SearchViewModel)?.Dispose();
            await Shell.DisposeAsync();
        }
    }

    private static DownloadRequest Track(string id, string title) => new(DownloadKind.Track, DownloadHarness.Item(id, title));

    [AvaloniaTest]
    public async Task SoulseekQueuePositionAppearsInWaitingAndWifiAndPeerErrorsHaveActions()
    {
        await using var s = Screen.Create();
        var hit = Sources.Soulseek.SoulseekFixture.Hit();
        var (id, _) = await s.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("Soulseek", "fake", Core.Sources.Soulseek.SoulseekReference.Address(hit), "Title")));
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Resolved);
        await s.Store.ApplyAsync(id, DownloadTrigger.TransferCondition, DownloadReason.PeerQueued, j => j with { ErrorDetail = "14" });
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Shell.View.GetVisualDescendants().OfType<TextBlock>().Any(text =>
            text.Text == "В очереди у пира · позиция 14"), Is.True);
        var surface = s.Shell.Find<Control>("DownloadRowSurface." + id);
        Assert.That(AutomationProperties.GetName(surface!), Does.Not.Contain("14"));
        await s.Store.ApplyAsync(id, DownloadTrigger.TransferCondition, DownloadReason.ConnectionLost);
        await s.RefreshAsync();
        Assert.That(s.Shell.View.GetVisualDescendants().OfType<TextBlock>().Any(text =>
            text.Text == "Соединение потеряно"), Is.True);
        await s.Store.ApplyAsync(id, DownloadTrigger.WaitForNetwork, DownloadReason.WifiRequired);
        await s.RefreshAsync();
        Assert.That(s.Shell.Find<Control>("DownloadAction.NetworkSettings." + id), Is.Not.Null);
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.PeerUnavailable);
        await s.RefreshAsync();
        Assert.That(s.Shell.Find<Control>("DownloadAction.OtherSource." + id), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task ImportedDownloadKeepsItsHistoricalSourceWithoutRetryOrSignIn()
    {
        await using var s = Screen.Create();
        var (id, _) = await s.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("Telegram", "c100/5", null, "Кукушка")));
        await s.Shell.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE download_job SET state='imported', finished_at=updated_at WHERE id=@id", ("@id", id)));
        s.Open();
        await s.RefreshAsync();
        var row = s.Model.Rows[id];
        Assert.That(row.SourceLine, Does.Contain("Telegram"));
        Assert.That(row.Actions, Does.Not.Contain(DownloadAction.Retry).And.Not.Contain(DownloadAction.SignIn));
    }

    [AvaloniaTest]
    public async Task FreeSpaceOpensStorageAndBackReturnsToDownloads()
    {
        await using var screen = Screen.Create();
        using var settings = new SettingsViewFixture(screen.Shell.Navigator, screen.Shell.Library.Storage);
        using var routes = SettingsViewTests.Register(screen.Shell, settings, new RecordingLibraryCommands());
        screen.Open();
        var (id, _) = await screen.Store.EnqueueAsync(Track("low-space", "Кукушка"));
        await screen.Store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.LowSpace);
        await screen.RefreshAsync();
        var downloads = screen.Shell.Shell.SelectedTab.Stack.Top;
        Assert.That(screen.Model.Rows[id].Actions, Does.Contain(DownloadAction.FreeSpace));
        await screen.Model.ExecuteAsync(screen.Model.Rows[id], DownloadAction.FreeSpace);
        screen.Settle();
        var target = screen.Shell.Shell.SelectedTab.Stack.Top;
        Assert.That(target.Target, Is.TypeOf<SettingsStorageRef>());
        Assert.That(target.View, Is.TypeOf<StorageSettingsView>());
        Assert.That(screen.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
        Assert.That(screen.Shell.View.HandleBack(), Is.True);
        screen.Settle();
        Assert.That(screen.Shell.Shell.SelectedTab.Stack.Top, Is.SameAs(downloads));
    }

    [AvaloniaTest]
    public async Task ThePageStandsOnceOverTheLibraryAndBackClosesIt()
    {
        await using var s = Screen.Create();
        s.Open();
        var stack = s.Shell.Shell.SelectedTab.Stack;
        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
        Assert.That(s.Shell.Find<Control>("Downloads")?.IsEffectivelyVisible, Is.True);
        var view = stack.Top.View;

        // Opened twice in a row: the same page.
        s.Open();
        Assert.That(stack.Pages, Has.Count.EqualTo(2));
        Assert.That(stack.Top.View, Is.SameAs(view));

        // Opened again from a page over it: it moves to the top, and «назад» leads to that page.
        s.Shell.Navigator.Open(new SettingsRef());
        s.Settle();
        s.Open();
        s.Settle();
        Assert.That(stack.Pages.Select(page => page.Target?.GetType()), Is.EqualTo(new[] { null, typeof(SettingsRef), typeof(DownloadsRef) }));
        Assert.That(s.Shell.Find<Control>("Downloads")?.IsEffectivelyVisible, Is.True);
        s.Shell.Click("DownloadsBack");
        s.Settle();
        Assert.That(stack.Top.Target, Is.TypeOf<SettingsRef>());
        s.Shell.View.HandleBack();
        s.Settle();
        Assert.That(stack.CanPop, Is.False);
        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
    }

    [AvaloniaTest]
    public async Task ThePageOpenInTwoTabsAsksOnceAndSearchIsAskedOnce()
    {
        await using var s = Screen.Create(localSearch: true);
        var id = (await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"))).Id;
        s.Shell.Shell.SelectTab(TabId.Search);
        s.Shell.Navigator.Open(new DownloadsRef());
        s.Settle();
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Shell.View.GetVisualDescendants().OfType<DownloadsView>().Count(), Is.EqualTo(2), "both pages are alive");

        var closed = 0;
        s.Shell.View.Sheets.Closed += _ => closed++;
        await s.Model.ExecuteAsync(s.Model.Rows[id], DownloadAction.Cancel);
        s.Settle();
        Assert.That(s.Sheet(), Is.Not.Null);
        Assert.That(closed, Is.Zero, "a second sheet would have closed the first");
        s.Shell.View.HandleBack();

        var focused = 0;
        s.Search.FocusRequested += _ => focused++;
        s.Model.FindMusic();
        s.Settle();
        Assert.That(focused, Is.EqualTo(1));
        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
        Assert.That(s.Shell.Shell.SelectedTab.Stack.CanPop, Is.False, "the search itself is shown, not «Загрузки» over it");
    }

    [AvaloniaTest]
    public async Task ATouchOutsideOfTheAppClosesWhatCoversThePageFirst()
    {
        await using var s = Screen.Create();
        s.Shell.StartAlbum();
        s.Shell.OpenNowPlaying();
        s.Shell.View.Sheets.Show(new BottomSheet(Ui.Text("Лист"), new Border()));
        s.Model.SelectSegment(DownloadSegment.Wishlist);

        s.Shell.Shell.OpenDownloadsFromOutside();
        s.Shell.Shell.OpenDownloadsFromOutside();
        s.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Shell.IsNowPlayingOpen, Is.False);
            Assert.That(s.Shell.View.HasSheet, Is.False);
            Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
            Assert.That(s.Shell.Shell.SelectedTab.Stack.Pages, Has.Count.EqualTo(2));
            Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Downloads));
        });
    }

    [AvaloniaTest]
    public async Task ThePageOpenedForAJobShowsItsRow()
    {
        await using var s = Screen.Create();
        var ids = new List<long>();
        for (var i = 0; i < 40; i++)
        {
            ids.Add((await s.Store.EnqueueAsync(Track("v" + i, "Трек " + i))).Id);
        }

        await s.RefreshAsync();
        var last = s.Model.Items.OfType<DownloadRowModel>().Last().Id;
        s.Shell.Navigator.Open(new DownloadsRef(DownloadSegment.Downloads, last));
        s.Settle();
        var view = (DownloadsView)s.Shell.Shell.SelectedTab.Stack.Top.View!;
        Assert.That(InSight(last), Is.True);

        // The page is open already: the other row comes into sight in it.
        var first = s.Model.Items.OfType<DownloadRowModel>().First().Id;
        Assert.That(InSight(first), Is.False);
        s.Shell.Navigator.Open(new DownloadsRef(DownloadSegment.Downloads, first));
        s.Settle();
        Assert.That(InSight(first), Is.True);

        // Another page in another tab: the row is shown there, the page left behind does not take it.
        s.Shell.Shell.SelectTab(TabId.Search);
        s.Settle();
        s.Shell.Navigator.Open(new DownloadsRef(DownloadSegment.Downloads, last));
        s.Settle();
        Assert.That(s.Shell.Shell.SelectedTab.Stack.Top.View, Is.Not.SameAs(view));
        view = (DownloadsView)s.Shell.Shell.SelectedTab.Stack.Top.View!;
        Assert.That(InSight(last), Is.True);

        bool InSight(long id) => view.GetVisualDescendants().OfType<DownloadRowView>().FirstOrDefault(row => ShellHarness.IsNamed(row, "DownloadRow." + id)) is { } row
            && row.TranslatePoint(default, view.Scroller) is { } top && top.Y >= -1 && top.Y + row.Bounds.Height <= view.Scroller.Bounds.Height + 1;
    }

    [AvaloniaTest]
    public async Task AnExpiredReplacementReviewShowsItsExpiryUntilHidden()
    {
        DataSafetyFixture? data = null;
        FileSwapService? swaps = null;
        await using var s = Screen.Create(swaps: h =>
        {
            data = DataSafetyFixture.Over(h.Library);
            return swaps = data.Swaps();
        });
        var old = await data!.Publisher.PublishAsync(data.Share(data.Stage("Старая копия")));
        var track = old.TrackId!.Value;
        var version = (await swaps!.GetVersionAsync(track))!;
        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track, version, data.Stage("Новая копия"), NeedsReview: true)]));
        s.Open();
        await s.RefreshAsync();
        Assert.That(ReviewRow(s).Description, Is.EqualTo("1 трек"));
        Assert.That(s.Model.AttentionCount, Is.EqualTo(1), "the copy waits for the owner");

        data.Library.Time.Advance(TimeSpan.FromDays(30));
        await swaps.ReconcileAsync();
        await s.RefreshAsync();
        var expired = ReviewRow(s);
        Assert.That(expired.Description, Is.EqualTo("Срок решения истёк"));
        Assert.That(s.Model.AttentionCount, Is.Zero, "there is nothing to decide any more");

        Assert.That(expired.FocusTarget, Is.Not.InstanceOf<Button>());
        s.Shell.Click(expired.GetVisualDescendants().OfType<Button>().Single(b =>
            (AutomationProperties.GetName(b) ?? b.Content as string) == "Скрыть"));
        await s.RefreshAsync();
        Assert.That(Rows(s), Is.Empty);

        static IEnumerable<SettingsRow> Rows(Screen s) => s.Shell.View.GetVisualDescendants().OfType<SettingsRow>()
            .Where(row => row.IsEffectivelyVisible && (AutomationProperties.GetName(row.FocusTarget) ?? "").StartsWith("Старая копия", StringComparison.Ordinal));

        static SettingsRow ReviewRow(Screen s) => Rows(s).Single();
    }

    [AvaloniaTest]
    public async Task TheDotOfTheLibraryComesWithAProblemBeforeThePageWasOpenedAndMovesNothing()
    {
        await using var s = Screen.Create();
        var dot = s.Shell.Get<Border>("TabDot.Library");
        var tab = s.Shell.Get<Button>("TabButton.Library");
        var places = Places();
        await s.Store.EnqueueAsync(Track("v1", "Кукушка"));
        await s.RefreshAsync();
        Assert.That(dot.IsVisible, Is.False, "what runs by itself asks for nothing");

        var id = (await s.Store.EnqueueAsync(Track("v2", "Пачка сигарет"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Blocked);

        // No one refreshes the list here: the model hears of the change itself.
        ShellHarness.RunUntil(() => dot.IsVisible);
        s.Shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(dot.Bounds.Size, Is.EqualTo(new Size(6, 6)));
            Assert.That(Places(), Is.EqualTo(places));
            Assert.That(AutomationProperties.GetName(tab), Is.EqualTo("Библиотека, есть загрузки, требующие внимания, вкладка, 3 из 3"));
            Assert.That(AutomationProperties.GetAccessibilityView(dot), Is.EqualTo(AccessibilityView.Raw));
        });

        // The open tab shows the number on its button instead.
        s.Shell.Shell.SelectTab(TabId.Library);
        s.Settle();
        Assert.That(dot.IsVisible, Is.False);
        Assert.That(AutomationProperties.GetName(tab), Is.EqualTo("Библиотека, вкладка, 3 из 3"));

        // A visit of the page solves nothing; the end of the job does.
        s.Open();
        s.Shell.Shell.SelectTab(TabId.Home);
        s.Settle();
        Assert.That(dot.IsVisible, Is.True);
        await s.Coordinator.RemoveAsync([id]);
        await s.RefreshAsync();
        Assert.That(dot.IsVisible, Is.False);

        List<Rect> Places() => s.Shell.Get<Grid>("TabButtons").GetVisualDescendants().OfType<TextBlock>().Select(s.Shell.BoundsInWindow).ToList();
    }

    [AvaloniaTest]
    public async Task TheUsualOpeningKeepsTheSegmentUnlessAProblemWaits()
    {
        await using var s = Screen.Create();
        s.Model.SelectSegment(DownloadSegment.Wishlist);
        s.Open();
        Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Wishlist));

        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.NeedsChoice);
        await s.RefreshAsync();
        s.Open();
        Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Downloads));
        s.Shell.Navigator.Open(new DownloadsRef(DownloadSegment.Wishlist));
        Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Wishlist), "what was added to the wishlist is shown there");
    }

    [AvaloniaTest]
    public async Task WithoutTheAccessToFilesTheDownloadsStayReachableFromTheLibrary()
    {
        await using var s = Screen.Create(access: false);
        var corner = s.Shell.Get<DownloadsButton>("AccessGateDownloads");
        Assert.That(corner.IsEffectivelyVisible, Is.False, "«Главная» has the settings there");
        s.Shell.Shell.SelectTab(TabId.Library);
        s.Settle();
        Assert.That(s.Shell.Shell.IsTabContentGated, Is.True);

        s.Shell.Tap(corner.Button);
        s.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Find<Control>("Downloads")?.IsEffectivelyVisible, Is.True);
            Assert.That(s.Shell.Get<Control>("AccessGate").IsVisible, Is.False);
            Assert.That(corner.IsVisible, Is.False);
        });
        s.Shell.View.HandleBack();
        s.Settle();
        Assert.That(corner.IsEffectivelyVisible && s.Shell.Get<Control>("AccessGate").IsVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task Segments_StartOnDownloadsAndAreRemembered()
    {
        await using var s = Screen.Create();
        s.Open();
        Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Downloads));
        Assert.That(s.Shell.Get<Control>("DownloadsEmpty").IsEffectivelyVisible, Is.True);

        s.Shell.Click("SegmentWishlist");
        s.Shell.Click("TabButton.Home");
        s.Settle();
        s.Open();

        Assert.Multiple(() =>
        {
            Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Wishlist));
            Assert.That(s.Shell.Get<Control>("WishlistEmpty").IsEffectivelyVisible, Is.True);
            Assert.That(s.Shell.Get<Control>("DownloadList").IsEffectivelyVisible, Is.False);
            Assert.That(s.Shell.Settings.Get(DownloadsViewModel.SegmentKey), Is.EqualTo("Wishlist"));
            Assert.That(new DownloadsViewModel(s.Coordinator, s.Shell.Navigator, s.Shell.Settings).Segment, Is.EqualTo(DownloadSegment.Wishlist),
                "the choice survives a restart");
        });
    }

    [AvaloniaTest]
    public async Task EmptyScreen_FindMusicOpensTheSearch()
    {
        await using var s = Screen.Create();
        s.Open();
        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Get<Control>("DownloadsEmpty").IsEffectivelyVisible, Is.True);
            Assert.That(s.Shell.Get<Control>("DownloadsToolbar").IsEffectivelyVisible, Is.False);
        });

        s.Shell.Tap(s.Shell.Get<Button>("FindMusicButton"));
        s.Settle();

        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
    }

    [AvaloniaTest]
    public async Task OtherSourceOpensTrackSearchAndRemembersTheQueryWithoutFocusingTheField()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var youtube = new FakeSource { PlansOwnVariants = true, Gate = release };
        var soundcloud = new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud", PlansOwnVariants = true, Gate = release };
        await using var s = Screen.Create(sources: [youtube, soundcloud]);
        var (id, _) = await s.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("YouTubeMusic", "failed", null, "Спартак", "Dessar")));
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Unavailable);
        var focusRequests = 0;
        s.Search.FocusRequested += _ => focusRequests++;
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.OtherSource." + id);
        s.Settle();
        var query = s.Shell.Get<TextBox>("SearchQuery");
        var tracks = s.Shell.Get<Chip>("ChipTracks");
        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
            Assert.That(s.Search.Mode, Is.EqualTo(SearchMode.FindAndDownload));
            Assert.That(query.Text, Is.EqualTo("Dessar Спартак"));
            Assert.That(tracks.IsEffectivelyVisible && tracks.Selected, Is.True);
            Assert.That(s.Search.OnlineState, Is.EqualTo(OnlineScreenState.Searching));
            Assert.That(s.Shell.Find<Control>("OnlineFilters"), Is.Null);
            Assert.That(query.IsFocused, Is.False);
            Assert.That(focusRequests, Is.Zero);
        });

        release.SetResult();
        ShellHarness.PumpUntil(() => s.Search.Online?.Searching == false && s.Search.RecentQueries.Count > 0);
        Assert.Multiple(() =>
        {
            Assert.That(youtube.Calls, Is.EqualTo(new[] { ("Dessar Спартак", OutboundOperation.SourceSearch) }));
            Assert.That(soundcloud.Calls, Is.EqualTo(youtube.Calls));
            Assert.That(s.Search.RecentQueries.Select(q => q.Query), Is.EqualTo(new[] { "Dessar Спартак" }));
        });
    }

    [AvaloniaTest]
    public async Task SubmittingAnOnlineQueryRemembersItAndRetryKeepsTheSameHistory()
    {
        var youtube = new FakeSource();
        await using var s = Screen.Create(sources: [youtube]);
        var history = new SearchHistory(s.Shell.Library.Writer, s.Shell.Library.Database, s.Shell.Library.Time);
        await s.Search.SelectModeAsync(SearchMode.FindAndDownload);
        await s.Search.SetQueryAsync("Dessar Spartak", SearchInput.Pasted);
        await s.Search.SubmitAsync();
        await history.RecordQueryAsync("Another query");
        var recent = await history.QueriesAsync();
        Assert.That(recent.Select(item => item.Query), Is.EqualTo(new[] { "Another query", "Dessar Spartak" }));

        await s.Search.RetryAsync();

        Assert.That(youtube.Calls.Select(call => call.Query), Is.EqualTo(new[] { "Dessar Spartak", "Dessar Spartak" }));
        Assert.That(await history.QueriesAsync(), Is.EqualTo(recent));
    }

    [AvaloniaTest]
    public async Task OtherSourceMarksOnlyTheExactFailedCopyAndShowsItLast()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = Raws.Track("same-id", "Spartak", "Dessar");
        var youtube = new FakeSource
        {
            Results = _ => [failed],
        };
        var soundcloud = new FakeSource
        {
            Id = "SoundCloud", DisplayName = "SoundCloud", Gate = release,
            Results = _ => [failed with { Source = "SoundCloud", Officiality = 0.9 }],
        };
        var more = new FakeSource
        {
            Id = "Bandcamp", DisplayName = "Bandcamp", Gate = release,
            Results = _ => [failed with { Source = "Bandcamp", Id = "other", Officiality = 0.8 }],
        };
        await using var s = Screen.Create(sources: [youtube, soundcloud, more]);
        var (id, _) = await s.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem(failed.Source, failed.Id, null, failed.Title, "Dessar")));
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Unavailable);
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.OtherSource." + id);
        s.Settle();
        ShellHarness.PumpUntil(() => s.Search.Online?.Tracks.Count == 1);
        s.Shell.Pump();
        var onlyCopy = s.Shell.Get<Button>("NetworkTrackOpen");
        Assert.That(AutomationProperties.GetName(onlyCopy), Does.Contain("не скачалась"));

        release.SetResult();
        ShellHarness.PumpUntil(() => s.Search.Online?.Searching == false);
        s.Shell.Pump();
        var card = s.Search.Online!.Tracks.Single();
        Assert.Multiple(() =>
        {
            Assert.That(card.Primary.Raw.DownloadFailed, Is.False);
            Assert.That(card.Copies.Select(c => c.Raw.DownloadFailed), Is.EqualTo(new[] { false, false, true }));
            Assert.That(card.Alternatives.Last().Ref, Is.EqualTo(failed.Ref));
        });
        s.Search.SetFilter(new ResultFilter(Source: failed.Source));
        s.Shell.Pump();
        var filtered = s.Search.Shown!.Tracks.Single();
        Assert.Multiple(() =>
        {
            Assert.That(filtered.Primary.Raw.Source, Is.EqualTo(failed.Source));
            Assert.That(filtered.Primary.Ref, Is.EqualTo(failed.Ref));
            Assert.That(filtered.Primary.Raw.DownloadFailed, Is.True);
            Assert.That(AutomationProperties.GetName(s.Shell.Get<Button>("NetworkTrackOpen")), Does.Contain("не скачалась"));
        });
        s.Search.ResetFilter();
        s.Shell.Pump();

        var previous = App.Services;
        using var services = new ServiceCollection().AddSingleton(s.Shell.Snackbars).BuildServiceProvider();
        try
        {
            App.Services = new LayeredServices(services, previous);
            s.Shell.Click("NetworkTrackOpen");
        }
        finally
        {
            App.Services = previous;
        }
        s.Settle();
        var actions = s.Sheet();
        Assert.That(actions, Is.Not.Null);
        var otherCopies = actions!.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Другие копии (2)");
        s.Shell.Click(otherCopies);
        s.Settle();
        var copies = s.Sheet();
        Assert.That(copies, Is.Not.Null);
        var options = copies!.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "CopyOption").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(options, Has.Count.EqualTo(2));
            Assert.That(AutomationProperties.GetName(options[0]), Does.Not.Contain("не скачалась"));
            Assert.That(AutomationProperties.GetName(options[1]), Does.Contain("YouTube Music").And.EndsWith("не скачалась"));
            Assert.That(options[1].GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.EndsWith("не скачалась", StringComparison.Ordinal) == true),
                Is.True);
        });
    }

    [AvaloniaTest]
    public async Task OtherSourceUsesTheAlbumChipAndListsTheFailedAlbumSourceLast()
    {
        var failed = Raws.Album("release", "An Album", "Dessar");
        var youtube = new FakeSource { Results = _ => [failed] };
        var soundcloud = new FakeSource
        {
            Id = "SoundCloud", DisplayName = "SoundCloud", Results = _ => [failed with { Source = "SoundCloud", Id = "other" }],
        };
        await using var s = Screen.Create(sources: [youtube, soundcloud]);
        var (id, _) = await s.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Album,
            new DownloadItem(failed.Source, failed.Id, null, "Dessar · An Album", "Dessar", failed.Title)));
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Blocked);
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.OtherSource." + id);
        s.Settle();
        ShellHarness.PumpUntil(() => s.Search.Online?.Searching == false);
        s.Shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Get<TextBox>("SearchQuery").Text, Is.EqualTo("Dessar An Album"));
            Assert.That(s.Shell.Get<Chip>("ChipAlbums").Selected, Is.True);
            Assert.That(s.Search.Online!.Albums.Single().AllSources.Select(copy => (copy.Source, copy.DownloadFailed)),
                Is.EqualTo(new[] { ("SoundCloud", false), ("YouTubeMusic", true) }));
            Assert.That(s.Shell.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible
                && t.Text != null && t.Text.Contains("SoundCloud; YouTube Music · не скачалась", StringComparison.Ordinal)), Is.True);
        });
    }

    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("Title from the link")]
    public async Task OtherSourceOfALinkSearchesOnlyWhenTheSourceGaveATitle(string? title)
    {
        var youtube = new FakeSource { Results = _ => title is null ? [] : [Raws.Track("failed", title, "Dessar")] };
        await using var s = Screen.Create(sources: [youtube]);
        var link = DownloadLinks.Parse("https://www.youtube.com/watch?v=failed")!;
        var (id, _) = await s.Store.EnqueueAsync(link.Request(youtubeEnabled: true));
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Unavailable,
            j => j with { Artist = "Dessar", Title = title ?? j.Title, Link = j.Link! with { TitleResolved = title is not null } });
        await s.Search.SetQueryAsync("Earlier query");
        var focusRequests = 0;
        s.Search.FocusRequested += _ => focusRequests++;
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.OtherSource." + id);
        s.Settle();
        if (title is not null)
        {
            ShellHarness.PumpUntil(() => s.Search.Online?.Searching == false);
            Assert.That(s.Search.Online!.Tracks.Single().Primary.Raw.DownloadFailed, Is.True);
        }

        var query = title is null ? "" : $"Dessar {title}";
        var field = s.Shell.Get<TextBox>("SearchQuery");
        Assert.Multiple(() =>
        {
            Assert.That(s.Search.Mode, Is.EqualTo(SearchMode.FindAndDownload));
            Assert.That(field.Text ?? "", Is.EqualTo(query));
            Assert.That(s.Search.Chip, Is.EqualTo(title is null ? SearchChip.All : SearchChip.Tracks));
            Assert.That(youtube.Calls.Select(call => call.Query), Is.EqualTo(title is null ? [] : new[] { query }));
            Assert.That(field.IsFocused, Is.EqualTo(title is null));
            Assert.That(focusRequests, Is.EqualTo(title is null ? 1 : 0));
        });
    }

    [AvaloniaTest]
    public async Task OtherSourceOfASharedSoundCloudTrackSearchesUnderTracks()
    {
        var youtube = new FakeSource { Results = _ => [Raws.Track("other", "Airbag", "Radiohead")] };
        await using var s = Screen.Create(sources: [youtube]);
        var link = DownloadLinks.Parse("https://soundcloud.com/radiohead/airbag")!;
        Assert.That(link.Type, Is.EqualTo(LinkType.Unknown), "the address alone does not tell a track");
        var (id, _) = await s.Store.EnqueueAsync(link.Request(youtubeEnabled: true));
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.SubscriptionOnly,
            j => j with { Artist = "Radiohead", Title = "Airbag", SourceId = "42", Link = j.Link! with { TitleResolved = true } });
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.OtherSource." + id);
        s.Settle();
        ShellHarness.PumpUntil(() => s.Search.Online?.Searching == false);
        s.Shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Get<TextBox>("SearchQuery").Text, Is.EqualTo("Radiohead Airbag"));
            Assert.That(s.Search.Chip, Is.EqualTo(SearchChip.Tracks));
            Assert.That(s.Shell.Get<Chip>("ChipTracks").Selected, Is.True);
            Assert.That(s.Shell.Get<Chip>("ChipAll").Selected, Is.False);
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task OtherSourceFocusesSearchWhenTheRootCannotRunTheOnlineIntent(bool localSearch)
    {
        var fallback = localSearch ? null : new FakeSearchRoot();
        await using var s = Screen.Create(localSearch: localSearch, searchRoot: fallback);
        var (id, _) = await s.Store.EnqueueAsync(Track("failed", "Спартак"));
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Unavailable);
        var root = s.Shell.Shell.Tabs.Single(tab => tab.Id == TabId.Search).Stack.Root.ViewModel;
        var focusRequests = 0;
        if (root is SearchViewModel search)
            search.FocusRequested += _ => focusRequests++;
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.OtherSource." + id);
        s.Settle();

        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
        if (fallback is null)
        {
            Assert.That(focusRequests, Is.EqualTo(1));
            Assert.That(s.Shell.Get<TextBox>("SearchQuery").IsFocused, Is.True);
        }
        else
        {
            Assert.That(fallback.Focused, Is.EqualTo(1));
        }
    }

    [AvaloniaTest]
    public async Task OtherSourceWithTwoSavedCandidatesOpensTheChoiceInDownloads()
    {
        var youtube = new FakeSource();
        await using var s = Screen.Create(sources: [youtube]);
        var (id, _) = await s.Store.EnqueueAsync(Track("failed", "Спартак"));
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Unavailable, j => j with
        {
            CandidatesJson = DownloadCandidates.Write([
                new DownloadCandidate("one", "Спартак", null, null, "YouTubeMusic", null),
                new DownloadCandidate("two", "Спартак", null, null, "SoundCloud", null),
            ]),
        });
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.OtherSource." + id);
        s.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
            Assert.That(s.Sheet()?.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Нужен ваш выбор"), Is.True);
            Assert.That(s.Shell.Find<Button>("NoneFitsButton"), Is.Not.Null);
            Assert.That(youtube.Calls, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task MovingADownloadToDoneWaitsForReleaseAndKeepsTheWaitingRow()
    {
        await using var s = Screen.Create();
        var active = (await s.Store.EnqueueAsync(Track("first", "First"))).Id;
        await s.Store.ApplyAsync(active, DownloadTrigger.Start);
        var waiting = (await s.Store.EnqueueAsync(Track("second", "Second"))).Id;
        s.Open();
        await s.RefreshAsync();
        var row = s.Shell.Get<Control>("DownloadRow." + waiting);
        var detached = false;
        row.DetachedFromVisualTree += (_, _) => detached = true;
        var point = s.Shell.BoundsInWindow(s.Shell.Get<Button>("DownloadRowSurface." + waiting)).Center;
        var before = s.Model.Items.ToList();
        s.Shell.Window.MouseDown(point, MouseButton.Left);
        try
        {
            await s.Store.ApplyAsync(active, DownloadTrigger.AlreadyImported);
            await s.RefreshAsync();
            Assert.That(s.Model.Items, Is.EqualTo(before));
        }
        finally { s.Shell.Window.MouseUp(point, MouseButton.Left); }
        ShellHarness.PumpUntil(() => s.Model.Items.OfType<DownloadSectionHeader>().Any(h => h.Section == DownloadSection.Done));
        Assert.That(s.Model.Items.OfType<DownloadRowModel>().Select(r => r.Id), Is.EqualTo(new[] { waiting, active }));
        Assert.That(detached, Is.False);
        Assert.That(s.Shell.Get<Control>("DownloadRow." + waiting), Is.SameAs(row));
    }

    [AvaloniaTest]
    public async Task Sections_AppearInOrderAndEmptyOnesAreLeftOut()
    {
        await using var s = Screen.Create();
        var choice = (await s.Store.EnqueueAsync(Track("v1", "Выбор"))).Id;
        await s.Store.ApplyAsync(choice, DownloadTrigger.NeedsChoice);
        var failed = (await s.Store.EnqueueAsync(Track("v2", "Ошибка"))).Id;
        await s.Store.ApplyAsync(failed, DownloadTrigger.Fail, DownloadReason.Blocked);
        var active = (await s.Store.EnqueueAsync(Track("v3", "Активная"))).Id;
        await s.Store.ApplyAsync(active, DownloadTrigger.Start);
        await s.Store.ApplyAsync(active, DownloadTrigger.Resolved, update: j => j with { BytesDone = 1_000_000, BytesTotal = 4_000_000, Speed = 500_000 });
        await s.Store.EnqueueAsync(Track("v4", "Ждёт"));
        var done = (await s.Store.EnqueueAsync(Track("v5", "Готово"))).Id;
        await s.Store.ApplyAsync(done, DownloadTrigger.AlreadyImported);
        s.Open();
        await s.RefreshAsync();

        // The list builds only the rows on the screen: the order is read from its items, the first headers from the screen.
        var list = s.Shell.Get<Control>("DownloadList");
        var shown = list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name?.StartsWith("Section.", StringComparison.Ordinal) == true)
            .OrderBy(t => t.TranslatePoint(default, list)?.Y).Select(t => t.Text).ToList();
        var headers = s.Model.Items.OfType<DownloadSectionHeader>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(headers.Select(x => DownloadTexts.SectionTitle(x.Section)),
                Is.EqualTo(new[] { "Нужно ваше действие", "Ошибки", "Активные", "Ожидают", "Готово" }));
            Assert.That(shown, Is.Not.Empty);
            Assert.That(shown, Is.EqualTo(headers.Take(shown.Count).Select(x => DownloadTexts.SectionTitle(x.Section))));
            Assert.That(s.Shell.Find<Button>("DownloadAction.ChooseVersion." + choice)?.IsEffectivelyVisible, Is.True);
            Assert.That(s.Model.Rows[failed].Actions, Does.Contain(DownloadAction.Retry));
            Assert.That(headers[^1].CanClear, Is.True, "«Очистить» of «Готово»");
        });
    }

    [AvaloniaTest]
    public async Task Row_ShowsAShortStatusAndTheBytesOnlyWhenOpened()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Resolved, update: j => j with { BytesDone = 12_400_000, BytesTotal = 31_000_000, Speed = 1_200_000, Quality = "Opus 160" });
        s.Open();
        await s.RefreshAsync();
        var transfer = s.Shell.Get<TextBlock>("DownloadTransfer." + id);
        var surface = s.Shell.Get<Button>("DownloadRowSurface." + id);

        Assert.Multiple(() =>
        {
            Assert.That(transfer.IsEffectivelyVisible, Is.False, "bytes and speed are hidden in the closed row");
            Assert.That(AutomationProperties.GetName(surface), Is.EqualTo("Трек „Кукушка“, скачивается"));
            Assert.That(AutomationProperties.GetName(surface), Does.Not.Contain("%"));
            Assert.That(s.Model.Rows[id].Percent, Is.EqualTo("40 %"));
            Assert.That(s.Model.Rows[id].SourceLine, Is.EqualTo("YouTube Music · Opus 160"));
        });

        s.Shell.Click(surface);

        Assert.Multiple(() =>
        {
            Assert.That(transfer.IsEffectivelyVisible, Is.True);
            Assert.That(transfer.Text, Is.EqualTo("12,4 / 31 МБ · 1,2 МБ/с · ~15 с"));
        });
    }

    [AvaloniaTest]
    public async Task ACandidateWaitingForReviewIsNoError_OpensItsReview_AndShowsTheOwnersDecision()
    {
        DataSafetyFixture? data = null;
        var decoder = new Analysis.CopyVerificationStorageTests.Decoder();
        var engine = new FakeEngine();
        await using var s = Screen.Create(swaps: h =>
        {
            data = DataSafetyFixture.Over(h.Library);
            return data.Swaps(verifier: new Core.Analysis.CopyVerifier(decoder, new ReplacementReviewStateTests.Conditions(), h.Library.Time,
                NullLogger<Core.Analysis.CopyVerifier>.Instance), audio: decoder);
        }, replacement: (h, swaps, store, files) => (data!.Directories, new DownloadFileReplacement(h.Library.Writer, swaps, data.Files,
            new NoDecoder(), store, files, data.Directories, h.Library.Storage, h.Library.Tags, h.Library.Events, h.Library.MediaIndex,
            h.Library.ScanGate, NullLogger<DownloadFileReplacement>.Instance)), engine: engine);
        var swaps = data!.Swaps();
        // The track's file says one ISRC and the library another: the copy check asks the owner about any candidate.
        var track = await ReplacementReviewStateTests.PublishWithIsrcConflictAsync(data);
        var version = (await swaps.GetVersionAsync(track))!;
        engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var waiting = (await s.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, Track("better", "Другая копия")))!.Value;
        await DownloadHarness.RunUntilIdleAsync(s.Runner);
        // Another track's candidate whose sound differs: the owner chose it, and answers for it too.
        var second = (await data.Publisher.PublishAsync(data.Share(data.Stage("Звезда")))).TrackId!.Value;
        decoder.Alignment = Analysis.CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 };
        engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var other = (await s.Coordinator.EnqueueReplacementAsync(second, (await swaps.GetVersionAsync(second))!, FileSwapKind.Manual,
            Track("other", "Ещё копия")))!.Value;
        await DownloadHarness.RunUntilIdleAsync(s.Runner);
        Assert.That((await s.Store.GetAsync(waiting))!.ErrorDetail, Is.EqualTo(FileSwapService.IsrcConflict), "the reason the check found");
        s.Open();
        await s.RefreshAsync();

        var open = s.Shell.Get<Control>("DownloadAction.Open." + waiting);
        var surface = s.Shell.Get<Button>("DownloadRowSurface." + waiting);
        var texts = Texts(s);
        Assert.Multiple(() =>
        {
            Assert.That(Texts(s, "DownloadRow." + waiting), Does.Contain("Ждёт проверки: другой ISRC"));
            Assert.That(Texts(s, "DownloadRow." + other), Does.Contain("Ждёт проверки: нет уверенности, что запись та же"));
            Assert.That(open.IsEffectivelyVisible, Is.True);
            Assert.That(AutomationProperties.GetName(surface), Does.EndWith(". Открыть"));
            Assert.That(s.Model.Rows[waiting].Actions, Is.EqualTo(new[] { DownloadAction.OpenReview }));
            Assert.That(s.Model.Rows[waiting].IsError, Is.False, "no error mark");
            Assert.That(s.Model.Rows[other].IsError, Is.False);
            Assert.That(texts, Does.Not.Contain(DownloadTexts.SectionTitle(DownloadSection.Errors)));
            Assert.That(texts.Any(t => t.Contains('—') || t.Contains('→')), Is.False);
        });

        // «Открыть» leads to the row in «Нужна проверка»: its sheet with the decision and «Послушать новую».
        var previous = App.Services;
        var listened = new ListenedCopies();
        App.Services = new LayeredServices(new ServiceCollection().AddSingleton<IStagedCopyPreview>(listened).BuildServiceProvider(), previous);
        try
        {
            s.Shell.Click(surface);
            ShellHarness.PumpUntil(() => s.Sheet() is not null);
        }
        finally
        {
            App.Services = previous;
        }
        var sheet = s.Sheet();
        Assert.That(sheet, Is.Not.Null);
        s.Shell.Click(sheet!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ListenNew"));
        Assert.Multiple(() =>
        {
            Assert.That(listened.Paths.Single(), Does.StartWith(data.Directories.StagingDirectory), "the copy in staging plays");
            Assert.That(sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Коды ISRC различаются"));
        });
        s.Shell.Click(sheet!.GetVisualDescendants().OfType<Button>().Single(b =>
            (AutomationProperties.GetName(b) ?? b.Content as string) == "Оставить как есть"));
        ShellHarness.PumpUntil(() => Texts(s, "DownloadRow." + waiting).Contains("Оставлен прежний файл"));

        Assert.Multiple(() =>
        {
            Assert.That(s.Model.Rows[waiting].Actions, Is.EqualTo(new[] { DownloadAction.Open }), "a decided row opens the track");
            Assert.That(data.Library.Read(c => c.Scalar<string>($"SELECT state FROM file_swap WHERE download_job_id={waiting}")), Is.EqualTo("cancelled"));
        });

        static List<string> Texts(Screen s, string? under = null) =>
            (under is null ? s.Shell.View : s.Shell.Get<Control>(under)).GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text is not null).Select(t => t.Text!).ToList();
    }

    [AvaloniaTest]
    public async Task AnUncertainCopyIsReplacedOnlyAnyway_AndTheSnackbarNamesOneTrackWithUndo()
    {
        DataSafetyFixture? data = null;
        var decoder = Analysis.CopyVerificationStorageTests.Decoder.Doubtful();
        var engine = new FakeEngine();
        await using var s = Screen.Create(swaps: h =>
        {
            data = DataSafetyFixture.Over(h.Library);
            return data.Swaps(verifier: new Core.Analysis.CopyVerifier(decoder, new ReplacementReviewStateTests.Conditions(), h.Library.Time,
                NullLogger<Core.Analysis.CopyVerifier>.Instance), audio: decoder);
        }, replacement: (h, swaps, store, files) => (data!.Directories, new DownloadFileReplacement(h.Library.Writer, swaps, data.Files,
            new NoDecoder(), store, files, data.Directories, h.Library.Storage, h.Library.Tags, h.Library.Events, h.Library.MediaIndex,
            h.Library.ScanGate, NullLogger<DownloadFileReplacement>.Instance)), engine: engine);
        var swaps = data!.Swaps();
        var track = (await data.Publisher.PublishAsync(data.Share(data.Stage("Кукушка")))).TrackId!.Value;
        var version = (await swaps.GetVersionAsync(track))!;
        engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var waiting = (await s.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, Track("better", "Кукушка")))!.Value;
        await DownloadHarness.RunUntilIdleAsync(s.Runner);
        Assert.That(data.Library.Read(c => c.Scalar<string?>($"SELECT error_code FROM file_swap WHERE download_job_id={waiting}")), Is.Null,
            "the check is not sure, without a conflict to name");
        s.Open();
        await s.RefreshAsync();

        var previous = App.Services;
        using var messages = new PocketMusic.DesignSystem.SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout(60));
        App.Services = new LayeredServices(new ServiceCollection().AddSingleton(messages).BuildServiceProvider(), previous);
        try
        {
            s.Shell.Click(s.Shell.Get<Button>("DownloadRowSurface." + waiting));
            ShellHarness.PumpUntil(() => s.Sheet() is not null);
            var labels = s.Sheet()!.GetVisualDescendants().OfType<Button>().Select(b => AutomationProperties.GetName(b) ?? b.Content as string).ToList();
            Assert.That(labels, Does.Contain("Заменить всё равно").And.Not.Contain("Заменить"));

            using var measuring = new ManualResetEventSlim();
            decoder.OnAnalyze = () => measuring.Wait(TimeSpan.FromSeconds(30));
            Assert.That(s.Model.AttentionCount, Is.EqualTo(1));
            s.Shell.Click(s.Sheet()!.GetVisualDescendants().OfType<Button>().Single(b =>
                (AutomationProperties.GetName(b) ?? b.Content as string) == "Заменить всё равно"));

            // The copy is measured and moved for a while: its row says so, and asks nothing more.
            ShellHarness.PumpUntil(() => s.Sheet() is null
                && s.Shell.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Заменяем файл"));
            s.Shell.Click(s.Shell.Get<Button>("DownloadRowSurface." + waiting));
            Assert.Multiple(() =>
            {
                Assert.That(messages.Current, Is.Null, "nothing is replaced yet");
                Assert.That(s.Model.AttentionCount, Is.Zero);
                Assert.That(s.Model.Items.OfType<FileSwapReview>(), Is.Empty);
                Assert.That(s.Sheet(), Is.Null, "the question is answered: its row does not ask it again");
            });
            measuring.Set();
            ShellHarness.PumpUntil(() => messages.Current is not null);
            Assert.That(s.Model.Items.OfType<DownloadsViewModel.ReplacingCopy>(), Is.Empty);
        }
        finally
        {
            App.Services = previous;
        }

        Assert.Multiple(() =>
        {
            Assert.That(messages.Current!.Text, Is.EqualTo("Копия заменена"), "one track, not «Копии заменены»");
            Assert.That(messages.Current.Operation, Is.Not.Null, "with «Отменить»");
            Assert.That(data.Library.Read(c => c.Scalar<long>($"SELECT file_id FROM track_file WHERE track_id={track} AND is_primary=1")),
                Is.Not.EqualTo(version.FileId));
        });
    }

    private sealed class ListenedCopies : IStagedCopyPreview
    {
        public List<string> Paths { get; } = [];

        public void Play(string path, string title) => Paths.Add(path);
    }

    private sealed class LayeredServices(IServiceProvider own, IServiceProvider? fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => own.GetService(serviceType) ?? fallback?.GetService(serviceType);
    }

    private sealed class NoDecoder : Core.Analysis.IAudioAnalyzer
    {
        public Core.Analysis.AudioMeasurements Analyze(string path, CancellationToken token) => throw new NotSupportedException();
    }

    [AvaloniaTest]
    public async Task ReplacementCandidateRow_NamesItsTrack_AndOpenLeadsToThatTrack()
    {
        await using var s = Screen.Create();
        const long track = 701, file = 702, release = 703;
        const string title = "Кукушка", artist = "Кино";
        var sha = new string('c', 64);
        await s.Shell.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name) VALUES(704,'Кино','кино','Кино');
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at) VALUES(703,'Группа крови','группа крови',704,1);
            INSERT INTO recording(id,title) VALUES(705,'Кукушка');
            INSERT INTO recording_artist(recording_id,artist_id) VALUES(705,704);
            INSERT INTO track(id,recording_id,release_id,title_norm,added_at) VALUES(701,705,703,'кукушка',1);
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at,sha256) VALUES(702,'/music/kukushka.mp3',4000,1,'mp3','mp3',1,@sha);
            INSERT INTO track_file(track_id,file_id,is_primary) VALUES(701,702,1);
            """, ("@sha", sha)));
        var queued = await s.Store.EnqueueReplacementAsync(track, new FileSwapVersion(file, sha), FileSwapKind.Manual, Track("better", "Другая копия"));
        var id = queued!.Value.Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = "/staging/better.webm" });
        await s.Store.ApplyAsync(id, DownloadTrigger.Verified);
        await s.Store.ApplyAsync(id, DownloadTrigger.Published, update: j => j with { StagedFile = null, Quality = "Opus 160" });
        s.Open();
        await s.RefreshAsync();

        var row = s.Shell.Get<Control>("DownloadRow." + id);
        var texts = row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        var open = s.Shell.Get<Control>("DownloadAction.Open." + id);
        Assert.Multiple(() =>
        {
            Assert.That(texts, Does.Contain($"Копия лучше для: {artist} - {title}"));
            Assert.That(texts, Does.Contain("YouTube Music · Opus 160"));
            Assert.That(texts.Any(t => t is not null && (t.Contains('—') || t.Contains('✓') || t.Contains('→'))), Is.False);
            Assert.That(open.IsEffectivelyVisible, Is.True);
        });

        // «Открыть» belongs to the row: a press anywhere on it opens.
        s.Shell.Click("DownloadRowSurface." + id);
        s.Settle();

        Assert.That(s.Shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(release, track)), "the existing track, not a new one");
    }

    [AvaloniaTest]
    public async Task Album_OpensAndClosesItsTracks()
    {
        await using var s = Screen.Create();
        var (album, _) = await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        s.Open();
        await s.RefreshAsync();
        var tracks = (await s.Store.GetAllAsync()).Where(j => j.ParentId == album).Select(j => j.Id).ToList();
        Assert.That(s.Shell.Find<Control>("DownloadRow." + tracks[0]), Is.Null);
        Assert.That(AutomationProperties.GetItemStatus(s.Shell.Get<Button>("DownloadRowSurface." + album)), Is.EqualTo("свёрнуто"));

        var surface = s.Shell.Get<Button>("DownloadRowSurface." + album);
        var bounds = s.Shell.BoundsInWindow(surface);
        Assert.That(bounds.Height, Is.GreaterThanOrEqualTo(48));
        foreach (var corner in new[] { new Avalonia.Point(bounds.Left + 2, bounds.Top + 2), new(bounds.Right - 2, bounds.Top + 2),
                     new(bounds.Left + 2, bounds.Bottom - 2), new(bounds.Right - 2, bounds.Bottom - 2) })
        {
            DesignControlTests.Tap(s.Shell.Window, corner);
            s.Settle();
            Assert.That(tracks.Select(id => s.Shell.Find<Control>("DownloadRow." + id)?.IsEffectivelyVisible), Is.All.True);
            Assert.That(AutomationProperties.GetItemStatus(s.Shell.Get<Button>("DownloadRowSurface." + album)), Is.EqualTo("развёрнуто"));

            s.Shell.Click("DownloadRowSurface." + album);
            Assert.That(s.Shell.Find<Control>("DownloadRow." + tracks[0]), Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task OwnerStop_ShowsTheBannerAndContinueQueuesTheJobs()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.UserStop);
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Shell.Get<Control>("StopBanner").IsEffectivelyVisible, Is.True);

        s.Shell.Click("ResumeAllButton");
        ShellHarness.PumpUntil(() => !s.Shell.Get<Control>("StopBanner").IsEffectivelyVisible && s.Work.Scheduled.Count > 0);

        var continued = await s.Store.GetAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(continued!.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(s.Shell.Get<Control>("StopBanner").IsEffectivelyVisible, Is.False);
            Assert.That(s.Work.Scheduled, Is.Not.Empty);
        });
    }

    [AvaloniaTest]
    public async Task ChoiceSheet_ListsTheCopiesAndTheChoiceQueuesTheJob()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.NeedsChoice, update: j => j with
        {
            CandidatesJson = DownloadCandidates.Write([
                new DownloadCandidate("c1", "Кукушка", "Альбомная версия", "Opus 160", "YouTubeMusic", 400_000, "https://music.youtube.com/watch?v=c1"),
                new DownloadCandidate("c2", "Кукушка", "Концерт", "AAC 128", "YouTube", 420_000, "https://youtube.com/watch?v=c2"),
            ]),
        });
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.ChooseVersion." + id);
        s.Settle();
        var sheet = s.Sheet();
        Assert.That(sheet, Is.Not.Null);
        var options = sheet!.GetVisualDescendants().OfType<Button>().Where(b => AutomationProperties.GetName(b)?.StartsWith("Кукушка", StringComparison.Ordinal) == true).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(sheet.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Нужен ваш выбор"), Is.True);
            Assert.That(options.Select(AutomationProperties.GetName), Is.EqualTo(new[]
            {
                "Кукушка · Альбомная версия · YouTube Music · Opus 160 · 6:40", "Кукушка · Концерт · YouTube · AAC 128 · 7:00",
            }));
            Assert.That(sheet.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "NoneFitsButton"), Is.True);
        });

        s.Shell.Click(options[1]);
        await s.RefreshAsync();

        var job = await s.Store.GetAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job!.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(job.CandidateRef, Is.EqualTo("https://youtube.com/watch?v=c2"));
        });
    }

    [AvaloniaTest]
    public async Task ChoiceSheet_ClosedWithoutAChoice_KeepsTheJobWaiting_AndNoneFitsEndsIt()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.NeedsChoice);
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.ChooseVersion." + id);
        s.Settle();
        Assert.That(s.Shell.View.HandleBack(), Is.True);
        s.Settle();
        Assert.That((await s.Store.GetAsync(id))!.State, Is.EqualTo(DownloadState.WaitingForUser));

        s.Shell.Click("DownloadAction.ChooseVersion." + id);
        s.Settle();
        s.Shell.Click(s.Sheet()!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NoneFitsButton"));
        ShellHarness.PumpUntil(() => s.Store.GetAsync(id).Result!.State == DownloadState.Failed);

        Assert.That((await s.Store.GetAsync(id))!.Reason, Is.EqualTo(DownloadReason.NoMatchingCopy));
    }

    [AvaloniaTest]
    public async Task PauseAllAndResumeAll_StandSideBySideWhileSomeRunAndOthersArePaused()
    {
        await using var s = Screen.Create();
        var first = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.EnqueueAsync(Track("v2", "Звезда"));
        s.Open();
        await s.RefreshAsync();
        var pause = s.Shell.Get<Button>("PauseAllButton");
        var resume = s.Shell.Get<Button>("ResumeAllButton");
        Assert.Multiple(() =>
        {
            Assert.That((pause.Content, resume.Content), Is.EqualTo(("Пауза всех", "Продолжить все")));
            Assert.That((pause.IsEffectivelyVisible, resume.IsEffectivelyVisible), Is.EqualTo((true, false)));
        });

        // One paused by hand while the other waits: both buttons, so the paused ones need not be resumed one by one.
        s.Shell.Click("DownloadAction.Pause." + first);
        ShellHarness.PumpUntil(() => resume.IsEffectivelyVisible);
        Assert.That(pause.IsEffectivelyVisible, Is.True);

        s.Shell.Click(pause);
        ShellHarness.PumpUntil(() => !pause.IsEffectivelyVisible);
        Assert.That((await s.Store.GetAllAsync()).Select(j => j.State), Is.All.EqualTo(DownloadState.Paused));

        s.Shell.Click(resume);
        ShellHarness.PumpUntil(() => !resume.IsEffectivelyVisible && pause.IsEffectivelyVisible);
        Assert.That((await s.Store.GetAllAsync()).Select(j => j.State), Is.All.EqualTo(DownloadState.Queued));
    }

    [AvaloniaTest]
    public async Task ResumingAStoppedDownload_KeepsTheHeightOfItsRow()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.UserStop);
        s.Open();
        await s.RefreshAsync();
        var row = s.Shell.Get<Control>("DownloadRow." + id);
        var stopped = row.Bounds.Height;

        await s.Store.ApplyAsync(id, DownloadTrigger.Resume);
        await s.RefreshAsync();
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.RefreshAsync();
        s.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(s.Model.Items.OfType<DownloadSectionHeader>().Select(h => h.Section), Is.EqualTo(new[] { DownloadSection.Waiting }));
            Assert.That(s.Shell.Get<Control>("DownloadRow." + id).Bounds.Height, Is.EqualTo(stopped).Within(0.5));
        });
    }

    [AvaloniaTest]
    public async Task WifiOnly_SwitchesTheRuleOfEveryJob()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        s.Open();
        await s.RefreshAsync();
        var row = s.Shell.Get<SettingsRow>("WifiOnlyRow");
        Assert.That(row.IsOn, Is.False);

        s.Shell.Click(row.FocusTarget as Button ?? row.GetVisualDescendants().OfType<Button>().First());
        // The switch updates immediately. Its click handler persists the policy asynchronously.
        ShellHarness.PumpUntil(() => s.Model.WifiOnly && row.IsOn && s.Store.GetAsync(id).Result!.WifiOnly);

        var jobs = await s.Store.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(row.IsOn, Is.True);
            Assert.That(s.Coordinator.WifiOnly, Is.True);
            Assert.That(jobs.Single().WifiOnly, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task WifiOnly_SetInSettings_IsShownHereToo()
    {
        await using var s = Screen.Create();
        await s.Store.EnqueueAsync(Track("v1", "Кукушка"));
        s.Open();
        await s.RefreshAsync();
        var row = s.Shell.Get<SettingsRow>("WifiOnlyRow");

        await s.Coordinator.SetWifiOnlyAsync(true);
        ShellHarness.PumpUntil(() => row.IsOn);

        s.Shell.Click(row.FocusTarget as Button ?? row.GetVisualDescendants().OfType<Button>().First());
        ShellHarness.PumpUntil(() => !s.Coordinator.WifiOnly && !row.IsOn);
    }

    [AvaloniaTest]
    public async Task CancelAlbum_AsksWithTheNumberOfTracks()
    {
        await using var s = Screen.Create();
        var (album, _) = await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два", "Три"));
        var first = (await s.Store.GetAllAsync()).First(j => j.ParentId == album).Id;
        await s.Store.ApplyAsync(first, DownloadTrigger.AlreadyImported);
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.Cancel." + album);
        ShellHarness.PumpUntil(() => s.Sheet() is not null);
        var sheet = s.Sheet()!;
        var texts = sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.That(texts, Does.Contain("Отменить загрузку альбома?").And.Contain("Не скачано 2 трека"));

        s.Shell.Click(sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "KeepDownloadingButton"));
        s.Settle();
        Assert.That((await s.Store.GetAsync(album))!.State, Is.Not.EqualTo(DownloadState.Cancelled));

        s.Shell.Click("DownloadAction.Cancel." + album);
        ShellHarness.PumpUntil(() => s.Sheet() is not null);
        s.Shell.Click(s.Sheet()!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmCancelButton"));
        ShellHarness.PumpUntil(() => s.Store.GetAsync(album).Result!.State == DownloadState.Cancelled);

        Assert.That((await s.Store.GetAsync(first))!.State, Is.EqualTo(DownloadState.Imported), "a downloaded track stays in the collection");
    }

    [AvaloniaTest]
    public async Task Done_KeepsSevenDaysAndClearEmptiesIt()
    {
        await using var s = Screen.Create();
        var old = (await s.Store.EnqueueAsync(Track("v1", "Давно"))).Id;
        await s.Store.ApplyAsync(old, DownloadTrigger.AlreadyImported);
        // Eight days ago (the clock of the shell is not moved: its timers would run for every tick of a week).
        await s.Shell.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE download_job SET finished_at = finished_at - @d, updated_at = updated_at - @d, created_at = created_at - @d WHERE id = @id",
            ("@d", (long)TimeSpan.FromDays(8).TotalMilliseconds), ("@id", old)));
        var recent = (await s.Store.EnqueueAsync(Track("v2", "Недавно"))).Id;
        await s.Store.ApplyAsync(recent, DownloadTrigger.AlreadyImported);
        s.Open();
        await s.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Find<Control>("DownloadRow." + recent)?.IsEffectivelyVisible, Is.True);
            Assert.That(s.Shell.Find<Control>("DownloadRow." + old), Is.Null, "older than 7 days");
        });

        s.Shell.Click("ClearDoneButton");
        ShellHarness.PumpUntil(() => s.Model.IsEmpty);

        var left = await s.Store.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(left, Is.Empty);
            Assert.That(s.Shell.Get<Control>("DownloadsEmpty").IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task ACopyThatWaitsForItsAlbumIsNotDone_AndClearIsThereOnlyForWhatGoes()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Ultimate Flex"))).Id;
        var review = (await s.Store.EnqueueAsync(Track("v2", "Detonate"))).Id;
        async Task Now(long job, string reason)
        {
            await s.Shell.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state = 'imported', reason = @r, finished_at = @now WHERE id = @id",
                ("@r", reason), ("@now", s.Shell.Library.Time.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", job)));
            await s.RefreshAsync();
        }

        s.Open();
        await Now(id, "album_waiting");
        await Now(review, "awaiting_review");
        Assert.That(s.Model.Items.OfType<DownloadSectionHeader>(), Is.EqualTo(new[] { new DownloadSectionHeader(DownloadSection.Waiting, false), new DownloadSectionHeader(DownloadSection.Done, false) }));
        Assert.That(s.Shell.Find<Button>("ClearDoneButton"), Is.Null, "nothing here goes by it");

        // The album is replaced.
        await Now(id, "review_replaced");
        Assert.That(s.Model.Items.OfType<DownloadSectionHeader>(), Is.EqualTo(new[] { new DownloadSectionHeader(DownloadSection.Done, true) }));
        s.Shell.Click("ClearDoneButton");
        ShellHarness.PumpUntil(() => s.Model.Items.OfType<DownloadRowModel>().Count() == 1);
        Assert.That((await s.Store.GetAllAsync()).Select(job => job.Id), Is.EqualTo(new[] { review }));
        Assert.That(s.Shell.Find<Button>("ClearDoneButton"), Is.Null);
    }

    [AvaloniaTest]
    public async Task DoneRowShowsTheAcoustIdMismatchAndOpensTrackDetails()
    {
        await using var s = Screen.Create();
        var library = s.Shell.Library;
        var track = await library.IndexAsync(library.Lib("verified.mp3"), new Core.Library.Tags.TagSnapshot { Title = "Песня" });
        var (job, _) = await s.Store.EnqueueAsync(Track("different", "Песня"));
        await s.Store.ApplyAsync(job, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = track.TrackId });
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET acoustid_state='other_recording' WHERE file_id=@id", ("@id", track.FileId)));
        s.Open();
        await s.RefreshAsync();
        var row = s.Shell.Get<Control>("DownloadRow." + job);
        Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Проверьте: возможно, другая запись"));
        await s.Model.TouchAsync(s.Model.Items.OfType<DownloadRowModel>().Single(r => r.Id == job));
        ShellHarness.PumpUntil(() => s.Sheet() != null);
        Assert.That(s.Sheet()!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain(ShellTexts.AboutTrack));
    }

    [AvaloniaTest]
    public async Task FinishedRow_AlignsOpenWithTitleAndShowsOnlyRelevantHeaderActions()
    {
        await using var s = Screen.Create();
        var (id, _) = await s.Store.EnqueueAsync(Track("v1", "Недавно"));
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Shell.Get<Button>("PauseAllButton").IsEffectivelyVisible, Is.True);
        await s.Store.ApplyAsync(id, DownloadTrigger.AlreadyImported);
        await s.RefreshAsync();

        var title = s.Shell.Get<Control>("DownloadRow." + id).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Недавно");
        var open = s.Shell.Get<Border>("DownloadAction.Open." + id);
        var clear = s.Shell.Get<Button>("ClearDoneButton");
        var heading = s.Shell.Get<TextBlock>("Section.Done");
        var wifi = s.Shell.Get<Control>("WifiOnlyRow");
        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Get<Button>("PauseAllButton").IsEffectivelyVisible, Is.False);
            Assert.That(open.TranslatePoint(default, title)!.Value.X, Is.EqualTo(0).Within(1));
            Assert.That(open.Bounds.Height, Is.GreaterThanOrEqualTo(48));
            Assert.That(heading.Classes, Does.Contain("TextTitle2"));
            Assert.That(clear.Classes, Does.Contain("text"));
            Assert.That(clear.Foreground, Is.Not.EqualTo(title.Foreground));
            Assert.That(heading.TranslatePoint(default, wifi)!.Value.Y - wifi.Bounds.Height, Is.LessThan(24));
        });
    }

    [AvaloniaTest]
    public async Task StateChanges_AreSpokenOnceWithoutProgress()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        s.Open();
        await s.RefreshAsync();
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Resolved, update: j => j with { BytesDone = 10, BytesTotal = 40 });
        await s.RefreshAsync();
        await s.Store.ApplyAsync(id, DownloadTrigger.AlreadyImported);
        await s.RefreshAsync();

        Assert.That(s.Shell.Announcer.Messages, Is.EqualTo(new[] { "„Кукушка“: готово" }));
    }

    [AvaloniaTest]
    public async Task NarrowDownloadsAtLargeTypeKeepsTitleActionsAndFeedbackInsideTheRow()
    {
        await using var s = Screen.Create();
        s.Shell.Window.Width = 280;
        DesignSystem.Typography.Apply(s.Shell.Window.Resources, new DesignControlTests.Font(1.3));
        const string title = "Очень длинное название трека, который ещё предстоит скачать";
        var id = (await s.Store.EnqueueAsync(Track("v1", title))).Id;
        s.Open();
        await s.RefreshAsync();

        var row = s.Shell.Get<DownloadRowView>("DownloadRow." + id);
        var surface = s.Shell.Get<ItemSurface>("DownloadRowSurface." + id);
        var label = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
        var bounds = s.Shell.BoundsInWindow(row);
        Assert.Multiple(() =>
        {
            Assert.That(label.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.CharacterEllipsis));
            Assert.That(label.Bounds.Width, Is.GreaterThan(0));
            foreach (var action in row.GetVisualDescendants().OfType<Button>().Where(button => button != surface && button.IsEffectivelyVisible))
                Assert.That(s.Shell.BoundsInWindow(action).Right, Is.LessThanOrEqualTo(bounds.Right + .5));
        });
        DesignControlTests.AssertItemFeedback(s.Shell.Window, row, surface);
    }

    [AvaloniaTest]
    public async Task ScrolledRows_ShowTheirDownloadsInTheSameControls()
    {
        await using var s = Screen.Create();
        for (var i = 0; i < 80; i++)
        {
            var id = (await s.Store.EnqueueAsync(Track("v" + i, "Трек " + i))).Id;
            if (i % 3 == 1) await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Blocked);
            if (i % 3 == 2) await s.Store.ApplyAsync(id, DownloadTrigger.AlreadyImported);
        }

        s.Open();
        await s.RefreshAsync();
        s.Settle();
        var view = (DownloadsView)s.Shell.Shell.SelectedTab.Stack.Top.View!;
        DownloadRowView[] All() => [.. view.GetVisualDescendants().OfType<DownloadRowView>()];
        DownloadRowView[] Shown() => [.. All().Where(row => row.IsEffectivelyVisible)];
        void To(double y)
        {
            view.Scroller.Offset = new(0, y);
            s.Settle();
        }

        for (var y = 0; y <= 2000; y += 200) To(y);
        var built = All();
        for (var y = 2000; y <= 5000; y += 200)
        {
            To(y);
            foreach (var row in Shown())
            {
                var id = long.Parse(AutomationProperties.GetAutomationId(row)!["DownloadRow.".Length..], System.Globalization.CultureInfo.InvariantCulture);
                var model = s.Model.Rows[id];
                Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsEffectivelyVisible && text.Text == model.Title), Is.True);
                Assert.That(row.GetVisualDescendants().OfType<Button>().Where(button => button is not ItemSurface && button.IsVisible).Select(button => button.Content),
                    Is.EqualTo(model.Actions.Where(action => action is not (DownloadAction.Open or DownloadAction.OpenReview)).Select(DownloadRowModel.LabelOf)));
            }
        }

        Assert.That(All().Except(built).Count(), Is.LessThanOrEqualTo(2), "the rows that left show the next downloads");
        Assert.That(Shown().Select(AutomationProperties.GetAutomationId), Is.Unique);

        // The button of a row that was used again acts on the download it shows now.
        To(0);
        var failed = s.Model.Items.OfType<DownloadRowModel>().First(row => row.Actions.Contains(DownloadAction.Remove));
        s.Shell.Click("DownloadAction.Remove." + failed.Id);
        ShellHarness.PumpUntil(() => !s.Model.Rows.ContainsKey(failed.Id));
        Assert.That(s.Model.Rows, Has.Count.EqualTo(79));
    }

    [AvaloniaTest]
    public async Task RowsOfDifferentHeight_FollowTheFingerAndKeepTheirPlaceWhenOneGrows()
    {
        await using var s = Screen.Create();
        for (var i = 0; i < 30; i++)
        {
            var id = (await s.Store.EnqueueAsync(Track("v" + i, "Трек " + i))).Id;
            if (i < 10) await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Blocked);
            if (i > 14) await s.Store.ApplyAsync(id, DownloadTrigger.AlreadyImported);
        }

        s.Open();
        await s.RefreshAsync();
        s.Settle();
        var view = (DownloadsView)s.Shell.Shell.SelectedTab.Stack.Top.View!;
        DownloadRowView[] Shown() => [.. view.GetVisualDescendants().OfType<DownloadRowView>().Where(row => row.IsEffectivelyVisible)];
        Dictionary<string, double> Tops() => Shown().ToDictionary(row => AutomationProperties.GetAutomationId(row)!, row => s.Shell.BoundsInWindow(row).Top);

        foreach (var step in new[] { 24d, -24d })
        {
            while (step > 0 ? view.Scroller.Offset.Y + step < view.Scroller.Extent.Height - view.Scroller.Viewport.Height : view.Scroller.Offset.Y + step > 0)
            {
                var (before, offset) = (Tops(), view.Scroller.Offset.Y);
                view.Scroller.Offset = new(0, offset + step);
                s.Settle();
                var moved = Tops().Where(row => before.ContainsKey(row.Key)).Select(row => before[row.Key] - row.Value).ToList();
                Assert.That(moved, Is.Not.Empty.And.All.EqualTo(step).Within(1), $"from {offset} by {step}");
            }
        }

        view.Scroller.Offset = new(0, 900);
        s.Settle();
        var still = Tops();
        Shown()[1].MinHeight = Shown()[1].Bounds.Height + 60;
        s.Settle();
        var grown = Tops();
        Assert.That(grown.Keys.Take(2), Is.EqualTo(still.Keys.Take(2)));
        Assert.That(grown.Values.Take(2), Is.EqualTo(still.Values.Take(2)).Within(1));
        Assert.That(grown.Values.ElementAt(2) - still.Values.ElementAt(2), Is.EqualTo(60).Within(1));
    }

    [AvaloniaTest]
    public async Task LongList_RealizesOnlyTheVisibleRows()
    {
        await using var s = Screen.Create();
        for (var i = 0; i < 300; i++)
        {
            await s.Store.EnqueueAsync(Track("v" + i, "Трек " + i));
        }

        s.Open();
        await s.RefreshAsync();

        var realized = s.Shell.Get<Control>("DownloadList").GetVisualDescendants().OfType<DownloadRowView>().Count();
        Assert.Multiple(() =>
        {
            Assert.That(s.Model.Rows, Has.Count.EqualTo(300));
            Assert.That(realized, Is.InRange(1, 60), "rows outside the screen are not built");
        });
    }

    [AvaloniaTest]
    public async Task TrackOfAnOpenAlbum_IsSpokenWhenItIsDone()
    {
        await using var s = Screen.Create();
        var (album, _) = await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var first = (await s.Store.GetAllAsync()).First(j => j.ParentId == album).Id;
        s.Open();
        await s.RefreshAsync();
        s.Shell.Click("DownloadRowSurface." + album);

        await s.Store.ApplyAsync(first, DownloadTrigger.AlreadyImported);
        await s.RefreshAsync();

        Assert.That(s.Shell.Announcer.Messages, Does.Contain("„Раз“: готово"));
    }
}
