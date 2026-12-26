using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.Home;
using PocketMusic.Onboarding;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The shell the way the app builds it: a temporary library behind «Библиотека», the real queue logic behind the player, fakes
/// for the ports, and a window.
/// </summary>
internal sealed class ShellHarness : IAsyncDisposable
{
    private ShellHarness(TempLibrary library)
    {
        Library = library;
    }

    private bool _withRecommendations;
    private bool _withEqualizer;
    private bool _withNetwork;
    private bool _withSharing;
    private bool _withQuickSetup;
    private PocketMusic.Core.Sync.RemotePlayback? _remote;

    /// <summary>
    /// «Быстрая настройка», when the test asked for it.
    /// </summary>
    internal PocketMusic.Settings.QuickSetupViewModel? QuickSetup { get; private set; }

    /// <summary>
    /// The Soulseek client «Поделиться» asks, when the test asked for it.
    /// </summary>
    internal PocketMusic.Core.Sources.Soulseek.SoulseekSession? Soulseek { get; private set; }

    /// <summary>
    /// «Поделиться» of the tracks, when the test asked for it.
    /// </summary>
    internal PocketMusic.Sharing.TrackShareActions? Sharing { get; private set; }

    /// <summary>
    /// The tracks outside the collection, when the test asked for them.
    /// </summary>
    internal Tests.NetworkTracks.NetworkUi? Network { get; private set; }

    /// <summary>
    /// The reactions, reasons and the session that is not counted, when the test asked for them.
    /// </summary>
    internal PocketMusic.Recommendations.RecommendationActions? Recommendations { get; private set; }

    public TempLibrary Library { get; }

    public CoordinatorPlayback Playback { get; private set; } = null!;

    public PlaybackSession Session { get; private set; } = null!;

    /// <summary>
    /// The generated lists of the library: the session calls a mix that plays by their numbers.
    /// </summary>
    public PocketMusic.Core.Recommendations.Editions.EditionStore Editions { get; private set; } = null!;

    /// <summary>
    /// Tracks and covers of the session.
    /// </summary>
    public MemoryTrackInfo TrackInfo { get; private set; } = null!;

    public RecordingHaptics Haptics { get; } = new();

    public ShellAnnouncer Announcer { get; } = new();

    /// <summary>
    /// The settings <c>playback.eq.*</c> of the equalizer of «Сейчас играет».
    /// </summary>
    internal Tests.Settings.TestSettingsStore EqualizerStore { get; } = new();

    /// <summary>
    /// What the playback service reports of the equalizer.
    /// </summary>
    internal PocketMusic.Core.Playback.EqualizerStatus EqualizerState { get; } = new();

    /// <summary>
    /// The equalizer of the menu «⋮» of «Сейчас играет», when the harness was created with it.
    /// </summary>
    internal PocketMusic.Settings.EqualizerViewModel? Equalizer { get; private set; }

    public RecordingMenu Menu { get; } = new();

    public MemoryFavorites Favorites { get; } = new();

    public MemoryTrackFacts Facts { get; } = new();

    public FakeLyricsFinder Finder { get; private set; } = null!;

    public FakeTrackCredits Credits { get; } = new();

    public RecordingShare Share { get; } = new();

    public FakeHomeSource HomeSource { get; } = new();

    public ReadyStatus Status { get; } = new();

    public ShellSupport.Lifecycle Lifecycle { get; } = new();

    /// <summary>
    /// Gets the settings, with the first run done unless the test asks for it.
    /// </summary>
    public MemorySettings Settings { get; } = new();

    public SnackbarQueue Snackbars { get; private set; } = null!;

    public ShellNavigator Navigator { get; private set; } = null!;

    public MiniPlayerViewModel Mini { get; private set; } = null!;

    public QueueSheetViewModel Queue { get; private set; } = null!;

    public NowPlayingViewModel NowPlaying { get; private set; } = null!;

    /// <summary>
    /// The editor that saves the new title of the track of «Сейчас играет», when the test gave one.
    /// </summary>
    internal Func<PocketMusic.Health.TagEditorViewModel>? TagEditor { get; set; }

    /// <summary>
    /// The home tab model; a test that registers its own home root sets it, so that the start waits for the home on screen.
    /// </summary>
    public HomeViewModel Home { get; set; } = null!;

    public AccessGateViewModel Gate { get; private set; } = null!;

    public ShellViewModel Shell { get; private set; } = null!;
    internal CarModeViewModel? CarMode { get; set; }
    internal ImportEntryViewModel? ImportEntry { get; set; }

    internal PocketMusic.Downloads.DownloadsViewModel? Downloads { get; private set; }

    /// <summary>
    /// Adds «Загрузки» to the shell that is being built.
    /// </summary>
    /// <param name="model">
    /// The model of the page.
    /// </param>
    internal void AddDownloads(PocketMusic.Downloads.DownloadsViewModel model)
    {
        Downloads = model;
        PocketMusic.Downloads.DownloadsPages.Register(Navigator.Pages, () => model);

        // The app does this as it comes to the front, before any job of this start.
        Task.Run(model.Coordinator.ReconcileAtStartAsync).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Opens «Загрузки» in «Библиотека» on the segment it had.
    /// </summary>
    internal void OpenDownloads()
    {
        if (Shell.SelectedTab.Id != TabId.Library)
        {
            Shell.SelectTab(TabId.Library);
        }

        Navigator.Open(new PocketMusic.Downloads.DownloadsRef());
        Pump();
    }

    public ShellView View { get; private set; } = null!;

    public Window Window { get; private set; } = null!;

    /// <summary>
    /// Builds the shell and shows it.
    /// </summary>
    /// <param name="tracks">
    /// How many tracks the fake catalogue has.
    /// </param>
    /// <param name="search">
    /// The root of «Поиск», or the title-only root.
    /// </param>
    /// <param name="width">
    /// The width of the window.
    /// </param>
    /// <param name="height">
    /// The height of the window.
    /// </param>
    /// <param name="fontScale">
    /// The font scale.
    /// </param>
    /// <param name="theme">
    /// The theme.
    /// </param>
    /// <param name="firstRunDone">
    /// Whether the first run is over.
    /// </param>
    /// <param name="access">
    /// Whether the app has access to the files.
    /// </param>
    /// <param name="network">
    /// Whether tracks outside the collection have their actions.
    /// </param>
    /// <param name="sharing">
    /// Whether a track can be shared.
    /// </param>
    /// <param name="remote">
    /// The other devices the music can play on.
    /// </param>
    /// <returns>
    /// The harness.
    /// </returns>
    public static ShellHarness Create(int tracks = 12, ISearchTabRoot? search = null, double width = 360, double height = 800,
        double fontScale = 1, ThemeVariant? theme = null, bool firstRunDone = true, bool access = true, Action<ShellHarness, TabRootRegistry>? configureRoots = null,
        bool recommendations = false, bool equalizer = false, bool network = false, bool sharing = false, bool quickSetup = false,
        PocketMusic.Core.Sync.RemotePlayback? remote = null)
    {
        var library = Task.Run(() => TempLibrary.CreateAsync(firstRunDone)).GetAwaiter().GetResult();
        var harness = new ShellHarness(library);
        if (firstRunDone)
        {
            harness.Settings.Set(OnboardingCoordinator.StepKey, nameof(OnboardingStep.Done));
        }

        library.Storage.HasCollectionAccess = access;
        if (!access)
        {
            harness.Status.Set(CollectionStatus.WaitingForAccess);
        }

        harness._withRecommendations = recommendations;
        harness._withEqualizer = equalizer;
        harness._withNetwork = network;
        harness._withSharing = sharing;
        harness._withQuickSetup = quickSetup;
        harness._remote = remote;
        harness.Build(tracks, search, width, height, fontScale, theme, access, configureRoots);
        return harness;
    }

    /// <summary>
    /// Runs the dispatcher until <paramref name="condition"/> holds or ten seconds pass.
    /// </summary>
    /// <param name="condition">
    /// The condition.
    /// </param>
    public static void PumpUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }

        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Runs the dispatcher loop with its timers and the render timer until <paramref name="condition"/> holds, and fails the test when it
    /// does not within ten seconds: for a state that a dispatcher timer brings (a debounce, a linger), which <see cref="PumpUntil"/> never
    /// reaches, since running the queued jobs fires no timer. Under load such a timer starts late, so a fixed <see cref="Wait"/> may end
    /// before it fires.
    /// </summary>
    /// <param name="condition">
    /// The condition.
    /// </param>
    /// <param name="expression">
    /// The text of the condition, for the failure.
    /// </param>
    public static void RunUntil(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string expression = "")
    {
        if (!condition())
        {
            // A monotonic clock, and an expiry of its own: neither a changed wall clock nor a flood of queued work keeps the loop running.
            var elapsed = Stopwatch.StartNew();
            var frame = new DispatcherFrame();
            var check = new DispatcherTimer(TimeSpan.FromMilliseconds(5), DispatcherPriority.Background, (_, _) =>
            {
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                if (condition() || elapsed.Elapsed >= RunLimit)
                {
                    frame.Continue = false;
                }
            });
            var expiry = new DispatcherTimer(RunLimit, DispatcherPriority.Send, (_, _) => frame.Continue = false);
            try
            {
                check.Start();
                expiry.Start();
                Dispatcher.UIThread.PushFrame(frame);
            }
            finally
            {
                check.Stop();
                expiry.Stop();
            }
        }

        Dispatcher.UIThread.RunJobs();
        if (!condition())
        {
            throw new AssertionException($"Not reached in {RunLimit.TotalSeconds:0} s: {expression}");
        }
    }

    private static readonly TimeSpan RunLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs the dispatcher and the render timer for a while of real time, for dispatcher timers and animations.
    /// </summary>
    /// <param name="time">
    /// How long.
    /// </param>
    public static void Wait(TimeSpan time)
    {
        // Only a running dispatcher loop fires dispatcher timers: running its queued jobs does not.
        var frame = new DispatcherFrame();
        var ticks = new DispatcherTimer(TimeSpan.FromMilliseconds(5), DispatcherPriority.Background,
            (_, _) => Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        ticks.Start();
        DispatcherTimer.RunOnce(() => frame.Continue = false, time);
        Dispatcher.UIThread.PushFrame(frame);
        ticks.Stop();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Runs the queued work, lays the window out and renders a frame.
    /// </summary>
    public void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        // Hit testing reads the rendered scene.
        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Starts the album of all tracks and waits until the shell shows it.
    /// </summary>
    /// <param name="index">
    /// The track to start from.
    /// </param>
    /// <param name="play">
    /// Whether it plays.
    /// </param>
    public void StartAlbum(int index = 0, bool play = true)
    {
        Playback.StartAlbum(index, play: play);
        PumpUntil(() => Session.Current?.TrackId == Playback.Tracks[index]);

        // The mini player slides in for 280 ms.
        Wait(TimeSpan.FromMilliseconds(320));
        Pump();
    }

    /// <summary>
    /// Opens «Сейчас играет» and lets the opening finish.
    /// </summary>
    public void OpenNowPlaying()
    {
        Shell.OpenNowPlaying();
        View.FinishTransitions();

        // The layer slides in for 280 ms; touches land on it once it is in place.
        Wait(TimeSpan.FromMilliseconds(320));
        Pump();
    }

    /// <summary>
    /// Finds a named control in the visual and the logical tree of the window, sheets and flyouts included.
    /// </summary>
    /// <typeparam name="T">
    /// The type of the control.
    /// </typeparam>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <returns>
    /// The control, or <see langword="null"/>.
    /// </returns>
    public T? Find<T>(string name)
        where T : Control => Find<T>(Window, name);

    /// <summary>
    /// Finds a named control under <paramref name="root"/>.
    /// </summary>
    /// <typeparam name="T">
    /// The type of the control.
    /// </typeparam>
    /// <param name="root">
    /// Where to look.
    /// </param>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <returns>
    /// The control, or <see langword="null"/>.
    /// </returns>
    public static T? Find<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => IsNamed(c, name))
        ?? (root as ILogical)?.GetLogicalDescendants().OfType<T>().FirstOrDefault(c => IsNamed(c, name));

    /// <summary>
    /// Whether a control has a name. A row that shows one item after another carries the name of the item as its automation ID: the name of a
    /// control cannot change.
    /// </summary>
    /// <param name="control">
    /// The control.
    /// </param>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <returns>
    /// Whether it has it.
    /// </returns>
    public static bool IsNamed(Control control, string name) => control.Name == name || Avalonia.Automation.AutomationProperties.GetAutomationId(control) == name;

    /// <summary>
    /// Finds a named control that must exist.
    /// </summary>
    /// <typeparam name="T">
    /// The type of the control.
    /// </typeparam>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <returns>
    /// The control.
    /// </returns>
    public T Get<T>(string name)
        where T : Control => Find<T>(name) ?? throw new AssertionException($"No {typeof(T).Name} named {name}.");

    /// <summary>
    /// The bounds of a control in the coordinates of the window.
    /// </summary>
    /// <param name="control">
    /// The control.
    /// </param>
    /// <returns>
    /// The bounds.
    /// </returns>
    public Rect BoundsInWindow(Control control)
    {
        var origin = control.TranslatePoint(default, Window) ?? throw new AssertionException($"{control.Name} is not in the window.");
        return new Rect(origin, control.Bounds.Size);
    }

    /// <summary>
    /// Clicks a button the way a touch does: through its click event.
    /// </summary>
    /// <param name="button">
    /// The button.
    /// </param>
    public void Click(Button button)
    {
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    /// <summary>
    /// Taps a control with the pointer at its centre, after checking that the pointer reaches it there.
    /// </summary>
    /// <param name="control">
    /// The control.
    /// </param>
    public void Tap(Control control)
    {
        Point point = default;
        Visual? hit = null;

        // What lies under a point is known once the last frame is drawn, on a busy computer some moments after the layout.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            Pump();
            point = BoundsInWindow(control).Center;
            hit = Window.GetVisualsAt(point, v => v is Avalonia.Input.InputElement { IsHitTestVisible: true }).FirstOrDefault();
            if (Reaches())
            {
                break;
            }

            Thread.Sleep(10);
        }

        Assert.That(Reaches(), Is.True, $"{control.Name} is under {hit}");
        Window.MouseDown(point, Avalonia.Input.MouseButton.Left);
        Window.MouseUp(point, Avalonia.Input.MouseButton.Left);
        Pump();

        bool Reaches() => hit is not null && (hit == control || control.IsVisualAncestorOf(hit));
    }

    /// <summary>
    /// Clicks the named button.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    public void Click(string name) => Click(Get<Button>(name));

    /// <summary>
    /// Gets what the player does with a station.
    /// </summary>
    public PocketMusic.InternetRadio.RadioActions Radio { get; private set; } = null!;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Window.Close();
        Shell.Dispose();
        Session.Dispose();
        Sharing?.Dispose();
        Soulseek?.Dispose();
        Snackbars.Dispose();
        await Library.DisposeAsync();
    }

    private void Build(int tracks, ISearchTabRoot? search, double width, double height, double fontScale, ThemeVariant? theme, bool access, Action<ShellHarness, TabRootRegistry>? configureRoots)
    {
        Playback = new CoordinatorPlayback(tracks);
        TrackInfo = new MemoryTrackInfo(Playback.Catalogue);
        Editions = new(Library.Writer, Library.Time);
        Session = new PlaybackSession(Playback, TrackInfo, Playback.Clock, editions: Editions);
        Snackbars = new SnackbarQueue(Playback.Clock, new DesignBehaviorTests.Timeout());
        Navigator = new ShellNavigator(ShellPages.All());
        Mini = new MiniPlayerViewModel(Session, Playback.Clock, Haptics, Menu);
        var save = new SaveQueueViewModel(Session, new MemoryPlaylists(Playback), Navigator, Snackbars);
        if (_withRecommendations)
        {
            Recommendations = new(new(Library.Writer, Library.Time), new(Library.Writer, Library.Time), new Tests.Settings.TestSettingsStore(), Playback,
                Snackbars, NullLogger<PocketMusic.Recommendations.RecommendationActions>.Instance,
                new(Library.Writer, new PocketMusic.Core.Metadata.Outbound.ExternalServices(new Metadata.HookedSettings(), Library.Writer), Library.Time));
        }

        if (_withSharing)
        {
            Soulseek = Tests.Sources.Soulseek.SoulseekFixture.Over(Library, new());
            Sharing = new(new(Library.Writer, new(Library.Writer, Library.Time), Soulseek), Share, Snackbars, Navigator,
                NullLogger<PocketMusic.Sharing.TrackShareActions>.Instance, Soulseek);
        }

        if (_withNetwork)
        {
            Network = new(Library, Navigator, Snackbars, Recommendations, Favorites, Sharing, TrackInfo);
            Playback.Engine.Network = Network.Playback;
        }

        Queue = new QueueSheetViewModel(Session, Announcer, Haptics, save, Network?.Actions);
        var favorite = new FavoriteStateViewModel(Favorites, Announcer, Haptics, Snackbars);
        Finder = new FakeLyricsFinder(Facts);
        if (_withEqualizer)
            Equalizer = new PocketMusic.Settings.EqualizerViewModel(EqualizerStore, EqualizerState, Announcer);
        Radio = new PocketMusic.InternetRadio.RadioActions(Playback, new PocketMusic.Core.Acquisition.WishlistStore(Library.Writer, Library.Time), Snackbars);
        NowPlaying = new NowPlayingViewModel(Session, favorite, Navigator, Queue, Facts, Haptics, Menu, Announcer, lyricsFinder: Finder, credits: Credits,
            clock: Playback.Clock, recommendations: Recommendations, equalizer: Equalizer, radio: Radio, network: Network?.Actions, share: Sharing,
            tagEditor: () => TagEditor?.Invoke()!, remote: _remote);
        var messages = new PlaybackMessagePresenter(Session, Snackbars, Mini, NowPlaying);
        QuickSetup = _withQuickSetup ? new PocketMusic.Settings.QuickSetupViewModel(Settings, Navigator) : null;
        Home = new HomeViewModel(HomeSource, Navigator, recommendations: Recommendations, setup: QuickSetup);
        var roots = ShellRoots.Register(new TabRootRegistry(), Home);
        // A header over something to scroll stands in for the library screen; a test that needs the real one registers it over this.
        roots.Register(TabId.Library, () => new ShellPage(this, _ =>
        {
            var header = new RootHeader(ShellTexts.Library, "HeaderText");
            DockPanel.SetDock(header, Dock.Top);
            return new DockPanel { Children = { header, new ScrollViewer { Content = new StackPanel() } } };
        }));
        configureRoots?.Invoke(this, roots);
        if (search is not null)
        {
            roots.Register(TabId.Search, () => new ShellPage(search, _ => new SearchRootView()));
        }

        Gate = new AccessGateViewModel(Library.Storage, Status, Library.AppState, NullLogger<AccessGateViewModel>.Instance);
        Shell = new ShellViewModel(roots, Navigator, new ScanStatusStripViewModel(Library.Progress, Announcer), Gate, Mini, NowPlaying,
            snackbars: Snackbars, settings: Settings, lifecycle: Lifecycle, playbackMessages: messages, carMode: CarMode, importEntry: ImportEntry, downloads: Downloads, setup: QuickSetup);
        View = new ShellView { DataContext = Shell, Clock = Playback.Clock };
        Window = new Window { Width = width, Height = height, Content = View };
        if (theme is not null)
        {
            Window.RequestedThemeVariant = theme;
        }

        Typography.Apply(Window.Resources, new DesignControlTests.Font(fontScale));
        Window.Show();
        PumpUntil(() => Gate.Initialization.IsCompleted && (Home.IsLoaded || !access));
        Pump();
    }

    /// <summary>
    /// The state of the collection, ready unless the test changes it.
    /// </summary>
    internal sealed class ReadyStatus : ICollectionStatus
    {
        public CollectionStatus Status { get; private set; } = CollectionStatus.Ready;

        public event EventHandler? StatusChanged;

        public void Set(CollectionStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task RetryAsync() => Task.CompletedTask;
    }
}

/// <summary>
/// The data of «Главная» set by the test.
/// </summary>
internal sealed class FakeHomeSource : IHomeSource
{
    public HomeSnapshot Snapshot { get; set; } = new(10, [], [], 0);
    public TaskCompletionSource<HomeSnapshot>? Pending { get; set; }
    public Action<HomeSnapshot>? ReportStartupSections { get; private set; }

    public List<ContinueObjectRef> Resumed { get; } = [];

    public HashSet<ContinueObjectRef> Missing { get; } = [];

    public event EventHandler? Changed;

    public Exception? Failure { get; set; }

    public Task<HomeSnapshot> LoadAsync() => Failure is { } failure ? Task.FromException<HomeSnapshot>(failure) : Pending?.Task ?? Task.FromResult(Snapshot);

    public Task<HomeSnapshot> LoadAsync(Action<HomeSnapshot> sectionReady)
    {
        ReportStartupSections = sectionReady;
        return LoadAsync();
    }

    public Task<bool> ResumeAsync(ContinueObjectRef target)
    {
        Resumed.Add(target);
        if (Missing.Contains(target))
        {
            Snapshot = Snapshot with { Continue = Snapshot.Continue.Where(item => item.Target != target).ToList() };
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    internal string? Thumbnail { get; init; }

    public System.Collections.Concurrent.ConcurrentQueue<(long Id, bool OnUi)> CoverRequests { get; } = new();

    public Task<string?> GetThumbnailAsync(long artworkId)
    {
        CoverRequests.Enqueue((artworkId, Dispatcher.UIThread.CheckAccess()));
        return Task.FromResult(Thumbnail);
    }

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public static ContinueItem Item(long id, string title) =>
        new(ResumeObjectType.Album, id, title, "Исполнитель", null, id, 60_000, false, 0);

    public static RecentAlbum Album(long id, string title) => new(id, title, "Исполнитель", null, 0);
}

/// <summary>
/// A fake root of «Поиск» with a query and a list.
/// </summary>
internal sealed class FakeSearchRoot : ISearchTabRoot
{
    public int Focused { get; private set; }

    public int ScrolledToTop { get; private set; }

    public string Query { get; set; } = "битлз";

    public void FocusQueryAndSelectAll() => Focused++;

    public void ScrollToTop() => ScrolledToTop++;
}

/// <summary>
/// The view of the fake root of «Поиск»: a query field over a long list.
/// </summary>
internal sealed class SearchRootView : DockPanel
{
    public SearchRootView()
    {
        Name = "SearchRoot";
        var query = new TextBox { Name = "SearchQuery", Text = "битлз" };
        SetDock(query, Dock.Top);
        Children.Add(query);
        var list = new StackPanel();
        for (var i = 0; i < 100; i++)
        {
            list.Children.Add(new TextBlock { Text = $"Результат {i}", Height = 48 });
        }

        Children.Add(new ScrollViewer { Name = "SearchScroll", Content = list });
    }
}
