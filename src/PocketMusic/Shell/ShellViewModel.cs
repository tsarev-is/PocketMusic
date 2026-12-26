using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.Downloads;
using PocketMusic.Onboarding;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.ViewModels;

namespace PocketMusic.Shell;

/// <summary>
/// The app shell: three tabs with their stacks, the mini player and «Сейчас играет» over them, the first run, the access screen
/// and the data safety screens, and the one route of «назад».
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, INavigationHost, IDisposable
{
    private readonly IAppLifecycle? _lifecycle;
    private readonly ILogger<ShellViewModel> _logger;
    private readonly Settings.QuickSetupViewModel? _setup;

    [ObservableProperty]
    private TabViewModel _selectedTab;

    [ObservableProperty]
    private bool _isNowPlayingOpen;

    [ObservableProperty]
    private bool _isCarModeOpen;

    [ObservableProperty]
    private bool _isContentCovered;

    // Set by the host: another app or the lock screen is in front, and nothing of this one can be seen.
    [ObservableProperty]
    private bool _isInBackground;

    /// <summary>
    /// Creates the shell.
    /// </summary>
    /// <param name="roots">
    /// The roots of the tabs.
    /// </param>
    /// <param name="navigator">
    /// Opens pages of objects; the shell becomes its host.
    /// </param>
    /// <param name="scanStatus">
    /// The scan strip.
    /// </param>
    /// <param name="accessGate">
    /// The access screen: the first step of the first run and «Дайте доступ».
    /// </param>
    /// <param name="miniPlayer">
    /// The mini player; absent when playback is not part of the host.
    /// </param>
    /// <param name="nowPlaying">
    /// «Сейчас играет»; absent when playback is not part of the host.
    /// </param>
    /// <param name="safety">
    /// The database problem screens, the restore offer and the restore screen.
    /// </param>
    /// <param name="importStatus">
    /// The strip «Импорт: N из M» with its sheet.
    /// </param>
    /// <param name="folderStep">
    /// The step «Где музыка».
    /// </param>
    /// <param name="importEntry">
    /// «Добавить файлы» and «Найти музыку на телефоне».
    /// </param>
    /// <param name="importSummaries">
    /// Shows the summary of a finished import; held so that it lives as long as the shell.
    /// </param>
    /// <param name="snackbars">
    /// The snackbar queue.
    /// </param>
    /// <param name="settings">
    /// Keeps the step of the first run.
    /// </param>
    /// <param name="lifecycle">
    /// Moves the app to the background on «назад» at the root of «Главная».
    /// </param>
    /// <param name="playbackMessages">
    /// Turns playback messages into snackbars and «+N в очереди»; held so it lives as long as the shell.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    /// <param name="carMode">
    /// The full-screen controls for the phone in the car.
    /// </param>
    /// <param name="downloads">
    /// «Загрузки»: what waits for the owner is marked on «Библиотека» before the page was ever opened.
    /// </param>
    /// <param name="setup">
    /// «Быстрая настройка», opened after the first run.
    /// </param>
    public ShellViewModel(
        TabRootRegistry roots,
        ShellNavigator navigator,
        ScanStatusStripViewModel scanStatus,
        AccessGateViewModel accessGate,
        MiniPlayerViewModel? miniPlayer = null,
        NowPlayingViewModel? nowPlaying = null,
        SafetyOverlaysViewModel? safety = null,
        ImportStatusStripViewModel? importStatus = null,
        FolderStepViewModel? folderStep = null,
        ImportEntryViewModel? importEntry = null,
        ImportSummaryPresenter? importSummaries = null,
        SnackbarQueue? snackbars = null,
        IAppSettings? settings = null,
        IAppLifecycle? lifecycle = null,
        ILogger<ShellViewModel>? logger = null,
        PlaybackMessagePresenter? playbackMessages = null,
        CarModeViewModel? carMode = null,
        DownloadsViewModel? downloads = null,
        Settings.QuickSetupViewModel? setup = null)
    {
        _setup = setup;
        CarMode = carMode;
        Downloads = downloads;
        PlaybackMessages = playbackMessages;
        Navigator = navigator;
        ScanStatus = scanStatus;
        AccessGate = accessGate;
        MiniPlayer = miniPlayer;
        NowPlaying = nowPlaying;
        Safety = safety;
        ImportStatus = importStatus;
        FolderStep = folderStep;
        ImportEntry = importEntry;
        ImportSummaries = importSummaries;
        Snackbars = snackbars;
        _lifecycle = lifecycle;
        _logger = logger ?? NullLogger<ShellViewModel>.Instance;
        var ids = new[] { TabId.Home, TabId.Search, TabId.Library };
        Tabs = ids.Select((id, i) => new TabViewModel(id, roots.Create(id), i + 1, ids.Length)).ToList();
        if (downloads is not null)
        {
            // The model outlives its pages, which may stand in several tabs: the shell listens to it once.
            downloads.FindAndDownloadRequested += OnFindAndDownloadRequested;
            downloads.PropertyChanged += OnDownloadsChanged;
            UpdateAttention();
        }

        _selectedTab = Tabs[0];
        _selectedTab.IsSelected = true;
        navigator.Host = this;
        if (miniPlayer is not null)
        {
            miniPlayer.OpenRequested += OpenNowPlaying;
            miniPlayer.PropertyChanged += OnMiniPlayerChanged;
        }

        if (nowPlaying is not null)
        {
            nowPlaying.CloseRequested += CloseNowPlaying;
        }

        settings ??= new MemorySettings();
        var finished = settings.Get(OnboardingCoordinator.StepKey) == nameof(OnboardingStep.Done);
        Onboarding = new OnboardingCoordinator(settings, new Conditions(this));
        Onboarding.Changed += OnOnboardingChanged;
        if (!AccessGate.IsInitialized)
        {
            _ = AccessGate.Initialization.ContinueWith(_ => UiThread.Run(Onboarding.Refresh), TaskScheduler.Default);
        }

        if (!finished && !Onboarding.IsActive)
        {
            // The first run had nothing to ask (access was granted beforehand, no copy, no folders): it ends in «Библиотека».
            SelectTab(TabId.Library);
            OfferSetup();
        }
        AccessGate.PropertyChanged += OnOverlayChanged;
        if (Safety is not null)
        {
            Safety.DatabaseProblem.PropertyChanged += OnOverlayChanged;
            Safety.RestoreOffer.PropertyChanged += OnOverlayChanged;
            Safety.Restore.PropertyChanged += OnOverlayChanged;
        }

        if (FolderStep is not null)
        {
            FolderStep.PropertyChanged += OnOverlayChanged;
        }

        Back = new BackRouter(
        [
            new(BackRouter.Keyboard, () => Surface?.IsKeyboardOpen == true, () => Surface!.HideKeyboard()),
            new(BackRouter.Modal, HasModal, CloseModal),
            new(BackRouter.Onboarding, () => IsOnboardingStep, HandleOnboardingBack),
            new(BackRouter.Mode, () => Modes.HasActive, () => Modes.ExitTop()),
            new(BackRouter.NowPlaying, () => IsNowPlayingOpen, CloseNowPlaying),
            new(BackRouter.TabStack, () => !IsTabContentGated && SelectedTab.Stack.CanPop, () => SelectedTab.Stack.Pop()),
            new(BackRouter.TabRoot, () => SelectedTab.Id != TabId.Home, () => SelectTab(TabId.Home)),
            new(BackRouter.Exit, () => _lifecycle is not null, () => _lifecycle!.MoveToBack()),
        ]);
        UpdateCovered();
    }

    /// <summary>
    /// Raised when a repeated touch on the active tab asks a root that does not implement <see cref="ITabRoot"/> to scroll to
    /// its start; the view scrolls the root's list.
    /// </summary>
    public event Action<TabViewModel>? ScrollToTopRequested;

    /// <summary>
    /// Gets the tabs in bar order.
    /// </summary>
    public IReadOnlyList<TabViewModel> Tabs { get; }

    /// <summary>
    /// Forgets the views of every page in every tab, keeping the stacks, so a new activity shows them in the new language.
    /// </summary>
    public void DropPageViews()
    {
        foreach (var page in Tabs.SelectMany(t => t.Stack.Pages))
            page.DropView();
    }

    /// <summary>
    /// Gets the navigator the screens use.
    /// </summary>
    public ShellNavigator Navigator { get; }

    /// <summary>
    /// Gets the modes «назад» leaves before the screen.
    /// </summary>
    public ModeRegistry Modes { get; } = new();

    /// <summary>
    /// Gets the route of «назад».
    /// </summary>
    public BackRouter Back { get; }

    /// <summary>
    /// Gets the first run.
    /// </summary>
    public OnboardingCoordinator Onboarding { get; }

    /// <summary>
    /// Gets or sets the view's side of «назад»; set by the view while it is in the tree.
    /// </summary>
    public IShellSurface? Surface { get; set; }

    /// <summary>
    /// Gets the scan strip.
    /// </summary>
    public ScanStatusStripViewModel ScanStatus { get; }

    /// <summary>
    /// Gets the access screen.
    /// </summary>
    public AccessGateViewModel AccessGate { get; }

    /// <summary>
    /// Gets the mini player.
    /// </summary>
    public MiniPlayerViewModel? MiniPlayer { get; }

    /// <summary>
    /// Gets «Сейчас играет».
    /// </summary>
    public NowPlayingViewModel? NowPlaying { get; }

    internal CarModeViewModel? CarMode { get; }

    /// <summary>
    /// Gets «Загрузки»; absent when the downloads are not part of the host.
    /// </summary>
    public DownloadsViewModel? Downloads { get; }

    /// <summary>
    /// Gets the data safety screens.
    /// </summary>
    public SafetyOverlaysViewModel? Safety { get; }

    /// <summary>
    /// Gets the import strip.
    /// </summary>
    public ImportStatusStripViewModel? ImportStatus { get; }

    /// <summary>
    /// Gets the step «Где музыка».
    /// </summary>
    public FolderStepViewModel? FolderStep { get; }

    /// <summary>
    /// Gets the import entry points.
    /// </summary>
    public ImportEntryViewModel? ImportEntry { get; }

    /// <summary>
    /// Gets the import summary presenter.
    /// </summary>
    public ImportSummaryPresenter? ImportSummaries { get; }

    /// <summary>
    /// Gets the snackbar queue.
    /// </summary>
    public SnackbarQueue? Snackbars { get; }

    /// <summary>
    /// Gets the presenter of playback messages.
    /// </summary>
    public PlaybackMessagePresenter? PlaybackMessages { get; }

    /// <summary>
    /// Gets whether the access screen «Дайте доступ» replaces the content of every tab (stacks are kept under it).
    /// </summary>
    public bool IsTabContentGated => !SelectedTab.Stack.Top.AvailableWithoutCollection
        && AccessGate.Mode is AccessGateMode.Gate or AccessGateMode.FolderError;

    /// <summary>
    /// Gets whether a step of the first run is shown.
    /// </summary>
    public bool IsOnboardingStep =>
        AccessGate.Mode == AccessGateMode.FirstRun
        || Safety?.RestoreOffer.IsVisible == true
        || (FolderStep is { IsVisible: true, IsRescan: false } && ShowsStep(OnboardingStep.Folders));

    /// <summary>
    /// Selects a tab. A touch on the active tab goes to its root; on the root it scrolls to the start, and on the root of
    /// «Поиск» it focuses the query.
    /// </summary>
    /// <param name="id">
    /// The tab.
    /// </param>
    public void SelectTab(TabId id)
    {
        var tab = Tabs.First(t => t.Id == id);
        Surface?.FinishTransitions();
        DropFinished(SelectedTab);
        if (tab != SelectedTab)
        {
            DropFinished(tab);
        }

        if (tab != SelectedTab)
        {
            SelectedTab.IsSelected = false;
            tab.IsSelected = true;
            SelectedTab = tab;
            return;
        }

        if (IsTabContentGated)
        {
            return;
        }

        if (tab.Stack.PopToRoot())
        {
            return;
        }

        switch (tab.Stack.Root.ViewModel)
        {
            case ISearchTabRoot search:
                search.FocusQueryAndSelectAll();
                break;
            case ITabRoot root:
                root.ScrollToTop();
                break;
            default:
                ScrollToTopRequested?.Invoke(tab);
                break;
        }
    }

    private static void DropFinished(TabViewModel tab)
    {
        if (tab.Stack.Top.ViewModel is IDismissOnReturn { DismissOnReturn: true })
        {
            tab.Stack.Pop();
        }
    }

    /// <summary>
    /// Opens «Поиск» in the mode «Найти и скачать» with the field in focus («Найти музыку» of an empty «Загрузки»); no request
    /// is sent.
    /// </summary>
    public void OpenFindAndDownload() => EnterFindAndDownload(OpenSearchRoot());

    private static void EnterFindAndDownload(object viewModel)
    {
        switch (viewModel)
        {
            case IFindAndDownloadRoot find:
                find.EnterFindAndDownload();
                break;
            case ISearchTabRoot root:
                root.FocusQueryAndSelectAll();
                break;
        }
    }

    internal Task OpenFindAndDownloadAsync(SearchIntent intent)
    {
        CloseNowPlaying();
        CloseSheets();
        var root = OpenSearchRoot();
        if (root is IFindAndDownloadRoot find)
            return find.SearchFromIntentAsync(intent);

        EnterFindAndDownload(root);
        return Task.CompletedTask;
    }

    private async void OnFindAndDownloadRequested(object? sender, EventArgs action)
    {
        if (action is SearchIntent intent)
        {
            await OpenFindAndDownloadAsync(intent);
            return;
        }

        var root = OpenSearchRoot();
        EnterFindAndDownload(root);
        if (action is ChannelLookupEventArgs channel && root is IChannelLookupRoot lookup)
            await lookup.FindArtistAsync(channel.Artist);
    }

    private void OnDownloadsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadsViewModel.AttentionCount))
        {
            UpdateAttention();
        }
    }

    private void UpdateAttention() => Tabs.First(t => t.Id == TabId.Library).NeedsAttention = Downloads is { AttentionCount: > 0 };

    private object OpenSearchRoot()
    {
        var search = Tabs.First(t => t.Id == TabId.Search);
        if (search != SelectedTab)
        {
            SelectTab(TabId.Search);
        }

        search.Stack.PopToRoot();
        return search.Stack.Root.ViewModel;
    }

    /// <summary>
    /// Opens the restored selection or takes an empty player back to the root of «Главная».
    /// </summary>
    public void OpenFromWidget()
    {
        Surface?.FinishTransitions();
        if (Surface?.HasSheet == true)
            Surface.CloseTopSheet();
        if (MiniPlayer?.IsVisible == true)
        {
            OpenNowPlaying();
            return;
        }

        CloseNowPlaying();
        SelectTab(TabId.Home);
        SelectedTab.Stack.PopToRoot();
    }

    /// <summary>
    /// Opens «Загрузки» in «Библиотека» after a touch outside of the app (the notification). In the car the page waits for the end of
    /// car mode.
    /// </summary>
    public void OpenDownloadsFromOutside()
    {
        if (CarMode is { Controller: { IsOpen: true } car })
        {
            // Two touches open one page.
            car.PropertyChanged -= OpenDownloadsAfterCar;
            car.PropertyChanged += OpenDownloadsAfterCar;
            return;
        }

        if (SelectedTab.Id != TabId.Library)
        {
            SelectTab(TabId.Library);
        }

        Navigator.Open(new DownloadsRef(DownloadSegment.Downloads));
    }

    private void OpenDownloadsAfterCar(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is CarModeController { IsOpen: false } car)
        {
            car.PropertyChanged -= OpenDownloadsAfterCar;
            OpenDownloadsFromOutside();
        }
    }

    /// <summary>
    /// Opens «Сейчас играет» over the current tab.
    /// </summary>
    public void OpenNowPlaying()
    {
        if (NowPlaying is null || MiniPlayer?.IsVisible == false)
        {
            return;
        }

        IsNowPlayingOpen = true;
    }

    /// <summary>
    /// Closes «Сейчас играет»; the tab shows the screen it showed before.
    /// </summary>
    public void CloseNowPlaying()
    {
        IsNowPlayingOpen = false;
    }

    /// <summary>
    /// Handles one «назад».
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a layer of the app handled it.
    /// </returns>
    public bool HandleBack()
    {
        Surface?.FinishTransitions();
        if (CarMode is { Controller.IsOpen: true } car && !IsContentCovered)
        {
            car.Exit();
            return true;
        }
        var layer = Back.Handle();
        _logger.LogDebug("Back handled by {Layer}", layer ?? "system");
        return layer is not null;
    }

    // A page is also opened from the menu of a row in the queue, by a message or by the notification: a sheet left open would hide it. The menu
    // of a row may lie over another sheet.
    private void CloseSheets()
    {
        for (var sheet = 0; sheet < 2 && Surface?.HasSheet == true; sheet++)
            Surface.CloseTopSheet();
    }

    /// <inheritdoc />
    public void Show(ShellPage page)
    {
        Surface?.FinishTransitions();
        CloseNowPlaying();
        CloseSheets();
        while (SelectedTab.Stack.CanPop && SelectedTab.Stack.Top.ViewModel is IDismissOnReturn)
        {
            SelectedTab.Stack.Pop();
        }

        if (page.Target is DownloadsRef)
        {
            // The page has one model, which already shows what was asked for: a stack holds it once, and «назад» leads to where it was
            // opened from.
            if (SelectedTab.Stack.Top.Target is DownloadsRef)
            {
                return;
            }

            SelectedTab.Stack.DropBelowTop<DownloadsRef>();
        }

        SelectedTab.Stack.Push(page);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Downloads is not null)
        {
            Downloads.FindAndDownloadRequested -= OnFindAndDownloadRequested;
            Downloads.PropertyChanged -= OnDownloadsChanged;
        }

        AccessGate.PropertyChanged -= OnOverlayChanged;
        if (Safety is not null)
        {
            Safety.DatabaseProblem.PropertyChanged -= OnOverlayChanged;
            Safety.RestoreOffer.PropertyChanged -= OnOverlayChanged;
            Safety.Restore.PropertyChanged -= OnOverlayChanged;
        }

        if (FolderStep is not null)
        {
            FolderStep.PropertyChanged -= OnOverlayChanged;
        }

        if (MiniPlayer is not null)
        {
            MiniPlayer.OpenRequested -= OpenNowPlaying;
            MiniPlayer.PropertyChanged -= OnMiniPlayerChanged;
        }

        if (NowPlaying is not null)
        {
            NowPlaying.CloseRequested -= CloseNowPlaying;
        }
    }

    // The last track of the queue was hidden from its menu: there is nothing left to show.
    private void OnMiniPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MiniPlayerViewModel.IsVisible) && MiniPlayer?.IsVisible == false)
        {
            CloseNowPlaying();
        }
    }

    private bool HasModal()
    {
        return Surface?.HasSheet == true || NowPlaying?.LyricsTakeBack == true || Safety?.Restore.IsOpen == true
            || FolderStep is { IsVisible: true, IsRescan: true };
    }

    private void CloseModal()
    {
        if (Surface?.HasSheet == true)
        {
            Surface.CloseTopSheet();
        }
        else if (NowPlaying?.LyricsTakeBack == true)
        {
            // A selection of lines goes first; the page of the lyrics goes with the next «назад».
            NowPlaying.BackFromLyrics();
        }
        else if (Safety?.Restore.IsOpen == true)
        {
            Safety.HandleBack();
        }
        else
        {
            FolderStep?.HandleBack();
        }
    }

    /// <summary>
    /// The coordinator moved to another step: the step it names is the one shown, and the end of the first run opens
    /// «Библиотека».
    /// </summary>
    private void OnOnboardingChanged()
    {
        if (!Onboarding.IsActive)
        {
            SelectTab(TabId.Library);
            OfferSetup();
        }

        OnPropertyChanged(nameof(IsOnboardingStep));
        UpdateCovered();
    }

    // «Быстрая настройка» follows the first run once, over «Библиотека»: «назад» or «Пропустить» leads there.
    private void OfferSetup()
    {
        if (_setup is { IsOffered: true } setup)
        {
            setup.Open();
        }
    }

    /// <summary>
    /// Gets whether a step of the first run may be shown now: the coordinator shows one step at a time, in its order.
    /// </summary>
    /// <param name="step">
    /// The step.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the first run is over or the step is the current one.
    /// </returns>
    public bool ShowsStep(OnboardingStep step) => !Onboarding.IsActive || Onboarding.Current == step;

    private void HandleOnboardingBack()
    {
        Onboarding.Refresh();
        if (Onboarding.Back() != OnboardingBack.Previous)
        {
            _lifecycle?.MoveToBack();
        }
    }

    private void OnOverlayChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccessGateViewModel.Mode) or nameof(AccessGateViewModel.IsVisible) or nameof(RestoreViewModel.IsOpen)
            or nameof(FolderStepViewModel.IsVisible) or nameof(FolderStepViewModel.IsRescan) or nameof(RestoreOfferViewModel.IsVisible)
            or nameof(FolderStepViewModel.IsFirstRunSettled))
        {
            Onboarding.Refresh();
            OnPropertyChanged(nameof(IsTabContentGated));
            OnPropertyChanged(nameof(IsOnboardingStep));
            UpdateCovered();
        }
    }

    /// <summary>
    /// A full-screen layer (a step of the first run, the database problem, the restore screen, the folder search) takes the tabs,
    /// the mini player and the bottom bar out of reach.
    /// </summary>
    private void UpdateCovered()
    {
        IsContentCovered = IsOnboardingStep
            || Safety?.IsAnyVisible == true
            || FolderStep?.IsVisible == true;
    }

    private sealed class Conditions(ShellViewModel shell) : IOnboardingConditions
    {
        // Until the access screen knows whether this is the first run, its hidden state says nothing.
        public bool IsSettled => shell.AccessGate.IsInitialized
            && shell.AccessGate.Mode == AccessGateMode.Hidden
            && shell.Safety?.RestoreOffer.IsVisible != true
            && (shell.FolderStep is null || shell.FolderStep.IsFirstRunSettled);

        public bool IsPending(OnboardingStep step) => step switch
        {
            OnboardingStep.Access => shell.AccessGate.Mode == AccessGateMode.FirstRun,
            OnboardingStep.Restore => shell.Safety?.RestoreOffer.IsVisible == true,
            OnboardingStep.Folders => shell.FolderStep is { IsVisible: true, IsRescan: false },
            _ => false,
        };

        // An answered step cannot be asked again: access is granted, the backup offer was answered, the folders were chosen.
        public bool CanRevisit(OnboardingStep step) => IsPending(step);
    }
}
